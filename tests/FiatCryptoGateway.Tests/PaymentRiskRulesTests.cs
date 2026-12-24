using System.Globalization;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Tests;

/// <summary>The rules that judge a payment before the network is asked, and the settings they come from.</summary>
public sealed class PaymentRiskRulesTests
{
    private static readonly RiskPolicy Policy = new RiskOptions().ToPolicy();

    [Fact]
    public void AnOrdinaryPayment_IsAllowed()
    {
        Assert.False(Judge(10_000m).Declined);
        Assert.Null(Judge(10_000m).DeclineCode);
    }

    [Fact]
    public void TheCapOnOnePayment_IsExact()
    {
        Assert.False(Judge(25_000m).Declined);
        Assert.Equal(DeclineCodes.AmountAboveLimit, Judge(25_000.01m).DeclineCode);
    }

    [Fact]
    public void AVerifiedMerchant_HasHigherCaps_ThanAnyoneElse()
    {
        Assert.False(Judge(100_000m, tier: MerchantTier.Verified).Declined);
        Assert.Equal(DeclineCodes.AmountAboveLimit, Judge(100_000.01m, tier: MerchantTier.Verified).DeclineCode);
        Assert.Equal(DeclineCodes.AmountAboveLimit, Judge(100_000m, tier: MerchantTier.Standard).DeclineCode); // the same payment for anyone else
        Assert.False(Judge(25_000m, tier: MerchantTier.Verified, volume: 975_000m).Declined);                  // a verified merchant's day is ten times longer
        Assert.Equal(DeclineCodes.MerchantDailyLimit, Judge(25_000m, tier: MerchantTier.Verified, volume: 975_000.01m).DeclineCode);
    }

    [Fact]
    public void TheDailyLimit_CountsWhatTheMerchantHasAlready_PlusThisPayment_Exactly()
    {
        Assert.False(Judge(25_000m, volume: 75_000m).Declined);   // 100,000 exactly
        Assert.Equal(DeclineCodes.MerchantDailyLimit, Judge(25_000m, volume: 75_000.01m).DeclineCode);
        Assert.Equal(DeclineCodes.MerchantDailyLimit, Judge(1m, volume: 100_000m).DeclineCode);
    }

    [Fact]
    public void TheLimitsOnTries_AreExact()
    {
        Assert.False(Judge(10_000m, instrumentTries: 4).Declined);
        Assert.Equal(DeclineCodes.InstrumentVelocityLimit, Judge(10_000m, instrumentTries: 5).DeclineCode);
        Assert.False(Judge(10_000m, merchantTries: 59).Declined);
        Assert.Equal(DeclineCodes.MerchantVelocityLimit, Judge(10_000m, merchantTries: 60).DeclineCode);
    }

    [Fact]
    public void APaymentInAnotherCurrency_IsDeclined_UnlessTheSettingsAllowIt()
    {
        Assert.Equal(DeclineCodes.CurrencyNotAccepted, Judge(100m, currency: "USD").DeclineCode);

        var both = new RiskOptions { AllowedCurrencies = "INR, USD" }.ToPolicy();
        var facts = new RiskFacts(MerchantTier.Standard, new Money(100m, Fixtures.Usd), PaymentMethod.Upi, null, 0, 0, 0m);
        Assert.False(PaymentRiskRules.Evaluate(both, facts).Declined);
    }

    [Theory]
    [InlineData(PaymentMethod.Card, "IN", null)]
    [InlineData(PaymentMethod.Card, "GB", DeclineCodes.CardCountryNotAccepted)]
    [InlineData(PaymentMethod.Card, "US", DeclineCodes.CardCountryNotAccepted)]
    [InlineData(PaymentMethod.Card, null, DeclineCodes.CardCountryNotAccepted)]      // not known: the rule fails closed
    [InlineData(PaymentMethod.Upi, null, null)]                                        // UPI is domestic: not checked
    public void OnlyCardsIssuedInTheAllowedCountries_AreTaken(PaymentMethod method, string? country, string? declined)
    {
        Assert.Equal(declined, Judge(10_000m, method: method, country: country).DeclineCode);
    }

