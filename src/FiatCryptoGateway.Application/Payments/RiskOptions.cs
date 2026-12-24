using System.Globalization;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// Settings of the payment risk rules (<c>Gateway:Risk</c>). Every threshold is a setting. The starting values are
/// conservative placeholders that the lawyer and the accountant replace; none says what the law requires. Amounts are in
/// the payment's own currency, which is rupees while <see cref="AllowedCurrencies"/> is INR.
/// </summary>
public sealed class RiskOptions
{
    public const string SectionName = "Gateway:Risk";

    /// <summary>Comma-separated ISO 4217 codes a payment may be in. A payment in another currency is declined.</summary>
    public string AllowedCurrencies { get; set; } = "INR";

    /// <summary>
    /// Comma-separated ISO 3166 two-letter codes of the countries a card may have been issued in. A card issued anywhere else,
    /// or whose issuing country is not known, is declined. India only to start: taking cards issued abroad is a cross-border
    /// question for the lawyer. UPI is domestic and is not checked.
    /// </summary>
    public string AllowedCardIssuerCountries { get; set; } = "IN";

    /// <summary>The most one payment may be. Above it, the payment is declined.</summary>
    public decimal MaxPaymentAmount { get; set; } = 25_000m;

    /// <summary>The most one payment may be for a verified merchant.</summary>
    public decimal VerifiedMaxPaymentAmount { get; set; } = 100_000m;

    /// <summary>
    /// The most a merchant may have taken, or have in progress, over a rolling 24 hours, counting the new payment.
    /// Above it, the payment is declined.
    /// </summary>
    public decimal MerchantDailyLimit { get; set; } = 100_000m;

    /// <summary>The same, for a verified merchant.</summary>
    public decimal VerifiedMerchantDailyLimit { get; set; } = 1_000_000m;

    /// <summary>The most tries one card or UPI address gets, across every merchant, in <see cref="InstrumentWindowMinutes"/>. Slows down card testing.</summary>
    public int MaxTriesPerInstrument { get; set; } = 5;

    public int InstrumentWindowMinutes { get; set; } = 60;

    /// <summary>The most tries all the customers of one merchant get in <see cref="MerchantWindowMinutes"/>. Slows down a burst.</summary>
    public int MaxTriesPerMerchant { get; set; } = 60;

    public int MerchantWindowMinutes { get; set; } = 10;

    /// <summary>
    /// Comma-separated IDs of the merchants in the gateway's settings that have passed full business verification (KYB), who get
    /// the higher limits. Nobody is verified by default.
    /// </summary>
    public string? VerifiedMerchants { get; set; }

    /// <summary>
    /// A payment of at least this much is held for a reviewer after it is taken, before the merchant is settled: below the cap on
    /// one payment, so a person looks at the largest. At most <see cref="MaxPaymentAmount"/>.
    /// </summary>
    public decimal HoldPaymentsFromAmount { get; set; } = 20_000m;

    /// <summary>The same, for a verified merchant. At least <see cref="HoldPaymentsFromAmount"/> and at most <see cref="VerifiedMaxPaymentAmount"/>.</summary>
    public decimal VerifiedHoldPaymentsFromAmount { get; set; } = 75_000m;

    /// <summary>
    /// A payment taken with a card or UPI address that was declined at least this many times in the <see cref="InstrumentWindowMinutes"/>
    /// before it is held for a reviewer: someone may have been guessing the card's details until they worked. From 1 to 100. While it is
    /// not below <see cref="MaxTriesPerInstrument"/> it never applies, as the velocity rule stops such a card first.
    /// </summary>
    public int HoldAfterDeclines { get; set; } = 2;

    public RiskPolicy ToPolicy() =>
        new(
            List(AllowedCurrencies).ToHashSet(StringComparer.Ordinal),
            List(AllowedCardIssuerCountries).ToHashSet(StringComparer.Ordinal),
            MaxPaymentAmount,
            VerifiedMaxPaymentAmount,
            MerchantDailyLimit,
            VerifiedMerchantDailyLimit,
            MaxTriesPerInstrument,
            TimeSpan.FromMinutes(InstrumentWindowMinutes),
            MaxTriesPerMerchant,
            TimeSpan.FromMinutes(MerchantWindowMinutes),
            HoldPaymentsFromAmount,
            VerifiedHoldPaymentsFromAmount,
            HoldAfterDeclines);

