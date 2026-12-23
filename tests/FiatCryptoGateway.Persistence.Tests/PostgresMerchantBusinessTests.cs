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

    [Fact]
    public async Task OfManySentAtOnceOnTwoInstances_OneIsKept()
    {
        await using var one = fixture.BuildServices(new ManualTimeProvider(Start));
        await using var two = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(one);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(number => Task.Run(async () =>
        {
            try
            {
                return (await Verification(number % 2 == 0 ? one : two).SendAsync(id, SandboxBusinesses.DifferentName, None)).Reference;
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        })));

        var kept = await StoredAsync(two, id);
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
}