    [Fact]
    public void TheCountriesCardsAreTakenFrom_AreASetting()
    {
        var withBritain = new RiskOptions { AllowedCardIssuerCountries = "IN, GB" }.ToPolicy();

        Assert.False(Judge(10_000m, country: "GB", policy: withBritain).Declined);
        Assert.False(Judge(10_000m, country: "IN", policy: withBritain).Declined);
        Assert.Equal(DeclineCodes.CardCountryNotAccepted, Judge(10_000m, country: "US", policy: withBritain).DeclineCode);
        Assert.Equal(DeclineCodes.CardCountryNotAccepted, Judge(10_000m, country: "gb", policy: withBritain).DeclineCode);   // codes are matched exactly
        Assert.Equal(["GB", "IN"], withBritain.AllowedCardIssuerCountries.Order());
    }

    [Fact]
    public void TheRulesRunInOrder_SoAPersonSeesTheFirstOneThatFailed()
    {
        Assert.Equal(DeclineCodes.CurrencyNotAccepted, Judge(1_000_000m, volume: 1_000_000m, instrumentTries: 99, merchantTries: 999, currency: "USD", country: "GB").DeclineCode);
        Assert.Equal(DeclineCodes.CardCountryNotAccepted, Judge(1_000_000m, volume: 1_000_000m, instrumentTries: 99, merchantTries: 999, country: "GB").DeclineCode);
        Assert.Equal(DeclineCodes.AmountAboveLimit, Judge(1_000_000m, volume: 1_000_000m, instrumentTries: 99, merchantTries: 999).DeclineCode);
        Assert.Equal(DeclineCodes.MerchantDailyLimit, Judge(10_000m, volume: 1_000_000m, instrumentTries: 99, merchantTries: 999).DeclineCode);
        Assert.Equal(DeclineCodes.InstrumentVelocityLimit, Judge(10_000m, instrumentTries: 99, merchantTries: 999).DeclineCode);
        Assert.Equal(DeclineCodes.MerchantVelocityLimit, Judge(10_000m, merchantTries: 999).DeclineCode);
    }

    [Theory]
    [InlineData(MerchantTier.Standard, 19_999.99, 0, new string[0])]
    [InlineData(MerchantTier.Standard, 20_000, 0, new[] { RiskHoldReasons.LargePayment })]                 // from the hold amount exactly
    [InlineData(MerchantTier.Verified, 74_999.99, 0, new string[0])]                                    // a verified merchant's is higher
    [InlineData(MerchantTier.Verified, 75_000, 0, new[] { RiskHoldReasons.LargePayment })]
    [InlineData(MerchantTier.Standard, 10_000, 1, new string[0])]
    [InlineData(MerchantTier.Standard, 10_000, 2, new[] { RiskHoldReasons.AfterDeclines })]               // from two declines exactly
    [InlineData(MerchantTier.Standard, 25_000, 4, new[] { RiskHoldReasons.LargePayment, RiskHoldReasons.AfterDeclines })]
    public void APaymentTaken_IsHeldWhenLarge_OrAfterDeclines(MerchantTier tier, double amount, int declines, string[] reasons)
    {
        var held = PaymentRiskRules.HoldReasons(Policy, new TakenPaymentFacts(tier, new Money((decimal)amount, Fixtures.Inr), declines));

        Assert.Equal(reasons, held);
        Assert.All(held, reason => Assert.True(RiskHoldReasons.IsRiskReason(reason)));
    }

    [Fact]
    public void ARiskReason_IsToldApartFromAScreeningOne()
    {
        Assert.True(RiskHoldReasons.IsRiskReason("RISK_LARGE_PAYMENT"));
        Assert.False(RiskHoldReasons.IsRiskReason("WALLET_HIGH_RISK"));
        Assert.False(RiskHoldReasons.IsRiskReason("risk_large_payment"));
        Assert.False(RiskHoldReasons.IsRiskReason(null!));
    }

