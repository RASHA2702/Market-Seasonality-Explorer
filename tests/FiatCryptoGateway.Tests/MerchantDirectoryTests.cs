using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>One place answers for every merchant: its name, the limits it is on, its terms and its webhook.</summary>
public sealed class MerchantDirectoryTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero);

    private static readonly MerchantProfile Acme = new(
        "acme", "Acme Books", MerchantTier.Verified, new MerchantTerms(new MerchantFeeTerms(ServiceFeeBasisPoints: 100)), new Uri("https://acme.example/done"));

    private static readonly MerchantWebhookTarget AcmeWebhook = new(new Uri("https://acme.example/hook"), new string('s', 32));

    private readonly CountingStore _kept = new();
    private readonly SecretProtector _protector = new(Microsoft.Extensions.Options.Options.Create(new SecretsOptions()), [new TemporarySecretsKey()]);

    [Fact]
    public async Task AMerchantInTheSettings_IsFoundAsItIsWrittenThere()
    {
        var directory = new MerchantDirectory(new Settings(), _kept);

        Assert.Same(Acme, await directory.FindAsync("acme", None));
        Assert.Equal("Acme Books", await directory.NameAsync("acme", None));
        Assert.Equal(MerchantTier.Verified, await directory.TierAsync("acme", None));
        Assert.Equal(100, (await directory.TermsAsync("acme", None)).Fees.ServiceFeeBasisPoints);
        Assert.Equal(MerchantStatus.Active, Acme.Status);
        Assert.Empty(_kept.Asked); // the settings know, so the storage is not asked
    }

    [Fact]
    public async Task AMerchantTheGatewayKeeps_IsFoundAsStaffSetItUp_AndAChangeCountsAtOnce()
    {
        var globex = Merchant.Open("globex", "Globex Tea", new MerchantFeeTerms(FixedFee: 2m), new MerchantScheduleTerms(DelayDays: 3), "asha", "Signed.", Now);
        await _kept.AddAsync(globex, None);
        var directory = new MerchantDirectory(new Settings(), _kept);

        Assert.Equal(
            new MerchantProfile(
                "globex",
                "Globex Tea",
                MerchantTier.Standard,
                new MerchantTerms(new MerchantFeeTerms(FixedFee: 2m), new MerchantScheduleTerms(DelayDays: 3)),
                CheckoutReturnUrl: null,
                MerchantStatus.Onboarding),
            await directory.FindAsync("globex", None));
        Assert.Null(await directory.FindAsync("GLOBEX", None));

        globex.WithVerifiedBusiness(Now).Activate("asha", "Checked.", Now);
        globex.SetTier(MerchantTier.Verified, "asha", "Full checks.", Now);
        globex.Rename("Globex Tea and Coffee", "asha", "New name.", Now);
        globex.SetTerms(new MerchantFeeTerms(80), MerchantScheduleTerms.None, "asha", "Agreed.", Now);
        globex.SetReturnUrl("https://globex.example/thanks", Now);
        await _kept.SaveAsync(globex, None);

        Assert.Equal(MerchantStatus.Active, (await directory.FindAsync("globex", None))!.Status);
        Assert.Equal(new Uri("https://globex.example/thanks"), (await directory.FindAsync("globex", None))!.CheckoutReturnUrl);
        Assert.Equal(MerchantTier.Verified, await directory.TierAsync("globex", None));
        Assert.Equal("Globex Tea and Coffee", await directory.NameAsync("globex", None));
        Assert.Equal(new MerchantTerms(new MerchantFeeTerms(80), MerchantScheduleTerms.None), await directory.TermsAsync("globex", None));
    }

    [Fact]
    public async Task AMerchantTheGatewayDoesNotKnow_HasNoProfile_AndIsOnTheStandardRules()
    {
        var directory = new MerchantDirectory(new Settings(), _kept);

        Assert.Null(await directory.FindAsync("gone", None));
        Assert.Equal("gone", await directory.NameAsync("gone", None));
        Assert.Equal(MerchantTier.Standard, await directory.TierAsync("gone", None));
        Assert.Same(MerchantTerms.Standard, await directory.TermsAsync("gone", None));
        Assert.Null(await directory.FindAsync("ACME", None)); // IDs are matched exactly
    }

    [Fact]
    public async Task ABlankMerchant_IsAMistakeInTheCaller()
    {
        var directory = new MerchantDirectory(new Settings(), _kept);

        await Assert.ThrowsAsync<ArgumentException>(() => directory.FindAsync(" ", None));
    }

    [Fact]
    public async Task AListOfNames_HasEveryMerchantAskedForOnce_AndTheIdOfOneNotKnown()
    {
        var names = await new MerchantDirectory(new Settings(), _kept).NamesAsync(["acme", "gone", "acme"], None);

        Assert.Equal(2, names.Count);
        Assert.Equal(("Acme Books", "gone"), (names["acme"], names["gone"]));
        Assert.Empty(await new MerchantDirectory(new Settings(), _kept).NamesAsync([], None));
    }

    [Fact]
    public async Task TheNamesInAList_ComeFromTheSettingsAndFromTheStorage_WhichIsAskedOnce()
    {
        await _kept.AddAsync(Merchant.Open("globex", "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", "Signed.", Now), None);
        await _kept.AddAsync(Merchant.Open("initech", "Initech", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", "Signed.", Now), None);

        var names = await new MerchantDirectory(new Settings(), _kept).NamesAsync(["initech", "gone", "acme", "globex", "initech"], None);

        Assert.Equal(
            [("acme", "Acme Books"), ("globex", "Globex Tea"), ("gone", "gone"), ("initech", "Initech")],
            names.OrderBy(name => name.Key, StringComparer.Ordinal).Select(name => (name.Key, name.Value)));
        Assert.Equal(["initech", "gone", "globex"], Assert.Single(_kept.Asked)); // and not about the one in the settings
    }

    [Fact]
    public async Task AWebhookInTheSettings_IsUsedAsItIsWrittenThere()
    {
        var targets = Targets();

        Assert.Same(AcmeWebhook, await targets.FindAsync("acme", None));
        Assert.False(AcmeWebhook.OnTheInternetOnly); // whoever writes the settings may name any place
        Assert.Empty(_kept.Asked);
        Assert.Null(await targets.FindAsync("gone", None));
    }

    [Fact]
    public async Task AWebhookTheMerchantSet_IsReadFromStorage_AndMustBeOnTheInternet()
    {
        var globex = Merchant.Open("globex", "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", "Signed.", Now);
        await _kept.AddAsync(globex, None);
        Assert.Null(await Targets().FindAsync("globex", None));

        globex.SetWebhook(Guid.NewGuid(), "https://globex.example/hook", _protector.Protect("the secret", MerchantSecrets.Webhook("globex")), Now);
        await _kept.SaveAsync(globex, None);

        Assert.Equal(new MerchantWebhookTarget(new Uri("https://globex.example/hook"), "the secret", OnTheInternetOnly: true), await Targets().FindAsync("globex", None));
        Assert.False((await Targets(allowLocal: true).FindAsync("globex", None))!.OnTheInternetOnly);
    }

    [Fact]
    public async Task AWebhookSecretOfAnotherMerchant_OrUnderAKeyThatIsGone_CannotBeUsed()
    {
        var globex = Merchant.Open("globex", "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", "Signed.", Now);
        globex.SetWebhook(Guid.NewGuid(), "https://globex.example/hook", _protector.Protect("the secret", MerchantSecrets.Webhook("initech")), Now);
        await _kept.AddAsync(globex, None);

        await Assert.ThrowsAsync<SecretUnreadableException>(() => Targets().FindAsync("globex", None));
    }

    private MerchantWebhookTargets Targets(bool allowLocal = false) =>
        new(new Settings(), _kept, _protector, Microsoft.Extensions.Options.Options.Create(new MerchantSettingsOptions { AllowLocalUrls = allowLocal }));

    [Fact]
    public void WithNobodyToSayWhoTheMerchantsAre_AnyIdIsOne_AndTheVerifiedListStillCounts()
    {
        var any = new AnyMerchant(Microsoft.Extensions.Options.Options.Create(new RiskOptions { VerifiedMerchants = "acme" }));

        Assert.Equal(new MerchantProfile("someone", "someone", MerchantTier.Standard, MerchantTerms.Standard), any.Find("someone"));
        Assert.Equal(MerchantTier.Verified, any.Find("acme")!.Tier);
        Assert.Null(any.WebhookTarget("acme"));
    }

    /// <summary>The in-memory store, noting which merchants it is asked about, one entry for each question.</summary>
    private sealed class CountingStore : IMerchantStore
    {
        private readonly InMemoryMerchantStore _store = new();

        public List<IReadOnlyCollection<string>> Asked { get; } = [];

        public Task<IReadOnlyList<MerchantDetails>> FindDetailsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken)
        {
            Asked.Add(clientIds);
            return _store.FindDetailsAsync(clientIds, cancellationToken);
        }

        public Task<Merchant?> FindAsync(string clientId, CancellationToken cancellationToken) => _store.FindAsync(clientId, cancellationToken);

        public Task<IReadOnlyList<MerchantOverview>> ListAsync(CancellationToken cancellationToken) => _store.ListAsync(cancellationToken);

        public Task<bool> AddAsync(Merchant merchant, CancellationToken cancellationToken) => _store.AddAsync(merchant, cancellationToken);

        public Task SaveAsync(Merchant merchant, CancellationToken cancellationToken) => _store.SaveAsync(merchant, cancellationToken);

        public Task<MerchantKeyOwner?> FindKeyAsync(string keySha256, CancellationToken cancellationToken) => _store.FindKeyAsync(keySha256, cancellationToken);

        public Task RecordKeyUseAsync(Guid keyId, DateTimeOffset usedAt, CancellationToken cancellationToken) => _store.RecordKeyUseAsync(keyId, usedAt, cancellationToken);

        public Task<MerchantSignInOwner?> FindSignInAsync(string clientId, CancellationToken cancellationToken) => _store.FindSignInAsync(clientId, cancellationToken);

        public Task<string?> FindInvitedAsync(string tokenSha256, CancellationToken cancellationToken) => _store.FindInvitedAsync(tokenSha256, cancellationToken);

        public Task<MerchantWebhook?> FindWebhookAsync(string clientId, CancellationToken cancellationToken)
        {
            Asked.Add([clientId]);
            return _store.FindWebhookAsync(clientId, cancellationToken);
        }

        public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken) => _store.ListSecretsAsync(cancellationToken);

        public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken) =>
            _store.ReplaceSecretAsync(secret, text, cancellationToken);
    }

    private sealed class Settings : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All => [Acme];

        public MerchantProfile? Find(string clientId) => clientId == Acme.ClientId ? Acme : null;

        public MerchantWebhookTarget? WebhookTarget(string clientId) => clientId == Acme.ClientId ? AcmeWebhook : null;
    }
}
