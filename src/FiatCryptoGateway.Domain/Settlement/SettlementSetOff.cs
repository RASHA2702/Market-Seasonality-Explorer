using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Domain.Settlement;

/// <summary>
/// What a merchant owed the gateway that was taken out of one of its settlements (M4, fourth part): the merchant's debt in the
/// currency the customer paid (<see cref="Repaid"/>), the crypto kept back from the settlement to pay it (<see cref="Taken"/>), and
/// the rate that turned one into the other, the payment's own market rate (crypto per unit of the currency paid, before the
/// gateway's spread). Decided once, when the merchant falls due to be paid and before anything is sent, and never changed: a
/// decision that takes nothing (both amounts zero) is kept too, so a send repeated after a failure always sends the same amount.
/// </summary>
public sealed record SettlementSetOff(Money Repaid, Money Taken, decimal Rate, DateTimeOffset DecidedAt)
{
    /// <summary>Whether anything was taken: a decision that takes nothing changes neither the settlement nor the books.</summary>
    public bool TakesAnything => Taken.IsPositive;

    /// <summary>
    /// How much of a settlement goes to what the merchant owes. <paramref name="owed"/> is what the merchant owes in the currency
    /// the customer paid, as the books say; <paramref name="settlement"/> is what the merchant would be sent; <paramref name="rate"/>
    /// is the payment's market rate. Takes nothing when nothing is owed, or too little to come to one unit of the crypto.
    /// <para>
    /// The merchant is never charged more than it owes, and never more than the settlement: when the settlement covers the debt,
    /// the crypto taken is the debt at the rate rounded down and the whole debt is repaid; when it does not, the whole settlement is
    /// taken and the debt it repays is the settlement at the rate rounded up (never more than was owed). Either way the gateway
    /// carries the rounding, at most one unit of the crypto or of the currency.
    /// </para>
    /// </summary>
    public static SettlementSetOff Calculate(Money owed, Money settlement, decimal rate, DateTimeOffset decidedAt)
    {
        ArgumentNullException.ThrowIfNull(owed);
        ArgumentNullException.ThrowIfNull(settlement);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);
        var nothing = new SettlementSetOff(Money.Zero(owed.Asset), Money.Zero(settlement.Asset), rate, decidedAt);
        if (!owed.IsPositive || !settlement.IsPositive)
        {
            return nothing;
        }

        var wholeDebt = Money.RoundDown(owed.Amount * rate, settlement.Asset);
        if (!wholeDebt.IsPositive)
        {
            return nothing;
        }

        if (wholeDebt.Amount <= settlement.Amount)
        {
            return new SettlementSetOff(owed, wholeDebt, rate, decidedAt);
        }

        var repaid = Money.RoundUp(settlement.Amount / rate, owed.Asset);
        return new SettlementSetOff(repaid.Amount < owed.Amount ? repaid : owed, settlement, rate, decidedAt);
    }
}