    [Fact]
    public void TheShippedDefaults_AreConservative_AndNobodyIsVerified()
    {
        var policy = new RiskOptions().ToPolicy();

        Assert.Equal(["INR"], policy.AllowedCurrencies.Order());
        Assert.Equal(["IN"], policy.AllowedCardIssuerCountries.Order());
        Assert.Equal((25_000m, 100_000m, 100_000m, 1_000_000m), (policy.MaxPayment, policy.VerifiedMaxPayment, policy.MerchantDailyLimit, policy.VerifiedMerchantDailyLimit));
        Assert.Equal((5, TimeSpan.FromHours(1), 60, TimeSpan.FromMinutes(10)), (policy.MaxTriesPerInstrument, policy.InstrumentWindow, policy.MaxTriesPerMerchant, policy.MerchantWindow));
        Assert.Equal((20_000m, 75_000m, 2), (policy.HoldFrom, policy.VerifiedHoldFrom, policy.HoldAfterDeclines));
        Assert.Equal(MerchantTier.Standard, new RiskOptions().TierOf("acme"));
        Assert.True(new RiskOptionsValidator().Validate(null, new RiskOptions()).Succeeded);
    }

    [Fact]
    public void TheListsInTheSettings_AreReadWithSpacesAndGaps()
    {
        var options = new RiskOptions { AllowedCurrencies = " INR ,USD,, ", VerifiedMerchants = "acme , globex,," };

        Assert.Equal(["INR", "USD"], options.ToPolicy().AllowedCurrencies.Order());
        Assert.Equal((MerchantTier.Verified, MerchantTier.Verified), (options.TierOf("acme"), options.TierOf("globex")));
        Assert.Equal(MerchantTier.Standard, options.TierOf("Globex")); // merchant IDs are matched exactly
        Assert.Equal(MerchantTier.Standard, options.TierOf("glob"));
        Assert.Equal(MerchantTier.Standard, options.TierOf(string.Empty));
    }

    [Theory]
    [InlineData("AllowedCurrencies", "")]
    [InlineData("AllowedCurrencies", "inr")]
    [InlineData("AllowedCurrencies", "INRR")]
    [InlineData("AllowedCurrencies", "INR,IN")]
    [InlineData("AllowedCardIssuerCountries", "")]
    [InlineData("AllowedCardIssuerCountries", "in")]
    [InlineData("AllowedCardIssuerCountries", "IND")]
    [InlineData("AllowedCardIssuerCountries", "IN,G1")]
    [InlineData("MaxPaymentAmount", "0")]
    [InlineData("MaxPaymentAmount", "-1")]
    [InlineData("MaxPaymentAmount", "1000000001")]
    [InlineData("VerifiedMaxPaymentAmount", "24999")]       // lower than the cap for everyone else
    [InlineData("VerifiedMerchantDailyLimit", "99999")]     // lower than the limit for everyone else
    [InlineData("MerchantDailyLimit", "24999")]             // lower than one payment may be
    [InlineData("MaxTriesPerInstrument", "0")]
    [InlineData("MaxTriesPerInstrument", "10001")]
    [InlineData("MaxTriesPerMerchant", "0")]
    [InlineData("MaxTriesPerMerchant", "100001")]
    [InlineData("InstrumentWindowMinutes", "0")]
    [InlineData("InstrumentWindowMinutes", "1441")]
    [InlineData("MerchantWindowMinutes", "0")]
    [InlineData("MerchantWindowMinutes", "1441")]
    [InlineData("HoldPaymentsFromAmount", "0")]
    [InlineData("HoldPaymentsFromAmount", "25000.01")]       // above the cap: nothing could ever be held for its size
    [InlineData("VerifiedHoldPaymentsFromAmount", "19999")]  // lower than everyone else's
    [InlineData("VerifiedHoldPaymentsFromAmount", "100000.01")]
    [InlineData("HoldAfterDeclines", "0")]
    [InlineData("HoldAfterDeclines", "101")]
    public void ASettingThatMakesTheRulesMeaninglessOrImpossible_IsRefused_AndNamed(string setting, string value)
    {
        var options = With(setting, value);

        var result = new RiskOptionsValidator().Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("Risk ", string.Join(' ', result.Failures!), StringComparison.Ordinal);
    }

