using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// What is left in a wallet, on its way back to the cards it came from. <c>Total</c> leaves the wallet. What no card can take <c>Stays</c> in it;
/// that is said with the offer only.
/// <para>
/// <c>Status</c> is <c>Offered</c> while they have agreed to nothing, which they can do until <c>HeldUntil</c>; <c>Returning</c> once the money has
/// left the wallet and as long as one of the cards does not have it yet; and <c>Returned</c> when all of them do.
/// </para>
/// </summary>
public sealed record WalletSendBackResponse(
    Guid OfferId,
    string Status,
    AmountResponse Total,
    AmountResponse? Stays,
    DateTimeOffset HeldUntil,
    IReadOnlyList<WalletSendBackPartResponse> Parts)
{
    public static WalletSendBackResponse From(SendBackOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return new WalletSendBackResponse(
            offer.OfferId,
            offer.Status.ToString(),
            AmountResponse.From(offer.Total),
            offer.Stays is { } stays ? AmountResponse.From(stays) : null,
            offer.Parts[0].HeldUntil,
            [.. offer.Parts.Select(WalletSendBackPartResponse.From)]);
    }
}

/// <summary>
/// What goes back for one payment by card, the last payment first: <c>Amount</c> leaves the wallet, and the card gets <c>Returned</c> for it at
/// <c>Rate</c>, which is what one unit of the card's currency costs here. A card that paid several times gets its money back in as many parts.
/// </summary>
public sealed record WalletSendBackPartResponse(string Card, AmountResponse Amount, string Rate, AmountResponse Returned, string Status)
{
    internal static WalletSendBackPartResponse From(SendBack part) =>
        new(
            part.Card.Label,
            AmountResponse.From(part.Cost.Amount),
            WalletTopUpResponse.RateOf(part.Cost.Rate),
            AmountResponse.From(part.Cost.Returned),
            part.Status.ToString());
}
