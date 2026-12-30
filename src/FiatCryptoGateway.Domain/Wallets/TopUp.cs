using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>What people pay for adding money with a card. Settings say it.</summary>
/// <param name="FeeBasisPoints">Our fee, as a part of what goes into the wallet: 200 is 2%.</param>
/// <param name="TaxBasisPoints">The GST on that fee.</param>
/// <param name="ExchangeMarginBasisPoints">How much less than the market rate they get for the money on their card.</param>
/// <param name="MaximumPriceAge">How old a market rate may be.</param>
public sealed record TopUpTerms(int FeeBasisPoints, int TaxBasisPoints, int ExchangeMarginBasisPoints, TimeSpan MaximumPriceAge);

/// <summary>
/// What it costs to put an amount into a wallet with a card in another currency. The fee and the tax on it are in the wallet's currency and come
/// on top, so exactly what was asked for goes into the wallet. The card pays all three together at one rate, rounded up once.
/// </summary>
/// <param name="Amount">What goes into the wallet.</param>
/// <param name="Fee">Our fee for it.</param>
/// <param name="Tax">The GST on the fee.</param>
/// <param name="MarketRate">What one unit of the card's currency was worth in the wallet's currency.</param>
/// <param name="Rate">What the person gets for it: the rate they are shown is the one that is used.</param>
/// <param name="Charged">What the card pays, in its own currency.</param>
public sealed record TopUpCost(Money Amount, Money Fee, Money Tax, decimal MarketRate, decimal Rate, Money Charged)
{
    /// <summary>As exact as a rate is shown.</summary>
    public const int RateDecimals = 4;

    /// <summary>Rounding a rate down costs the person at most a thousandth of what they pay, so a currency worth less than this is not taken.</summary>
    private const decimal LeastRate = 0.1m;

    private const int MarketRateDecimals = 8;
    private const decimal BasisPointsPerUnit = 10_000m;

    /// <summary>What all of it comes to in the wallet's currency.</summary>
    public Money Total => Amount.Add(Fee).Add(Tax);

    /// <summary>Works it out from the prices on the way from the card's currency to the wallet's.</summary>
    public static TopUpCost Of(Money amount, Asset cardCurrency, IReadOnlyList<PriceObservation> prices, TopUpTerms terms, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cardCurrency);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(terms);
        WalletBalance.RequirePositive(amount);
        var market = MarketRateOf(cardCurrency, amount.Asset, prices, terms.MaximumPriceAge, now);
        var rate = decimal.Round(
            market * (BasisPointsPerUnit - terms.ExchangeMarginBasisPoints) / BasisPointsPerUnit, RateDecimals, MidpointRounding.ToZero);
        if (rate < LeastRate)
        {
            throw new GatewayRuleException("PRICE_TOO_SMALL", $"One {cardCurrency.Id} is worth too little {amount.Asset.Id} to be exchanged here.");
        }

        var fee = Money.RoundUp(amount.Amount * terms.FeeBasisPoints / BasisPointsPerUnit, amount.Asset);
        var tax = Money.RoundUp(fee.Amount * terms.TaxBasisPoints / BasisPointsPerUnit, amount.Asset);
        return new TopUpCost(amount, fee, tax, market, rate, Money.RoundUp(amount.Add(fee).Add(tax).Amount / rate, cardCurrency));
    }

    /// <summary>What one unit of a card's currency is worth in the wallet's currency, by the market.</summary>
    internal static decimal MarketRateOf(
        Asset cardCurrency, Asset walletCurrency, IReadOnlyList<PriceObservation> prices, TimeSpan maximumPriceAge, DateTimeOffset now) =>
        decimal.Round(
            QuoteCalculator.ComposeRate(prices, cardCurrency.Id, walletCurrency.Id, now, maximumPriceAge), MarketRateDecimals, MidpointRounding.ToZero);
}

/// <summary>How far adding money with a card has got.</summary>
public enum TopUpStatus
{
    /// <summary>The person was shown what it costs, and has agreed to nothing yet.</summary>
    Offered,

    /// <summary>They agreed and gave a card, and the card network is being asked. It is saved first, so that a crash cannot hide it.</summary>
    Started,

    /// <summary>Their bank wants a code from them.</summary>
    AwaitingCode,

    /// <summary>The bank agreed. From here on the money is taken, however often that has to be tried.</summary>
    Approved,

    /// <summary>The money was taken from the card and is not in the wallet yet.</summary>
    Taken,

    /// <summary>The money is in the wallet.</summary>
    Added,

    /// <summary>It ended before any money was taken.</summary>
    NotTaken,

    /// <summary>The money was taken but may not go into the wallet any more, so it is on its way back to the card.</summary>
    Returning,

    /// <summary>The money is back on the card.</summary>
    Returned,
}

/// <summary>The card somebody adds money with: what is kept of it, and how far its bank has got.</summary>
/// <param name="Instrument">Its brand, its last four digits and the country it is from. Never its number.</param>
/// <param name="StartedAt">When they agreed to the cost and gave the card.</param>
/// <param name="AnswerBy">Until when the bank and the person have time. After that it ends, with nothing taken.</param>
/// <param name="RailReference">What the card network calls the payment. Null until it has answered.</param>
/// <param name="TriesLeft">How often the bank's code can still be typed. Null when the bank asked for none.</param>
/// <param name="TakenAt">When the network took the money. Null until it has.</param>
public sealed record TopUpCard(
    PaymentInstrument Instrument,
    DateTimeOffset StartedAt,
    DateTimeOffset AnswerBy,
    string? RailReference = null,
    int? TriesLeft = null,
    DateTimeOffset? TakenAt = null);