    [Fact]
    public void AVerifiedMerchantsDay_CannotBeShorterThanEveryoneElses_EvenIfItStillFitsOnePayment()
    {
        // The verified cap equals the ordinary one, and the verified day (90,000) still holds a payment, but is shorter than the ordinary day (100,000).
        var options = new RiskOptions { VerifiedMaxPaymentAmount = 25_000m, VerifiedMerchantDailyLimit = 90_000m };

        var result = new RiskOptionsValidator().Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("verified merchant must be at least", string.Join(' ', result.Failures!), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AllowedCurrencies", "INR,USD")]
    [InlineData("AllowedCardIssuerCountries", "IN, GB ,,US")]
    [InlineData("MaxPaymentAmount", "100000")]
    [InlineData("MaxPaymentAmount", "1000000000")]
    [InlineData("MerchantDailyLimit", "25000")]             // exactly one payment
    [InlineData("MaxTriesPerInstrument", "1")]
    [InlineData("MaxTriesPerInstrument", "10000")]
    [InlineData("MaxTriesPerMerchant", "100000")]
    [InlineData("InstrumentWindowMinutes", "1")]
    [InlineData("MerchantWindowMinutes", "1440")]
    [InlineData("HoldPaymentsFromAmount", "25000")]          // only the largest payments
    [InlineData("HoldPaymentsFromAmount", "0.01")]           // every payment
    [InlineData("VerifiedHoldPaymentsFromAmount", "20000")]
    [InlineData("VerifiedHoldPaymentsFromAmount", "100000")]
    [InlineData("HoldAfterDeclines", "1")]
    [InlineData("HoldAfterDeclines", "100")]
    public void ASettingAtTheEdgeOfItsRange_IsAccepted(string setting, string value)
    {
        var options = With(setting, value);
        if (setting == "MaxPaymentAmount")
        {
            options.VerifiedMaxPaymentAmount = Math.Max(options.VerifiedMaxPaymentAmount, options.MaxPaymentAmount);
            options.MerchantDailyLimit = Math.Max(options.MerchantDailyLimit, options.MaxPaymentAmount);
            options.VerifiedMerchantDailyLimit = Math.Max(options.VerifiedMerchantDailyLimit, options.MaxPaymentAmount);
        }

        Assert.True(new RiskOptionsValidator().Validate(null, options).Succeeded);
    }

    private static RiskDecision Judge(
        decimal amount,
        MerchantTier tier = MerchantTier.Standard,
        int instrumentTries = 0,
        int merchantTries = 0,
        decimal volume = 0m,
        string currency = "INR",
        PaymentMethod method = PaymentMethod.Card,
        string? country = "IN",
        RiskPolicy? policy = null) =>
        PaymentRiskRules.Evaluate(
            policy ?? Policy,
            new RiskFacts(tier, new Money(amount, Fixtures.Catalog.Get(AssetId.Fiat(currency))), method, country, instrumentTries, merchantTries, volume));

    private static RiskOptions With(string setting, string value)
    {
        var options = new RiskOptions();
        switch (setting)
        {
            case "AllowedCurrencies": options.AllowedCurrencies = value; break;
            case "AllowedCardIssuerCountries": options.AllowedCardIssuerCountries = value; break;
            case "MaxPaymentAmount": options.MaxPaymentAmount = Number(value); break;
            case "VerifiedMaxPaymentAmount": options.VerifiedMaxPaymentAmount = Number(value); break;
            case "MerchantDailyLimit": options.MerchantDailyLimit = Number(value); break;
            case "VerifiedMerchantDailyLimit": options.VerifiedMerchantDailyLimit = Number(value); break;
            case "MaxTriesPerInstrument": options.MaxTriesPerInstrument = (int)Number(value); break;
            case "MaxTriesPerMerchant": options.MaxTriesPerMerchant = (int)Number(value); break;
            case "InstrumentWindowMinutes": options.InstrumentWindowMinutes = (int)Number(value); break;
            case "MerchantWindowMinutes": options.MerchantWindowMinutes = (int)Number(value); break;
            case "HoldPaymentsFromAmount": options.HoldPaymentsFromAmount = Number(value); break;
            case "VerifiedHoldPaymentsFromAmount": options.VerifiedHoldPaymentsFromAmount = Number(value); break;
            case "HoldAfterDeclines": options.HoldAfterDeclines = (int)Number(value); break;
            default: throw new ArgumentOutOfRangeException(nameof(setting), setting, "Not a risk setting.");
        }

        return options;
    }

    private static decimal Number(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);
}
