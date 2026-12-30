using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>The businesses behind merchants, in a real PostgreSQL.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantBusinessTests(PostgresFixture fixture)
{
    private const string TakeBack = "UPDATE gateway.merchant_business_check SET status = 'REVOKED' WHERE client_id = @client";
    private const string Activate = "UPDATE gateway.merchant SET status = 'ACTIVE', row_version = row_version + 1 WHERE client_id = @client";
    private const string Raise = "UPDATE gateway.merchant SET tier = 'VERIFIED', row_version = row_version + 1 WHERE client_id = @client";
    private const string Why = "Spoke to the owner.";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 9, 30, 0, 123, 456, TimeSpan.Zero);

    [Fact]
    public async Task ABusinessSentOnOneInstance_IsDecidedOnAnother_WithEveryPartOfIt()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        await using var second = fixture.BuildServices(time);
        var id = await OpenMerchantAsync(first);
        Assert.Null((await StoredAsync(second, id)).Business);

        time.Advance(TimeSpan.FromMinutes(1));
        var sent = await Verification(first).SendAsync(id, SandboxBusinesses.OwnerInPublicOffice, None);

        AssertSame(sent, (await StoredAsync(second, id)).Business);
        Assert.Equal(
            (BusinessCheckStatus.UnderReview, "XXXX0004", SandboxBusinesses.Provider, "Acme", NameMatch.Matched, Start.AddMinutes(1), Start.AddMinutes(1)),
            (sent.Status, sent.Registration, sent.Provider, sent.RegisteredName, sent.NameMatch, sent.SentAt, sent.Since));

        time.Advance(TimeSpan.FromMinutes(1));
        await Verification(second).ApproveAsync(id, sent.CheckId, "asha", Why, None);

        var stored = await StoredAsync(first, id);
        AssertSame(sent with { Status = BusinessCheckStatus.Approved, Since = Start.AddMinutes(2) }, stored.Business);
        Assert.Equal(
            [
                new(2, MerchantActionKind.BusinessSent, id, null, "XXXX0004, registered as Acme: for a reviewer to decide", Start.AddMinutes(1)),
                new MerchantAction(3, MerchantActionKind.BusinessApproved, "asha", Why, "XXXX0004, registered as Acme", Start.AddMinutes(2)),
            ],
            stored.History.Skip(1));
    }

    [Fact]
    public async Task TheLastBusinessSent_IsTheOneThatCounts_AlsoOfTwoSentAtOneMoment()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(services);
        var verification = Verification(services);

        for (var number = 0; number < 4; number++)
        {
            var refused = await verification.SendAsync(id, SandboxBusinesses.DifferentName, None);
            AssertSame(refused, (await StoredAsync(services, id)).Business);
            await verification.RejectAsync(id, refused.CheckId, "asha", Why, None);
            Assert.Equal((refused.CheckId, BusinessCheckStatus.Rejected), ((await StoredAsync(services, id)).Business!.CheckId, (await StoredAsync(services, id)).Business!.Status));
        }

        var last = await verification.SendAsync(id, SandboxBusinesses.Clean, None);
        AssertSame(last, (await StoredAsync(services, id)).Business);
        AssertSame(last, (await OverviewAsync(services, id)).Business);
        await verification.RevokeApprovalAsync(id, last.CheckId, "asha", Why, None);

        Assert.Equal(BusinessCheckStatus.Revoked, (await StoredAsync(services, id)).Business!.Status);
        Assert.Equal(["REJECTED", "REJECTED", "REJECTED", "REJECTED", "REVOKED"], await StatusesAsync(id));
    }

    [Fact]
    public async Task EverythingAVerificationCompanyCanFind_IsKept()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start), configure: services =>
            services.AddSingleton<IBusinessVerifier>(new Company(new BusinessReport(
                "a-company", new string('r', 128), new string('n', BusinessCheck.MaxRegisteredNameLength), Enum.GetValues<BusinessFinding>()))));
        var id = await OpenMerchantAsync(services);

        var sent = await Verification(services).SendAsync(id, "AB1234", None);

        Assert.Equal(Enum.GetValues<BusinessFinding>(), sent.Findings);
        AssertSame(sent, (await StoredAsync(services, id)).Business);
        AssertSame(sent, (await OverviewAsync(services, id)).Business);
    }

    [Fact]
    public async Task TheList_HasTheMerchantsWithoutABusinessToo()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var without = await OpenMerchantAsync(services);
        var with = await OpenMerchantAsync(services);
        var sent = await Verification(services).SendAsync(with, SandboxBusinesses.SimilarName, None);

        Assert.Null((await OverviewAsync(services, without)).Business);
        Assert.Equal((with, "Acme"), ((await OverviewAsync(services, with)).Details.ClientId, (await OverviewAsync(services, with)).Details.Name));
        AssertSame(sent, (await OverviewAsync(services, with)).Business);
    }

    [Fact]
    public async Task ChangingAnythingElse_LeavesTheBusiness()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(services);
        var sent = await Verification(services).SendAsync(id, SandboxBusinesses.Clean, None);

        await services.GetRequiredService<MerchantRegistry>().RenameAsync(id, "Another", "asha", Why, None);
        await services.GetRequiredService<MerchantRegistry>().CreateKeyAsync(id, null, None);
        await Assert.ThrowsAsync<GatewayRuleException>(() => Verification(services).SendAsync(id, SandboxBusinesses.Clean, None));

        AssertSame(sent, (await StoredAsync(services, id)).Business);
        Assert.Equal(["APPROVED"], await StatusesAsync(id));
    }

    /// <summary>
    /// An instance asks about one business of a merchant at a time, so each is sent to an instance of its own. The company answers nobody
    /// before all have asked, so they all come to the database at once.
    /// </summary>
    [Fact]
    public async Task OfManySentAtOnceOnSixInstances_OneIsKept()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(services);
        var company = new CompanyThatWaitsForAll(6);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            await using var instance = fixture.BuildServices(
                new ManualTimeProvider(Start), configure: services => services.AddSingleton<IBusinessVerifier>(company));
            try
            {
                return (await Verification(instance).SendAsync(id, "AB1234", None)).Reference;
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        })));

        var kept = await StoredAsync(services, id);
        Assert.Equal(kept.Business!.Reference, Assert.Single(outcomes, outcome => outcome != "BUSINESS_UNDER_REVIEW"));
        Assert.Equal((2, 2), (kept.Version, kept.History.Count));
        Assert.Equal(["UNDER_REVIEW"], await StatusesAsync(id));
    }

    [Fact]
    public async Task AStaleCopy_CannotPutADecidedBusinessBack()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var store = services.GetRequiredService<IMerchantStore>();
        var id = await OpenMerchantAsync(services);
        var sent = await Verification(services).SendAsync(id, SandboxBusinesses.DifferentName, None);
        var stale = await StoredAsync(services, id);
        await Verification(services).RejectAsync(id, sent.CheckId, "asha", Why, None);

        stale.ApproveBusiness(sent.CheckId, "ravi", Why, Start);
        await Assert.ThrowsAsync<MerchantConcurrencyException>(() => store.SaveAsync(stale, None));

        Assert.Equal(["REJECTED"], await StatusesAsync(id));
        Assert.Equal(3, (await StoredAsync(services, id)).History.Count);
    }

    [Fact]
    public async Task OfActivatingAMerchant_AndTakingItsApprovalBackAtOnce_OnlyOneHappens()
    {
        await using var one = fixture.BuildServices(new ManualTimeProvider(Start));
        await using var two = fixture.BuildServices(new ManualTimeProvider(Start));
        for (var round = 0; round < 10; round++)
        {
            var id = await OpenMerchantAsync(one);
            var sent = await Verification(one).SendAsync(id, SandboxBusinesses.Clean, None);

            var outcomes = await Task.WhenAll(
                OutcomeAsync(() => one.GetRequiredService<MerchantRegistry>().ActivateAsync(id, "asha", Why, None)),
                OutcomeAsync(() => Verification(two).RevokeApprovalAsync(id, sent.CheckId, "ravi", Why, None)));

            var kept = await StoredAsync(one, id);
            Assert.Contains(
                (outcomes[0], outcomes[1], kept.Status, kept.Business!.Status),
                new[]
                {
                    ("done", "MERCHANT_STILL_ACTIVE", MerchantStatus.Active, BusinessCheckStatus.Approved),
                    ("BUSINESS_NOT_VERIFIED", "done", MerchantStatus.Onboarding, BusinessCheckStatus.Revoked),
                });
        }

        static Task<string> OutcomeAsync(Func<Task<Merchant>> change) => Task.Run(async () =>
        {
            try
            {
                await change();
                return "done";
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        });
    }

    /// <summary>The database keeps the two apart by itself too, whatever wrote them: the later one waits, and then sees what the first did.</summary>
    [Theory]
    [InlineData(TakeBack, Activate, "its business must be verified first")]
    [InlineData(Activate, TakeBack, "is active or on the higher limits")]
    [InlineData(TakeBack, Raise, "its business must be verified first")]
    [InlineData(Raise, TakeBack, "is active or on the higher limits")]
    public async Task InTheDatabase_TheLaterOfTheTwoWaits_AndIsRefused(string first, string later, string refusal)
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(services);
        await Verification(services).SendAsync(id, SandboxBusinesses.Clean, None);
        await using var one = new NpgsqlConnection(fixture.ConnectionString);
        await using var two = new NpgsqlConnection(fixture.ConnectionString);
        await using var watching = new NpgsqlConnection(fixture.ConnectionString);
        await Task.WhenAll(one.OpenAsync(None), two.OpenAsync(None), watching.OpenAsync(None));

        await using var transaction = await one.BeginTransactionAsync(None);
        Assert.Equal(1, await ChangeAsync(one, first));
        var waiting = ChangeAsync(two, later);
        await using var blocked = new NpgsqlCommand($"SELECT cardinality(pg_blocking_pids({two.ProcessID})) > 0", watching);
        for (var look = 0; !(bool)(await blocked.ExecuteScalarAsync(None))!; look++)
        {
            Assert.False(waiting.IsCompleted, "It did not wait for the first.");
            Assert.True(look < 500, "It neither ended nor waited for the first.");
            await Task.Delay(20, None);
        }

        await transaction.CommitAsync(None);

        var error = await Assert.ThrowsAsync<PostgresException>(() => waiting);
        Assert.Equal("LG004", error.SqlState);
        Assert.Contains(refusal, error.MessageText, StringComparison.Ordinal);

        async Task<int> ChangeAsync(NpgsqlConnection connection, string change)
        {
            await using var command = new NpgsqlCommand(change, connection);
            command.Parameters.AddWithValue("client", id);
            return await command.ExecuteNonQueryAsync(None);
        }
    }

    [Fact]
    public async Task TheWholeNumber_IsNowhereInTheDatabase()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(services);
        await Assert.ThrowsAsync<GatewayRuleException>(() => Verification(services).SendAsync(id, SandboxBusinesses.NotFound, None));
        await Verification(services).SendAsync(id, SandboxBusinesses.Clean, None);

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var command = new NpgsqlCommand(
            """
            SELECT (SELECT string_agg(kept::text, ' ') FROM gateway.merchant_business_check AS kept WHERE client_id = @client)
                || (SELECT string_agg(kept::text, ' ') FROM gateway.merchant_action AS kept WHERE client_id = @client)
            """,
            connection);
        command.Parameters.AddWithValue("client", id);
        var kept = (string)(await command.ExecuteScalarAsync(None))!;

        Assert.Contains("XXXX0001", kept, StringComparison.Ordinal);
        Assert.Contains("XXXX0007", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("TESTBIZ", kept, StringComparison.OrdinalIgnoreCase);
    }

    private static BusinessVerification Verification(ServiceProvider services) => services.GetRequiredService<BusinessVerification>();

    private static async Task<Merchant> StoredAsync(ServiceProvider services, string id) =>
        (await services.GetRequiredService<IMerchantStore>().FindAsync(id, None))!;

    private static async Task<MerchantOverview> OverviewAsync(ServiceProvider services, string id) =>
        Assert.Single(await services.GetRequiredService<IMerchantStore>().ListAsync(None), merchant => merchant.Details.ClientId == id);

    private static async Task<string> OpenMerchantAsync(ServiceProvider services)
    {
        var id = $"pg-business-{Guid.NewGuid():N}";
        await services.GetRequiredService<MerchantRegistry>().OpenAsync(id, "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        return id;
    }

    /// <summary>Two checks are the same in every part; what was found is compared one by one.</summary>
    private static void AssertSame(BusinessCheck expected, BusinessCheck? actual)
    {
        Assert.Equal(expected.Findings, actual!.Findings);
        Assert.Equal(expected, actual with { Findings = expected.Findings });
    }

    /// <summary>Where every business the merchant ever sent stands, in the order they were sent.</summary>
    private async Task<List<string>> StatusesAsync(string clientId)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var command = new NpgsqlCommand(
            "SELECT status FROM gateway.merchant_business_check WHERE client_id = @client ORDER BY check_number", connection);
        command.Parameters.AddWithValue("client", clientId);
        await using var reader = await command.ExecuteReaderAsync(None);
        var statuses = new List<string>();
        while (await reader.ReadAsync(None))
        {
            statuses.Add(reader.GetString(0));
        }

        return statuses;
    }

    private sealed class Company(BusinessReport report) : IBusinessVerifier
    {
        public Task<BusinessReport?> CheckAsync(BusinessNumber number, string merchantName, CancellationToken cancellationToken) =>
            Task.FromResult<BusinessReport?>(report);
    }

    private sealed class CompanyThatWaitsForAll(int all) : IBusinessVerifier
    {
        private readonly TaskCompletionSource _allAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public async Task<BusinessReport?> CheckAsync(BusinessNumber number, string merchantName, CancellationToken cancellationToken)
        {
            var asked = Interlocked.Increment(ref _asked);
            if (asked == all)
            {
                _allAsked.SetResult();
            }

            await _allAsked.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return new BusinessReport("a-company", $"chk_{asked}", "Somebody Else", []);
        }
    }
}
