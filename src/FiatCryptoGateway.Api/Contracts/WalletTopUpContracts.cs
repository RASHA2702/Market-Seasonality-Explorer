using System.Globalization;
using System.Text.Json.Serialization;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>How much somebody wants in their wallet, and the currency of the card that pays for it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletTopUpRequest(decimal? Amount, string? Currency);

/// <summary>The card that pays. Whoever sends it agrees to what they were shown. It is asked about once, and only its last four digits are kept.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletCardRequest(string? Number, int? ExpiryMonth, int? ExpiryYear, string? SecurityCode)
{
    /// <summary>Hides the card, so that not even a log line written by mistake can show it.</summary>
    public override string ToString() => $"{nameof(WalletCardRequest)} (details hidden)";
}

/// <summary>The code that somebody's bank sent them.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletCardCodeRequest(string? Code);

/// <summary>
/// What somebody has to know before they say how much they want to add. <c>MostNow</c> is what still fits: into the wallet, and into this month.
/// The fee comes on top of what is added, and the tax on top of the fee. <c>Test</c> is there in the sandbox only.
/// </summary>
public sealed record WalletTopUpTermsResponse(
    IReadOnlyList<string> Currencies,
    AmountResponse LeastAtOnce,
    AmountResponse MostNow,
    AmountResponse MostInAMonth,
    AmountResponse AddedThisMonth,
    string FeePercent,
    string TaxPercent,
    WalletTestCardsResponse? Test)
{
    public static WalletTopUpTermsResponse From(TopUpRules rules, bool sandbox)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new WalletTopUpTermsResponse(
            [.. rules.CardCurrencies.Select(currency => currency.Id.Code)],
            AmountResponse.From(rules.LeastAtOnce),
            AmountResponse.From(rules.MostNow),
            AmountResponse.From(rules.MostInAMonth),
            AmountResponse.From(rules.AddedThisMonth),
            PricingResponse.Percent(rules.FeeBasisPoints),
            PricingResponse.Percent(rules.TaxBasisPoints),
            sandbox ? WalletTestCardsResponse.All : null);
    }
}

/// <summary>The only cards the sandbox takes, with any expiry date in the future and any security code, and the code its banks send.</summary>
public sealed record WalletTestCardsResponse(IReadOnlyList<WalletTestCardResponse> Cards, string BankCode)
{
    internal static WalletTestCardsResponse All { get; } = new(
        [.. SandboxTestInstruments.WalletCards.Select(card => new WalletTestCardResponse(card.Number, card.Meaning))], SandboxTestInstruments.Otp);
}

/// <summary>A card that is not real, and what happens with it.</summary>
public sealed record WalletTestCardResponse(string Number, string Meaning);

/// <summary>
/// Money that somebody adds with a card, and how far it has got. <c>Amount</c> goes into the wallet; the card pays <c>Charged</c> for it, which is
/// <c>Total</c> (the amount, our fee and the tax on that) at <c>Rate</c>: what one unit of the card's currency is worth here.
/// <para>
/// <c>Status</c> is <c>Offered</c> while they have agreed to nothing, which they can do until <c>HeldUntil</c>; <c>AwaitingCode</c> when their bank
/// wants a code; <c>UnderWay</c> while the bank is asked or the money moves; <c>Added</c>; <c>NotTaken</c> when it ended and the card paid nothing;
/// and <c>Returning</c>, then <c>Returned</c>, when the card had paid but the money could not go into the wallet any more. <c>Reason</c> says why
/// for the last three.
/// </para>
/// </summary>
public sealed record WalletTopUpResponse(
    Guid TopUpId,
    string Status,
    AmountResponse Amount,
    AmountResponse Fee,
    AmountResponse Tax,
    AmountResponse Total,
    string Rate,
    AmountResponse Charged,
    DateTimeOffset HeldUntil,
    WalletTopUpCardResponse? Card,
    ErrorDetail? Reason)
{
    public static WalletTopUpResponse From(TopUp topUp)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        var cost = topUp.Cost;
        return new WalletTopUpResponse(
            topUp.TopUpId,
            StatusOf(topUp.Status),
            AmountResponse.From(cost.Amount),
            AmountResponse.From(cost.Fee),
            AmountResponse.From(cost.Tax),
            AmountResponse.From(cost.Total),
            RateOf(cost.Rate),
            AmountResponse.From(cost.Charged),
            topUp.HeldUntil,
            topUp.Card is { } card ? new WalletTopUpCardResponse(card.Instrument.Label, card.AnswerBy, card.TriesLeft) : null,
            topUp.Reason is { } reason ? new ErrorDetail(reason, WalletCardMessages.For(topUp.Status, reason)) : null);
    }

    /// <summary>A rate as people are shown it, always with the same number of decimals.</summary>
    internal static string RateOf(decimal rate) => rate.ToString($"F{TopUpCost.RateDecimals}", CultureInfo.InvariantCulture);

    /// <summary>Whether the bank is being asked, has agreed, or has paid is all the same to a person who waits.</summary>
    private static string StatusOf(TopUpStatus status) =>
        status is TopUpStatus.Started or TopUpStatus.Approved or TopUpStatus.Taken ? "UnderWay" : status.ToString();
}

/// <summary>
/// The card that pays, by its brand and its last four digits. When its bank wants a code, that can be typed until <c>AnswerBy</c> and as often as
/// <c>TriesLeft</c> says, which is null when the bank wanted none.
/// </summary>
public sealed record WalletTopUpCardResponse(string Label, DateTimeOffset AnswerBy, int? TriesLeft);
