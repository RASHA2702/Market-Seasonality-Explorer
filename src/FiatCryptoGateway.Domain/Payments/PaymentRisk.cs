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
    IReadOnlySet<string> VerifiedMerchants)
{
    public bool IsVerified(string clientId) => VerifiedMerchants.Contains(clientId);
}

/// <summary>What the processor measured about one payment that is about to be tried.</summary>
/// <param name="ClientId">The merchant the order belongs to.</param>
/// <param name="Amount">What the customer is about to pay.</param>
/// <param name="Method">How: by card or UPI.</param>
/// <param name="CardIssuerCountry">For a card, the country of the bank that issued it, if the card network said.</param>
/// <param name="InstrumentTries">Earlier tries with this card or UPI address in the instrument window, however they ended.</param>
/// <param name="MerchantTries">Earlier tries by any customer of this merchant in the merchant window.</param>
/// <param name="MerchantVolume">What the merchant has taken, or has in progress, in the last 24 hours, in the payment's currency.</param>
public sealed record RiskFacts(
    string ClientId, Money Amount, PaymentMethod Method, string? CardIssuerCountry, int InstrumentTries, int MerchantTries, decimal MerchantVolume);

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

    private static RiskDecision Decline(string code) => new(code);
}
