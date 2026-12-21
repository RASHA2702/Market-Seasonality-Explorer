using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Domain.Payments;

/// <summary>
/// The limits the payment risk rules apply, all taken from settings (<c>Gateway:Risk</c>). The figures start conservative
/// and are placeholders for the lawyer and the accountant to replace; none is a statement of what the law requires. A
/// merchant in <see cref="VerifiedMerchants"/> has passed full business verification (KYB) and gets the higher limits;
/// nobody is verified unless the settings say so.
/// </summary>
/// <param name="AllowedCurrencies">The currencies a payment may be in, as ISO 4217 codes.</param>
/// <param name="AllowedCardIssuerCountries">The countries a card may have been issued in, as ISO 3166 two-letter codes.</param>
/// <param name="MaxPayment">The most one payment may be, in the payment's own currency.</param>
/// <param name="VerifiedMaxPayment">The same, for a verified merchant.</param>
/// <param name="MerchantDailyLimit">The most a merchant may have taken or have in progress over a rolling 24 hours, with the new payment.</param>
/// <param name="VerifiedMerchantDailyLimit">The same, for a verified merchant.</param>
/// <param name="MaxTriesPerInstrument">The most tries one card or UPI address gets, across every merchant, in <paramref name="InstrumentWindow"/>.</param>
/// <param name="InstrumentWindow">How far back a card's or address's tries are counted.</param>
/// <param name="MaxTriesPerMerchant">The most tries all customers of one merchant get in <paramref name="MerchantWindow"/>.</param>
/// <param name="MerchantWindow">How far back a merchant's tries are counted.</param>
/// <param name="VerifiedMerchants">The merchants that have passed full business verification.</param>
/// <param name="HoldFrom">A payment taken of at least this much waits for a reviewer before the merchant is settled.</param>
/// <param name="VerifiedHoldFrom">The same, for a verified merchant.</param>
/// <param name="HoldAfterDeclines">A payment taken with a card or UPI address declined at least this often in the instrument window just before it waits for a reviewer.</param>
public sealed record RiskPolicy(
    IReadOnlySet<string> AllowedCurrencies,
    IReadOnlySet<string> AllowedCardIssuerCountries,
    decimal MaxPayment,
    decimal VerifiedMaxPayment,
    decimal MerchantDailyLimit,
    decimal VerifiedMerchantDailyLimit,
    int MaxTriesPerInstrument,
    TimeSpan InstrumentWindow,
    int MaxTriesPerMerchant,
    TimeSpan MerchantWindow,
    IReadOnlySet<string> VerifiedMerchants,
    decimal HoldFrom,
    decimal VerifiedHoldFrom,
    int HoldAfterDeclines)
{
    public bool IsVerified(string clientId) => VerifiedMerchants.Contains(clientId);
}

/// <summary>What the processor measured about one payment that is about to be tried.</summary>
/// <param name="ClientId">The merchant the order belongs to.</param>
/// <param name="Amount">What the customer is about to pay.</param>
/// <param name="Method">How: by card, UPI or netbanking.</param>
/// <param name="CardIssuerCountry">For a card, the country of the bank that issued it, if the card network said.</param>
/// <param name="InstrumentTries">Earlier tries with this card or UPI address in the instrument window, however they ended; none for a method with no instrument of the customer's own (netbanking).</param>
/// <param name="MerchantTries">Earlier tries by any customer of this merchant in the merchant window.</param>
/// <param name="MerchantVolume">What the merchant has taken, or has in progress, in the last 24 hours, in the payment's currency.</param>
public sealed record RiskFacts(
    string ClientId, Money Amount, PaymentMethod Method, string? CardIssuerCountry, int InstrumentTries, int MerchantTries, decimal MerchantVolume);

/// <summary>
/// What is known about a payment that was taken: the merchant, the amount, and how often the card or UPI address it was paid with
/// had been declined in the instrument window just before it (a customer declining their own UPI request does not count).
/// </summary>
public sealed record TakenPaymentFacts(string ClientId, Money Amount, int DeclinesJustBefore);

