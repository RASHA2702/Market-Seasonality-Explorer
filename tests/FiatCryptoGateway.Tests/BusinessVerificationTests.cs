using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Having merchants' businesses checked: whom is asked and when, what is kept of the answer, and who decides.</summary>
public sealed class BusinessVerificationTests
{
    private const string Acme = "acme-books";
    private const string Why = "Spoke to the owner.";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 9, 30, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly InMemoryMerchantStore _store = new();
    private readonly LogSink _log = new();

    [Fact]
    public async Task ACleanBusiness_IsVerifiedAtOnce_AndKept()
    {
        var verification = await OpenAcmeAsync();

        var check = await verification.SendAsync(Acme, "testbiz-0001", None);

        Assert.Equal((BusinessCheckStatus.Approved, "XXXX0001", "Acme Books", Start), (check.Status, check.Registration, check.RegisteredName, check.SentAt));
        Assert.Same(check, (await GetAsync()).Business);
        Assert.Same(check, Assert.Single(await _store.ListAsync(None)).Business);
        Assert.Equal("BUSINESS_ALREADY_VERIFIED", await RefusedAsync(() => verification.SendAsync(Acme, SandboxBusinesses.Clean, None)));
    }

    [Fact]
    public async Task ABusinessThatIsNotClear_WaitsForAReviewer_WhoApprovesIt()
    {
        var verification = await OpenAcmeAsync();
        var check = await verification.SendAsync(Acme, SandboxBusinesses.OwnerInPublicOffice, None);
        Assert.Equal(BusinessCheckStatus.UnderReview, check.Status);
        _time.Advance(TimeSpan.FromHours(2));

        var after = await verification.ApproveAsync(Acme, check.CheckId, "asha", Why, None);

        Assert.Equal(check with { Status = BusinessCheckStatus.Approved, Since = Start.AddHours(2) }, after.Business);
        Assert.Equal(after.Business, (await GetAsync()).Business);
        Assert.Equal((MerchantActionKind.BusinessApproved, "asha", Why), (after.History[^1].Kind, after.History[^1].Actor, after.History[^1].Reason));
    }

    [Fact]
    public async Task ARejectedBusiness_CanBeFollowedByAnother_WhoseApprovalCanBeTakenBack()
    {
        var verification = await OpenAcmeAsync();
        var first = await verification.SendAsync(Acme, SandboxBusinesses.DifferentName, None);

        var rejected = await verification.RejectAsync(Acme, first.CheckId, "asha", "Another company's.", None);
        Assert.Equal(BusinessCheckStatus.Rejected, rejected.Business!.Status);
        Assert.Equal(rejected.Business, (await GetAsync()).Business);
        var second = await verification.SendAsync(Acme, SandboxBusinesses.Clean, None);
        Assert.NotEqual(first.CheckId, second.CheckId);
        var revoked = await verification.RevokeApprovalAsync(Acme, second.CheckId, "ravi", "The owner sold it.", None);

        Assert.Equal(BusinessCheckStatus.Revoked, revoked.Business!.Status);
        Assert.Equal(revoked.Business, (await GetAsync()).Business);
        Assert.Equal(
            [
                (MerchantActionKind.BusinessSent, Acme), (MerchantActionKind.BusinessRejected, "asha"), (MerchantActionKind.BusinessSent, Acme),
                (MerchantActionKind.BusinessApprovalRevoked, "ravi"),
            ],
            revoked.History.Skip(1).Select(action => (action.Kind, action.Actor)));
    }

    [Fact]
    public async Task ANumberNobodyKnows_IsRefused_AndCountsAsATry()
    {
        var verification = await OpenAcmeAsync();

        for (var number = 0; number < Merchant.MaxBusinessChecksInADay; number++)
        {
            Assert.Equal("BUSINESS_NOT_FOUND", await RefusedAsync(() => verification.SendAsync(Acme, SandboxBusinesses.NotFound, None)));
        }

        var merchant = await GetAsync();
        Assert.Null(merchant.Business);
        Assert.Equal(Merchant.MaxBusinessChecksInADay, merchant.History.Count(action => action is { Kind: MerchantActionKind.BusinessNotFound, Detail: "XXXX0007" }));
        Assert.Equal("TOO_MANY_BUSINESS_CHECKS", await RefusedAsync(() => verification.SendAsync(Acme, SandboxBusinesses.Clean, None)));
        _time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(BusinessCheckStatus.Approved, (await verification.SendAsync(Acme, SandboxBusinesses.Clean, None)).Status);
    }