/// <summary>
/// Money that somebody adds to their wallet with a card. It begins as an offer: what it costs, held for a while. They agree by giving a card.
/// The card network says yes, says no, or has their bank ask them for a code. Only then is the money taken, and only then does it go into the
/// wallet. If it may not go in by then (they froze the wallet, say), all of it goes back to the card. A copy never changes: each step makes a
/// new one, and a store saves it only over the version it was made from.
/// </summary>
/// <param name="TopUpId">The gateway's own identifier.</param>
/// <param name="WalletId">The wallet the money goes into.</param>
/// <param name="Cost">What they were shown, which never changes.</param>
/// <param name="OfferedAt">When they were shown it.</param>
/// <param name="HeldUntil">Until when they can agree to it.</param>
/// <param name="Status">How far it has got.</param>
/// <param name="Since">Since when.</param>
/// <param name="Card">The card they gave. Null while it is an offer.</param>
/// <param name="MovementId">The movement that put the money into the wallet. Null when none has.</param>
/// <param name="Reason">Why nothing was taken, or why it went back: a code. Null otherwise.</param>
/// <param name="Version">How often it was saved. 0 for one that never was.</param>
public sealed record TopUp(
    Guid TopUpId,
    Guid WalletId,
    TopUpCost Cost,
    DateTimeOffset OfferedAt,
    DateTimeOffset HeldUntil,
    TopUpStatus Status,
    DateTimeOffset Since,
    TopUpCard? Card = null,
    Guid? MovementId = null,
    string? Reason = null,
    int Version = 0)
{
    /// <summary>Whether a card is being asked, or its money is on the way into the wallet. A wallet has one such top-up at a time.</summary>
    public bool IsUnderWay => Status is TopUpStatus.Started or TopUpStatus.AwaitingCode or TopUpStatus.Approved or TopUpStatus.Taken;

    /// <summary>Whether money is on its way: the bank has agreed, and the money is neither in the wallet nor back on the card.</summary>
    public bool IsOnItsWay => Status is TopUpStatus.Approved or TopUpStatus.Taken or TopUpStatus.Returning;

    /// <summary>Shows somebody what it costs, and holds that for a while.</summary>
    public static TopUp Offer(Guid walletId, TopUpCost cost, DateTimeOffset now, TimeSpan held) =>
        new(Guid.NewGuid(), walletId, cost, now, now + held, TopUpStatus.Offered, now);

    /// <summary>They agree, and pay with this card. The bank and they have <paramref name="time"/> to bring it to an end.</summary>
    public TopUp PayWith(PaymentInstrument card, DateTimeOffset now, TimeSpan time) =>
        now < HeldUntil ? To(TopUpStatus.Started, now) with { Card = new TopUpCard(card, now, now + time) } : throw OfferOver();

    /// <summary>An exchange rate that somebody was shown is held for a while only.</summary>
    internal static GatewayRuleException OfferOver() =>
        new("OFFER_OVER", "The exchange rate was held for a while only, and that is over. Ask for a new one.");

    /// <summary>Their bank wants a code. They can type it <paramref name="tries"/> times.</summary>
    public TopUp AskForCode(string railReference, int tries, DateTimeOffset now) =>
        To(TopUpStatus.AwaitingCode, now) with { Card = Card! with { RailReference = railReference, TriesLeft = tries } };

    /// <summary>The bank did not accept the code. After the last try it ends.</summary>
    public TopUp CodeWasWrong(DateTimeOffset now)
    {
        var tried = this with { Card = Card! with { TriesLeft = Card.TriesLeft - 1 } };
        return tried.Card.TriesLeft > 0 ? tried : tried.End(DeclineCodes.AuthenticationFailed, now);
    }

    /// <summary>The bank agreed.</summary>
    public TopUp Approve(string railReference, DateTimeOffset now) =>
        To(TopUpStatus.Approved, now) with { Card = Card! with { RailReference = railReference } };

    /// <summary>It ends before any money is taken.</summary>
    public TopUp End(string reason, DateTimeOffset now) => To(TopUpStatus.NotTaken, now) with { Reason = reason };

    /// <summary>The network took the money.</summary>
    public TopUp Take(DateTimeOffset takenAt, DateTimeOffset now) => To(TopUpStatus.Taken, now) with { Card = Card! with { TakenAt = takenAt } };

    /// <summary>The movement put the money into the wallet.</summary>
    public TopUp PutIn(Guid movementId, DateTimeOffset now) => To(TopUpStatus.Added, now) with { MovementId = movementId };

    /// <summary>The money may not go into the wallet any more, so all of it goes back to the card.</summary>
    public TopUp SendBack(string reason, DateTimeOffset now) => To(TopUpStatus.Returning, now) with { Reason = reason };

    /// <summary>The network gave the money back.</summary>
    public TopUp GiveBack(DateTimeOffset now) => To(TopUpStatus.Returned, now);

    private TopUp To(TopUpStatus next, DateTimeOffset now) =>
        (Status, next) is
            (TopUpStatus.Offered, TopUpStatus.Started) or
            (TopUpStatus.Started, TopUpStatus.AwaitingCode or TopUpStatus.Approved or TopUpStatus.NotTaken) or
            (TopUpStatus.AwaitingCode, TopUpStatus.Approved or TopUpStatus.NotTaken) or
            (TopUpStatus.Approved, TopUpStatus.Taken) or
            (TopUpStatus.Taken, TopUpStatus.Added or TopUpStatus.Returning) or
            (TopUpStatus.Returning, TopUpStatus.Returned)
            ? this with { Status = next, Since = now }
            : throw new InvalidOperationException($"Top-up {TopUpId} is {Status} and cannot become {next}.");
}
