using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>What a card paid into a wallet, as far as it can still go back to that card.</summary>
/// <param name="TopUpId">The top-up it paid for.</param>
/// <param name="Card">The card.</param>
/// <param name="RailReference">What the card network calls the payment.</param>
/// <param name="Amount">What it put into the wallet, less what has gone back out of it.</param>
/// <param name="Charged">What the card paid, less what it has got back.</param>
public sealed record CardCharge(Guid TopUpId, PaymentInstrument Card, string RailReference, Money Amount, Money Charged);

/// <summary>What one unit of a card's currency costs in the wallet's currency when money goes back.</summary>
/// <param name="Market">By the market.</param>
/// <param name="Rate">For the person: the rate they are shown is the one that is used.</param>
public sealed record SendBackRate(decimal Market, decimal Rate)
{
    private const decimal BasisPointsPerUnit = 10_000m;

    /// <summary>
    /// Works it out from the prices on the way from the card's currency to the wallet's. Whoever exchanges the money gets the same margin as
    /// when it was added, so here the card's currency costs that much more than the market says.
    /// </summary>
    public static SendBackRate Of(
        Asset cardCurrency,
        Asset walletCurrency,
        IReadOnlyList<PriceObservation> prices,
        int marginBasisPoints,
        TimeSpan maximumPriceAge,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cardCurrency);
        ArgumentNullException.ThrowIfNull(walletCurrency);
        ArgumentNullException.ThrowIfNull(prices);
        var market = TopUpCost.MarketRateOf(cardCurrency, walletCurrency, prices, maximumPriceAge, now);
        return new SendBackRate(
            market,
            decimal.Round(
                market * (BasisPointsPerUnit + marginBasisPoints) / BasisPointsPerUnit, TopUpCost.RateDecimals, MidpointRounding.ToPositiveInfinity));
    }
}

/// <summary>What leaves the wallet for one card, and what arrives there. There is no fee, and the one for adding the money is not given back.</summary>
/// <param name="Amount">What leaves the wallet.</param>
/// <param name="MarketRate">What one unit of the card's currency was worth in the wallet's currency.</param>
/// <param name="Rate">What it costs the person.</param>
/// <param name="Returned">What the card gets, in its own currency: rounded down.</param>
public sealed record SendBackCost(Money Amount, decimal MarketRate, decimal Rate, Money Returned)
{
    /// <summary>
    /// How much of what is <paramref name="left"/> goes back for this payment: all of it, as far as the payment put it there. No card gets more than
    /// it paid, and when the rate has changed that much, less leaves the wallet. Null when not even the smallest coin would arrive.
    /// </summary>
    public static SendBackCost? Of(Money left, CardCharge charge, SendBackRate rate)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(charge);
        ArgumentNullException.ThrowIfNull(rate);
        var amount = left.Subtract(charge.Amount).IsPositive ? charge.Amount : left;
        var returned = Money.RoundDown(amount.Amount / rate.Rate, charge.Charged.Asset);
        if (returned.Subtract(charge.Charged).IsPositive)
        {
            returned = charge.Charged;
            amount = Money.RoundUp(returned.Amount * rate.Rate, left.Asset);
        }

        return returned.IsPositive ? new SendBackCost(amount, rate.Market, rate.Rate, returned) : null;
    }
}

/// <summary>How far sending money back to a card has got.</summary>
public enum SendBackStatus
{
    /// <summary>The person was shown what their card gets, and has agreed to nothing yet.</summary>
    Offered,

    /// <summary>They agreed. The money has left the wallet, and is on its way to the card however often that has to be tried.</summary>
    Returning,

    /// <summary>The network gave it to the card.</summary>
    Returned,
}