    /// <summary>The limits a merchant in the gateway's settings is on: the higher ones only when <see cref="VerifiedMerchants"/> names it exactly.</summary>
    public MerchantTier TierOf(string clientId) =>
        List(VerifiedMerchants).Contains(clientId, StringComparer.Ordinal) ? MerchantTier.Verified : MerchantTier.Standard;

    internal static IEnumerable<string> List(string? commaSeparated) =>
        (commaSeparated ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Refuses risk settings that would make the rules meaningless or impossible to meet, naming the setting.</summary>
public sealed class RiskOptionsValidator : IValidateOptions<RiskOptions>
{
    private const decimal LargestAmount = 1_000_000_000m;

    public ValidateOptionsResult Validate(string? name, RiskOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        var currencies = RiskOptions.List(options.AllowedCurrencies).ToList();
        if (currencies.Count == 0 || currencies.Any(code => code.Length != 3 || !code.All(char.IsAsciiLetterUpper)))
        {
            failures.Add("Risk AllowedCurrencies must be ISO 4217 codes such as INR, separated by commas.");
        }

        var countries = RiskOptions.List(options.AllowedCardIssuerCountries).ToList();
        if (countries.Count == 0 || countries.Any(code => code.Length != 2 || !code.All(char.IsAsciiLetterUpper)))
        {
            failures.Add("Risk AllowedCardIssuerCountries must be ISO 3166 two-letter codes such as IN, separated by commas.");
        }

        foreach (var (setting, amount) in new[]
        {
            (nameof(options.MaxPaymentAmount), options.MaxPaymentAmount),
            (nameof(options.VerifiedMaxPaymentAmount), options.VerifiedMaxPaymentAmount),
            (nameof(options.MerchantDailyLimit), options.MerchantDailyLimit),
            (nameof(options.VerifiedMerchantDailyLimit), options.VerifiedMerchantDailyLimit),
        })
        {
            if (amount <= 0 || amount > LargestAmount)
            {
                failures.Add($"Risk {setting} must be more than 0 and at most {LargestAmount.ToString("N0", CultureInfo.InvariantCulture)}.");
            }
        }

        if (options.VerifiedMaxPaymentAmount < options.MaxPaymentAmount || options.VerifiedMerchantDailyLimit < options.MerchantDailyLimit)
        {
            failures.Add("Risk limits for a verified merchant must be at least those for any other merchant.");
        }

        if (options.MerchantDailyLimit < options.MaxPaymentAmount || options.VerifiedMerchantDailyLimit < options.VerifiedMaxPaymentAmount)
        {
            failures.Add("Risk MerchantDailyLimit must be at least MaxPaymentAmount, or the cap on one payment could never be reached.");
        }

        if (options.MaxTriesPerInstrument is < 1 or > 10_000 || options.MaxTriesPerMerchant is < 1 or > 100_000)
        {
            failures.Add("Risk MaxTriesPerInstrument must be 1 to 10000 and MaxTriesPerMerchant 1 to 100000.");
        }

        if (options.InstrumentWindowMinutes is < 1 or > 1_440 || options.MerchantWindowMinutes is < 1 or > 1_440)
        {
            failures.Add("Risk InstrumentWindowMinutes and MerchantWindowMinutes must be 1 to 1440.");
        }

        if (options.HoldPaymentsFromAmount <= 0 || options.HoldPaymentsFromAmount > options.MaxPaymentAmount ||
            options.VerifiedHoldPaymentsFromAmount < options.HoldPaymentsFromAmount || options.VerifiedHoldPaymentsFromAmount > options.VerifiedMaxPaymentAmount)
        {
            failures.Add(
                "Risk HoldPaymentsFromAmount must be more than 0 and at most MaxPaymentAmount, and VerifiedHoldPaymentsFromAmount at least " +
                "HoldPaymentsFromAmount and at most VerifiedMaxPaymentAmount, or no payment could ever be held.");
        }

        if (options.HoldAfterDeclines is < 1 or > 100)
        {
            failures.Add("Risk HoldAfterDeclines must be 1 to 100.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
