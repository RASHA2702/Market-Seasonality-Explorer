using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// A merchant's own fee terms reach every kind of quote through the real services: the merchant's terms are laid over the gateway's
/// rules, and another merchant on the same request stays on the gateway's rules.
/// </summary>
public sealed class MerchantFeeTermsServiceTests : IDisposable
{
    private const string Standard = "client-a";
    private const string Custom = "client-custom";
    private const string Wallet = "0x1111111111111111111111111111111111111111";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ServiceProvider _services;

    public MerchantFeeTermsServiceTests()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Gateway:Settlement:CoolingOffHours"] = "0",
                ["Gateway:Fiat:Provider"] = "SandboxPartner",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new ManualTimeProvider(Fixtures.Start));
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // Registered first, so the gateway's own default (any merchant, on the standard rules) does not replace it.
        services.AddSingleton<IConfiguredMerchants>(new FeeTerms(new Dictionary<string, MerchantFeeTerms>
        {
            [Custom] = new(ServiceFeeBasisPoints: 100, FixedFee: 2m),
        }));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        services.AddCryptoPayments(configuration);
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task ACardOrUpiQuote_UsesTheMerchantsOwnTerms_AndAnotherMerchantStaysOnTheGatewaysRules()
    {
        var onRamp = _services.GetRequiredService<OnRampService>();
        var command = new CreateQuoteCommand("INR", 10_000m, "USDC@ethereum");

        var standard = await onRamp.CreateQuoteAsync(Standard, command, None);
        var custom = await onRamp.CreateQuoteAsync(Custom, command, None);

        Assert.Equal(("150.00", "27.00", "sandbox-2"), (standard.ServiceFee.ToFixedString(), standard.Gst.ToFixedString(), standard.PricingPolicyVersion));
        Assert.Equal(("102.00", "18.36", "sandbox-2/client-custom"), (custom.ServiceFee.ToFixedString(), custom.Gst.ToFixedString(), custom.PricingPolicyVersion));
        Assert.True(custom.DestinationAmount.Amount > standard.DestinationAmount.Amount, "the merchant on lower fees is left with more to convert");
    }

    [Fact]
    public async Task APaymentMadeInCrypto_IsQuotedWithTheMerchantsOwnTerms()
    {
        var standard = await CreatePaymentAsync(Standard);
        var custom = await CreatePaymentAsync(Custom);

        // 118 USDC: 1.5% is 1.77; 1% is 1.18, plus 2 rupees at 0.0118 (0.0236).
        Assert.Equal(("1.770000", "sandbox-2"), (Terms(standard).ServiceFee.ToFixedString(), standard.Quote.PricingPolicyVersion));
        Assert.Equal(("1.203600", "sandbox-2/client-custom"), (Terms(custom).ServiceFee.ToFixedString(), custom.Quote.PricingPolicyVersion));
    }

    [Fact]
    public async Task WithNothingToSayOtherwise_EveryMerchantIsOnTheStandardRules()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(new ConfigurationBuilder().Build());
        services.AddInMemoryStores();
        using var provider = services.BuildServiceProvider();

        var terms = await provider.GetRequiredService<MerchantDirectory>().TermsAsync("anyone", None);

        Assert.False(terms.Fees.IsCustom);
        Assert.False(terms.Schedule.IsCustom);
    }

    private static StablecoinTerms Terms(CryptoPaymentOrder payment) => (StablecoinTerms)payment.Quote.Settlement;

    private async Task<CryptoPaymentOrder> CreatePaymentAsync(string clientId)
    {
        var settlement = _services.GetRequiredService<SettlementService>();
        var (wallet, _) = await settlement.RegisterAsync(clientId, "ethereum", Wallet, null, None);
        if (wallet.Status == SettlementWalletStatus.UnderReview)
        {
            await settlement.ApproveAsync(wallet.WalletId, "officer", "Test wallet, approved for this scenario.", None);
        }

        return await _services.GetRequiredService<CryptoPaymentService>().CreateAsync(
            clientId, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);
    }

    private sealed class FeeTerms(IReadOnlyDictionary<string, MerchantFeeTerms> fees) : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All => [];

        public MerchantProfile? Find(string clientId) =>
            new(clientId, clientId, MerchantTier.Standard, fees.TryGetValue(clientId, out var terms) ? new MerchantTerms(terms) : MerchantTerms.Standard);

        public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
    }
}