/// <summary>
/// Money that was left in a wallet and goes back to a card it came from. What somebody is offered has one of these for each payment that money
/// goes back for, and they agree to all of them or to none. The money then leaves the wallet at once, and each goes to its card on its own. A
/// copy never changes: each step makes a new one, and a store saves it only over the version it was made from.
/// </summary>
/// <param name="SendBackId">The gateway's own identifier.</param>
/// <param name="OfferId">What it was offered with: the same for all that were offered together.</param>
/// <param name="WalletId">The wallet the money leaves.</param>
/// <param name="TopUpId">The top-up the card paid for.</param>
/// <param name="Card">The card.</param>
/// <param name="RailReference">What the card network calls the payment it gives money back for.</param>
/// <param name="Cost">What they were shown, which never changes.</param>
/// <param name="OfferedAt">When they were shown it.</param>
/// <param name="HeldUntil">Until when they can agree to it.</param>
/// <param name="Status">How far it has got.</param>
/// <param name="Since">Since when.</param>
/// <param name="MovementId">The movement that took the money out of the wallet. Null while it is an offer.</param>
/// <param name="Version">How often it was saved. 0 for one that never was.</param>
public sealed record SendBack(
    Guid SendBackId,
    Guid OfferId,
    Guid WalletId,
    Guid TopUpId,
    PaymentInstrument Card,
    string RailReference,
    SendBackCost Cost,
    DateTimeOffset OfferedAt,
    DateTimeOffset HeldUntil,
    SendBackStatus Status,
    DateTimeOffset Since,
    Guid? MovementId = null,
    int Version = 0)
{
    /// <summary>For how many payments money goes back at once, so that nobody waits for hundreds. What stays can go the next time.</summary>
    public const int MostAtOnce = 20;

    /// <summary>What the network is asked with. Asked again with the same, it does not give the money twice.</summary>
    public string RefundKey => $"send-back-{SendBackId:N}";

    /// <summary>
    /// Shows somebody what goes back of the money that is <paramref name="left"/>, and holds that for a while: as much as the cards can take, the
    /// one that paid last first, because networks give money back for some months only. Empty when nothing can go back.
    /// </summary>
    /// <param name="walletId">The wallet.</param>
    /// <param name="left">What is in it.</param>
    /// <param name="charges">What cards paid into it and can still get back, the latest first.</param>
    /// <param name="rates">The rate for each currency of those cards.</param>
    /// <param name="now">The time.</param>
    /// <param name="held">For how long they can agree to it.</param>
    public static IReadOnlyList<SendBack> Offer(
        Guid walletId,
        Money left,
        IReadOnlyList<CardCharge> charges,
        IReadOnlyDictionary<AssetId, SendBackRate> rates,
        DateTimeOffset now,
        TimeSpan held)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(charges);
        ArgumentNullException.ThrowIfNull(rates);
        var offerId = Guid.NewGuid();
        var parts = new List<SendBack>();
        foreach (var charge in charges)
        {
            if (parts.Count == MostAtOnce)
            {
                break;
            }

            if (SendBackCost.Of(left, charge, rates[charge.Charged.Asset.Id]) is { } cost)
            {
                left = left.Subtract(cost.Amount);
                parts.Add(new SendBack(
                    Guid.NewGuid(), offerId, walletId, charge.TopUpId, charge.Card, charge.RailReference, cost, now, now + held, SendBackStatus.Offered, now));
            }
        }

        return parts;
    }

    /// <summary>They agree, and the movement took the money out of the wallet.</summary>
    public SendBack TakeOut(Guid movementId, DateTimeOffset now) =>
        now < HeldUntil ? To(SendBackStatus.Returning, now) with { MovementId = movementId } : throw TopUp.OfferOver();

    /// <summary>The network gave the money to the card.</summary>
    public SendBack GiveBack(DateTimeOffset now) => To(SendBackStatus.Returned, now);

    private SendBack To(SendBackStatus next, DateTimeOffset now) =>
        (Status, next) is (SendBackStatus.Offered, SendBackStatus.Returning) or (SendBackStatus.Returning, SendBackStatus.Returned)
            ? this with { Status = next, Since = now }
            : throw new InvalidOperationException($"Sending back {SendBackId} is {Status} and cannot become {next}.");
}