    [Fact]
    public async Task WhenTheCompanyDoesNotAnswer_NothingIsKept_AndTheLogSaysSoWithoutTheNumber()
    {
        var verification = await OpenAcmeAsync();

        Assert.Equal("BUSINESS_CHECK_UNAVAILABLE", await RefusedAsync(() => verification.SendAsync(Acme, SandboxBusinesses.NoAnswer, None)));

        var merchant = await GetAsync();
        Assert.Null(merchant.Business);
        Assert.Single(merchant.History);
        var line = Assert.Single(_log.Lines);
        Assert.StartsWith("Warning: The verification company could not check the business of merchant acme-books; nothing was kept.", line, StringComparison.Ordinal);
        Assert.Contains(nameof(TimeoutException), line, StringComparison.Ordinal);
        Assert.DoesNotContain("0008", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARealNumber_IsRefused_AndNeitherKeptNorLogged()
    {
        var verification = await OpenAcmeAsync();

        Assert.Equal("TEST_BUSINESSES_ONLY", await RefusedAsync(() => verification.SendAsync(Acme, "ABCDE1234F", None)));

        Assert.Single((await GetAsync()).History);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task ACompanyThatDoesNotAnswerInTime_IsAnOutage_HoweverItsClientReportsIt()
    {
        var verification = await OpenAcmeAsync(new Company((_, _) => throw new TaskCanceledException())); // as an HTTP client reports its own timeout

        Assert.Equal("BUSINESS_CHECK_UNAVAILABLE", await RefusedAsync(() => verification.SendAsync(Acme, SandboxBusinesses.Clean, None)));

        Assert.Single((await GetAsync()).History);
        Assert.Contains(nameof(TaskCanceledException), Assert.Single(_log.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallThatIsGivenUp_IsNotTakenForAnOutage()
    {
        using var merchant = new CancellationTokenSource();
        var givenUp = Failures.GivenUpBy(merchant);
        var verification = await OpenAcmeAsync(new Company((_, _) => throw givenUp()));

        await Assert.ThrowsAsync<OperationCanceledException>(() => verification.SendAsync(Acme, SandboxBusinesses.Clean, merchant.Token));

        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task TheCompany_IsAskedAboutTheWholeNumber_WithTheMerchantsName()
    {
        var company = new Company((number, name) => new BusinessReport("a-company", $"for {number.Value} and {name}", name, []));
        var verification = await OpenAcmeAsync(company);

        var check = await verification.SendAsync(Acme, "ab 12-34 cd", None);

        Assert.Equal(("for AB1234CD and Acme Books", "XXXX34CD"), (check.Reference, check.Registration));
        Assert.Equal(1, company.Asked);
    }

    [Fact]
    public async Task TheCompany_IsNotAskedForNothing()
    {
        var company = new Company((_, _) => new BusinessReport("a-company", "chk_1", "Globex Tea", []));
        var verification = await OpenAcmeAsync(company);

        Assert.Equal("INVALID_BUSINESS_NUMBER", await RefusedAsync(() => verification.SendAsync(Acme, "no.", None)));
        Assert.Equal("MERCHANT_KEPT_IN_SETTINGS", await RefusedAsync(() => verification.SendAsync("from-settings", "AB1234", None)));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => verification.SendAsync("nobody", "AB1234", None));
        Assert.Equal(0, company.Asked);
        await verification.SendAsync(Acme, "AB1234", None);
        Assert.Equal("BUSINESS_UNDER_REVIEW", await RefusedAsync(() => verification.SendAsync(Acme, "AB1234", None)));

        Assert.Equal(1, company.Asked);
    }

    [Fact]
    public async Task WhileTheCompanyLooks_ItIsAskedNothingElseAboutThisMerchant()
    {
        using var answer = new ManualResetEventSlim();
        var company = new Company((number, _) =>
        {
            Assert.True(number.Value != "AB1111" || answer.Wait(TimeSpan.FromSeconds(30)));
            return null;
        });
        var verification = await OpenAcmeAsync(company);
        await Registry().OpenAsync("globex-tea", "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        var first = verification.SendAsync(Acme, "AB1111", None);

        for (var time = 1; time <= 20; time++)
        {
            Assert.Equal("BUSINESS_CHECK_UNAVAILABLE", await RefusedAsync(() => verification.SendAsync(Acme, "AB2222", None)));
        }

        Assert.Equal("BUSINESS_NOT_FOUND", await RefusedAsync(() => verification.SendAsync("globex-tea", "AB3333", None)));
        Assert.Equal(2, company.Asked);
        answer.Set();
        Assert.Equal("BUSINESS_NOT_FOUND", await RefusedAsync(() => first));
        Assert.Equal("BUSINESS_NOT_FOUND", await RefusedAsync(() => verification.SendAsync(Acme, "AB2222", None)));
        Assert.Equal(3, company.Asked);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task OfTwoSentAtOnce_ToTwoCopiesOfTheGateway_OneIsKept()
    {
        using var bothAsked = new Barrier(2);
        var company = new Company((number, _) =>
        {
            Assert.True(bothAsked.SignalAndWait(TimeSpan.FromSeconds(30)));
            return new BusinessReport("a-company", number.Value, "Globex Tea", []);
        });
        var (here, elsewhere) = (await OpenAcmeAsync(company), Verification(company));

        var outcomes = await Task.WhenAll(new[] { (here, "AB1111"), (elsewhere, "AB2222") }.Select(sent => Task.Run(async () =>
        {
            var (verification, number) = sent;
            try
            {
                return (await verification.SendAsync(Acme, number, None)).Reference;
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        })));

        var kept = await GetAsync();
        Assert.Equal(new[] { "BUSINESS_UNDER_REVIEW", kept.Business!.Reference }.Order(), outcomes.Order());
        Assert.Equal((2, 2), (kept.Version, kept.History.Count));
    }

    [Fact]
    public async Task ANameChangedMeanwhile_IsTheOneCompared()
    {
        MerchantRegistry? registry = null;
        var verification = await OpenAcmeAsync(new Company((_, name) =>
        {
            registry!.RenameAsync(Acme, "Globex Tea", "asha", Why, None).GetAwaiter().GetResult();
            return new BusinessReport("a-company", "chk_1", name, []);
        }));
        registry = Registry();

        var check = await verification.SendAsync(Acme, "AB1234", None);

        Assert.Equal(("Acme Books", NameMatch.Different, BusinessCheckStatus.UnderReview), (check.RegisteredName, check.NameMatch, check.Status));
    }

    [Theory]
    [InlineData(BusinessCheckStatus.UnderReview, "UnderReview")]
    [InlineData(BusinessCheckStatus.Approved, "Verified")]
    [InlineData(BusinessCheckStatus.Rejected, "NotAccepted")]
    [InlineData(BusinessCheckStatus.Revoked, "NotAccepted")]
    public async Task AMerchantSeesWhereItsBusinessStands_AndNotWhoDecidedWhat(BusinessCheckStatus status, string seen)
    {
        var verification = await OpenAcmeAsync();
        var check = await verification.SendAsync(Acme, SandboxBusinesses.SimilarName, None);

        Assert.Equal(seen, BusinessCheckView.Status(check with { Status = status }));
    }

    [Fact]
    public async Task EncryptingASecretAgain_LeavesTheBusiness()
    {
        var verification = await OpenAcmeAsync();
        var merchant = await GetAsync();
        merchant.SetWebhook(Guid.NewGuid(), "https://shop.example.com/hooks", "one text", Start);
        await _store.SaveAsync(merchant, None);
        var check = await verification.SendAsync(Acme, SandboxBusinesses.Clean, None);

        Assert.True(await _store.ReplaceSecretAsync(Assert.Single(await _store.ListSecretsAsync(None)), "another", None));

        Assert.Same(check, (await GetAsync()).Business);
    }

    private async Task<BusinessVerification> OpenAcmeAsync(IBusinessVerifier? company = null)
    {
        await Registry().OpenAsync(Acme, "Acme Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        return Verification(company ?? new SandboxBusinessVerifier());
    }

    private BusinessVerification Verification(IBusinessVerifier company) =>
        new(Registry(), company, _time, new CapturingLogger<BusinessVerification>(_log));

    private readonly InMemoryOrderLocks _locks = new();

    private MerchantRegistry Registry() => new(_store, new Settings(), Options.Create(new ReviewerAccessOptions()), _locks, _time);

    private async Task<Merchant> GetAsync() => (await _store.FindAsync(Acme, None))!;

    private static async Task<string> RefusedAsync(Func<Task> change) => (await Assert.ThrowsAsync<GatewayRuleException>(change)).Code;

    /// <summary>A verification company that says what the test tells it to.</summary>
    private sealed class Company(Func<BusinessNumber, string, BusinessReport?> answer) : IBusinessVerifier
    {
        private int _asked;

        public int Asked => _asked;

        public async Task<BusinessReport?> CheckAsync(BusinessNumber number, string merchantName, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            await Task.Yield();
            return answer(number, merchantName);
        }
    }

    private sealed class Settings : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All => [new("from-settings", "From the settings", MerchantTier.Standard, MerchantTerms.Standard)];

        public MerchantProfile? Find(string clientId) => All.FirstOrDefault(merchant => merchant.ClientId == clientId);

        public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
    }
}
