using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Tests;

/// <summary>One place answers for every merchant: its name, the limits it is on, its terms and its webhook.</summary>
public sealed class MerchantDirectoryTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static readonly MerchantProfile Acme = new(
        "acme", "Acme Books", MerchantTier.Verified, new MerchantTerms(new MerchantFeeTerms(ServiceFeeBasisPoints: 100)), new Uri("https://acme.example/done"));

    private static readonly MerchantWebhookTarget AcmeWebhook = new(new Uri("https://acme.example/hook"), new string('s', 32));

    [Fact]
    public async Task AMerchantInTheSettings_IsFoundAsItIsWrittenThere()
    {
        var directory = new MerchantDirectory(new Settings());

        Assert.Same(Acme, await directory.FindAsync("acme", None));
        Assert.Equal("Acme Books", await directory.NameAsync("acme", None));
        Assert.Equal(MerchantTier.Verified, await directory.TierAsync("acme", None));
        Assert.Equal(100, (await directory.TermsAsync("acme", None)).Fees.ServiceFeeBasisPoints);
    }

    [Fact]
    public async Task AMerchantTheGatewayDoesNotKnow_HasNoProfile_AndIsOnTheStandardRules()
    {
        var directory = new MerchantDirectory(new Settings());

        Assert.Null(await directory.FindAsync("gone", None));
        Assert.Equal("gone", await directory.NameAsync("gone", None));
        Assert.Equal(MerchantTier.Standard, await directory.TierAsync("gone", None));
        Assert.Same(MerchantTerms.Standard, await directory.TermsAsync("gone", None));
        Assert.Null(await directory.FindAsync("ACME", None)); // IDs are matched exactly
    }

    [Fact]
    public async Task ABlankMerchant_IsAMistakeInTheCaller()
    {
        var directory = new MerchantDirectory(new Settings());

        await Assert.ThrowsAsync<ArgumentException>(() => directory.FindAsync(" ", None));
    }

    [Fact]
    public async Task AListOfNames_HasEveryMerchantAskedForOnce_AndTheIdOfOneNotKnown()
    {
        var names = await new MerchantDirectory(new Settings()).NamesAsync(["acme", "gone", "acme"], None);

        Assert.Equal(2, names.Count);
        Assert.Equal(("Acme Books", "gone"), (names["acme"], names["gone"]));
        Assert.Empty(await new MerchantDirectory(new Settings()).NamesAsync([], None));
    }

    [Fact]
    public async Task AWebhook_IsFoundForTheMerchantThatHasOne()
    {
        var targets = new MerchantWebhookTargets(new Settings());

        Assert.Same(AcmeWebhook, await targets.FindAsync("acme", None));
        Assert.Null(await targets.FindAsync("gone", None));
    }

    [Fact]
    public void WithNobodyToSayWhoTheMerchantsAre_AnyIdIsOne_AndTheVerifiedListStillCounts()
    {
        var any = new AnyMerchant(Microsoft.Extensions.Options.Options.Create(new RiskOptions { VerifiedMerchants = "acme" }));

        Assert.Equal(new MerchantProfile("someone", "someone", MerchantTier.Standard, MerchantTerms.Standard), any.Find("someone"));
        Assert.Equal(MerchantTier.Verified, any.Find("acme")!.Tier);
        Assert.Null(any.WebhookTarget("acme"));
    }

    private sealed class Settings : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All => [Acme];

        public MerchantProfile? Find(string clientId) => clientId == Acme.ClientId ? Acme : null;

        public MerchantWebhookTarget? WebhookTarget(string clientId) => clientId == Acme.ClientId ? AcmeWebhook : null;
    }
}