/// <summary>
/// Why a payment that was taken waits for a reviewer before the merchant is settled. Each begins with <c>RISK_</c>, so a hold made
/// only by these rules can be told from one the compliance screening made.
/// </summary>
public static class RiskHoldReasons
{
    /// <summary>The payment is at least the amount from which payments are held.</summary>
    public const string LargePayment = "RISK_LARGE_PAYMENT";

    /// <summary>The card or UPI address it was paid with had been declined several times just before: perhaps guessed until it worked.</summary>
    public const string AfterDeclines = "RISK_AFTER_DECLINES";

    public static bool IsRiskReason(string reason) => reason is not null && reason.StartsWith("RISK_", StringComparison.Ordinal);
}

/// <summary>What the risk rules decided: let the payment go on, or decline it for the reason in <see cref="DeclineCode"/>.</summary>
public sealed record RiskDecision(string? DeclineCode)
{
    public static RiskDecision Allow { get; } = new((string?)null);

    public bool Declined => DeclineCode is not null;
}

/// <summary>
/// The rules that judge a payment before the payment network is asked, so a refusal always means nothing was charged.
/// The first rule that fails declines the payment, in this order: the currency, the country that issued the card, the cap on
/// one payment, the merchant's rolling day, how often this card or address has been tried, and how busy the merchant is. Each
/// has its own decline code, so a person can see which rule it was. A card whose issuing country is not known is declined:
/// the rule fails closed.
/// </summary>
public static class PaymentRiskRules
{
    public static RiskDecision Evaluate(RiskPolicy policy, RiskFacts facts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);

        var verified = policy.IsVerified(facts.ClientId);

        if (!policy.AllowedCurrencies.Contains(facts.Amount.Asset.Id.Code))
        {
            return Decline(DeclineCodes.CurrencyNotAccepted);
        }

        if (facts.Method == PaymentMethod.Card && (facts.CardIssuerCountry is not { } country || !policy.AllowedCardIssuerCountries.Contains(country)))
        {
            return Decline(DeclineCodes.CardCountryNotAccepted);
        }

        if (facts.Amount.Amount > (verified ? policy.VerifiedMaxPayment : policy.MaxPayment))
        {
            return Decline(DeclineCodes.AmountAboveLimit);
        }

        if (facts.MerchantVolume + facts.Amount.Amount > (verified ? policy.VerifiedMerchantDailyLimit : policy.MerchantDailyLimit))
        {
            return Decline(DeclineCodes.MerchantDailyLimit);
        }

        if (facts.InstrumentTries >= policy.MaxTriesPerInstrument)
        {
            return Decline(DeclineCodes.InstrumentVelocityLimit);
        }

        if (facts.MerchantTries >= policy.MaxTriesPerMerchant)
        {
            return Decline(DeclineCodes.MerchantVelocityLimit);
        }

        return RiskDecision.Allow;
    }

    /// <summary>
    /// Why a payment that went through should wait for a reviewer before the merchant is settled: it is large (at least the hold
    /// amount, higher for a verified merchant), or its card or UPI address was declined several times just before it. Empty when
    /// nothing looks risky. Unlike a decline, the money has been taken; a person decides whether it goes on to the merchant.
    /// </summary>
    public static IReadOnlyList<string> HoldReasons(RiskPolicy policy, TakenPaymentFacts facts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);

        var reasons = new List<string>();
        if (facts.Amount.Amount >= (policy.IsVerified(facts.ClientId) ? policy.VerifiedHoldFrom : policy.HoldFrom))
        {
            reasons.Add(RiskHoldReasons.LargePayment);
        }

        if (facts.DeclinesJustBefore >= policy.HoldAfterDeclines)
        {
            reasons.Add(RiskHoldReasons.AfterDeclines);
        }

        return reasons.AsReadOnly();
    }

    private static RiskDecision Decline(string code) => new(code);
}
