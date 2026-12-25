using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Domain.Ledger;

/// <summary>What one line of a merchant's books means to the merchant.</summary>
public enum MerchantMovementType
{
    /// <summary>The gateway now owes the merchant this amount: a payment that has been converted for it, after the fee and the GST.</summary>
    SettlementDue,

    /// <summary>
    /// The amount owed was sent to the merchant. What the network charged to send it (<see cref="NetworkFee"/>) is kept out of what
    /// arrives, so the wallet receives this amount less that fee.
    /// </summary>
    SettlementSent,

    /// <summary>The gateway's fee for a payment.</summary>
    ServiceFee,

    /// <summary>The GST charged on that fee.</summary>
    Gst,

    /// <summary>
    /// What the network charged to send the merchant's settlement, kept out of it; for a merchant paid in rupees, the charge of the
    /// payout network. The fee kept from a customer's refund of a payment in crypto is not this: it is not the merchant's.
    /// </summary>
    NetworkFee,

    /// <summary>A refund the gateway paid the customer after the merchant had been paid: the merchant owes it.</summary>
    Refund,

    /// <summary>A disputed payment the card network took back from the gateway: the merchant owes it.</summary>
    Chargeback,

    /// <summary>A disputed payment the card network gave back because the merchant won: the merchant no longer owes it.</summary>
    ChargebackReversed,

    /// <summary>
    /// Part or all of a settlement kept back to pay what the merchant owed the gateway, in the settlement's crypto: it leaves what is
    /// waiting to settle without being sent.
    /// </summary>
    SettlementSetOff,

    /// <summary>What the merchant owed the gateway, repaid out of one of its settlements: the merchant no longer owes it.</summary>
    OwedRepaid,

    /// <summary>
    /// A line on one of the merchant's accounts that none of the others explains. It is shown, never hidden, so that the
    /// balances always add up to the books.
    /// </summary>
    Other,
}

/// <summary>
/// One line of a merchant's books: a movement on one of its accounts, and the payment it belongs to. The amount is always
/// positive; the type and the account say which way it moves.
/// </summary>
public sealed record MerchantMovement(
    Guid EntryId,
    Guid OrderId,
    string Kind,
    DateTimeOffset At,
    string Account,
    EntrySide Side,
    MerchantMovementType Type,
    Money Amount);

/// <summary>
/// What the gateway is holding for a merchant and what the merchant owes it, each as one amount for every asset that is not zero,
/// ordered by asset. What it owes is below zero when it won a dispute after the amount had been taken out of a settlement: the
/// gateway then has that much of the merchant's money, which goes towards what the merchant owes next. What is held can be below
/// zero only if the books are wrong, and is shown rather than hidden.
/// </summary>
public sealed record MerchantBalance(IReadOnlyList<Money> WaitingToSettle, IReadOnlyList<Money> OwedToGateway);

/// <summary>The movements of one type and asset in a period, added up.</summary>
public sealed record MerchantTotal(MerchantMovementType Type, Money Amount, int Count);

/// <summary>
/// A merchant's books over a period: the balances before it and after it, the totals of its movements by type and asset, and one
/// page of the movements themselves. The opening balance plus the movements always makes the closing balance.
/// </summary>
public sealed record MerchantStatement(
    DateTimeOffset From,
    DateTimeOffset To,
    MerchantBalance Opening,
    MerchantBalance Closing,
    IReadOnlyList<MerchantTotal> Totals,
    IReadOnlyList<MerchantMovement> Movements,
    int MovementCount);

/// <summary>
/// A merchant's slice of the ledger. Every journal entry belongs to a payment and every payment to a merchant, so the lines of an
/// entry that sit on the merchant's accounts are that merchant's: what the gateway owes it (payable), what it owes the gateway
/// (receivable), and the fee, the GST and the network fee it was charged. The ledger itself is not changed to know this.
/// </summary>
public static class MerchantBooks
{
    // The lines of these accounts are what a merchant sees.
    private static readonly string[] StatementAccounts =
    [
        AccountCodes.PayableToMerchants,
        AccountCodes.ReceivableFromMerchants,
        AccountCodes.ServiceFees,
        AccountCodes.GstPayable,
        AccountCodes.NetworkFeeRecovery,
    ];

    /// <summary>
    /// Every account whose lines belong to a merchant's payment: the ones a merchant sees, and the gateway's own margin on the
    /// payment (the spread and the exchange rate's gain or loss). A line on one of these that belongs to no merchant is a mistake in
    /// the books.
    /// </summary>
    public static IReadOnlyList<string> MerchantAccountCodes { get; } = [.. StatementAccounts, AccountCodes.Spread, AccountCodes.FxGainLoss];

    public static bool IsMerchantAccount(string accountCode) => MerchantAccountCodes.Contains(accountCode, StringComparer.Ordinal);

    /// <summary>
    /// The movements in a merchant's entries, in the order the entries and their lines are given. An entry that belongs to no payment
    /// belongs to no merchant and is left out.
    /// </summary>
    public static IReadOnlyList<MerchantMovement> Movements(IEnumerable<JournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var movements = new List<MerchantMovement>();
        foreach (var entry in entries)
        {
            if (entry.OrderId is not { } orderId)
            {
                continue;
            }

            foreach (var line in entry.Lines.Where(line => StatementAccounts.Contains(line.Account.Code, StringComparer.Ordinal)))
            {
                movements.Add(new MerchantMovement(
                    entry.EntryId,
                    orderId,
                    entry.Kind,
                    entry.PostedAt,
                    line.Account.Code,
                    line.Side,
                    TypeOf(line.Account.Code, line.Side, entry.Kind),
                    line.Amount));
            }
        }

        return movements;
    }

    /// <summary>What the gateway holds for the merchant and what the merchant owes, counting every movement.</summary>
    public static MerchantBalance Balance(IEnumerable<MerchantMovement> movements) => BalanceBefore(movements, DateTimeOffset.MaxValue);

    /// <summary>
    /// What the merchant owes the gateway in <paramref name="asset"/> as the entries stand: refunds the gateway paid after the merchant
    /// was paid, and card disputes the network took back, less what the merchant has won back or repaid. It is the same figure as
    /// <see cref="MerchantBalance.OwedToGateway"/>, for one asset.
    /// </summary>
    public static decimal Owed(IEnumerable<JournalEntry> entries, AssetId asset) =>
        Balance(Movements(entries)).OwedToGateway.Where(money => money.Asset.Id == asset).Sum(money => money.Amount);

    /// <summary>
    /// When the debt the merchant has now, in <paramref name="asset"/>, began: the time of the movement that took what it owes above
    /// nothing, when it has owed something ever since. Repaying part of it, or owing more on top, does not begin a new debt; owing
    /// nothing again does. Null when the merchant owes nothing in that asset. The movements are taken in the order given, which for
    /// a merchant's entries is the order they were posted.
    /// </summary>
    public static DateTimeOffset? OwedSince(IEnumerable<MerchantMovement> movements, AssetId asset)
    {
        ArgumentNullException.ThrowIfNull(movements);
        var owed = 0m;
        DateTimeOffset? since = null;
        foreach (var movement in movements.Where(movement => movement.Account == AccountCodes.ReceivableFromMerchants && movement.Amount.Asset.Id == asset))
        {
            var before = owed;
            owed += movement.Side == EntrySide.Debit ? movement.Amount.Amount : -movement.Amount.Amount;
            if (before <= 0m && owed > 0m)
            {
                since = movement.At; // from nothing (or less) to owing: a debt begins here; any earlier one was repaid in full
            }
        }

        return owed > 0m ? since : null;
    }

    /// <summary>The balances counting only the movements before <paramref name="before"/>.</summary>
    public static MerchantBalance BalanceBefore(IEnumerable<MerchantMovement> movements, DateTimeOffset before)
    {
        ArgumentNullException.ThrowIfNull(movements);
        var waiting = new Dictionary<AssetId, Money>();
        var owed = new Dictionary<AssetId, Money>();
        foreach (var movement in movements.Where(movement => movement.At < before))
        {
            if (movement.Account == AccountCodes.PayableToMerchants)
            {
                Move(waiting, movement.Amount, grows: movement.Side == EntrySide.Credit);
            }
            else if (movement.Account == AccountCodes.ReceivableFromMerchants)
            {
                Move(owed, movement.Amount, grows: movement.Side == EntrySide.Debit);
            }
        }

        return new MerchantBalance(NotZero(waiting), NotZero(owed));
    }

    /// <summary>The movements added up by type and asset, ordered by type and then asset.</summary>
    public static IReadOnlyList<MerchantTotal> Totals(IEnumerable<MerchantMovement> movements)
    {
        ArgumentNullException.ThrowIfNull(movements);
        return
        [
            .. movements
                .GroupBy(movement => (movement.Type, Asset: movement.Amount.Asset.Id))
                .OrderBy(group => group.Key.Type)
                .ThenBy(group => group.Key.Asset.ToString(), StringComparer.Ordinal)
                .Select(group => new MerchantTotal(
                    group.Key.Type,
                    group.Aggregate(Money.Zero(group.First().Amount.Asset), (sum, movement) => sum.Add(movement.Amount)),
                    group.Count())),
        ];
    }

    /// <summary>
    /// The books over [<paramref name="from"/>, <paramref name="to"/>): the balances before and after, the totals of all the movements
    /// in it, and <paramref name="limit"/> of those movements after the first <paramref name="skip"/>, oldest first.
    /// </summary>
    public static MerchantStatement Statement(IReadOnlyList<MerchantMovement> movements, DateTimeOffset from, DateTimeOffset to, int skip, int limit)
    {
        ArgumentNullException.ThrowIfNull(movements);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        // OrderBy is stable, so movements posted at the same moment stay in the order the entries were posted.
        var period = movements.Where(movement => movement.At >= from && movement.At < to).OrderBy(movement => movement.At).ToList();
        return new MerchantStatement(
            from,
            to,
            BalanceBefore(movements, from),
            BalanceBefore(movements, to),
            Totals(period),
            [.. period.Skip(skip).Take(limit)],
            period.Count);
    }

    private static MerchantMovementType TypeOf(string account, EntrySide side, string kind) => (account, side) switch
    {
        (AccountCodes.PayableToMerchants, EntrySide.Debit) when kind == EntryKinds.SettlementSetOff => MerchantMovementType.SettlementSetOff,
        (AccountCodes.ReceivableFromMerchants, EntrySide.Credit) when kind == EntryKinds.SettlementSetOff => MerchantMovementType.OwedRepaid,
        (AccountCodes.PayableToMerchants, EntrySide.Credit) => MerchantMovementType.SettlementDue,
        (AccountCodes.PayableToMerchants, EntrySide.Debit) => MerchantMovementType.SettlementSent,
        (AccountCodes.ServiceFees, EntrySide.Credit) => MerchantMovementType.ServiceFee,
        (AccountCodes.GstPayable, EntrySide.Credit) => MerchantMovementType.Gst,
        (AccountCodes.NetworkFeeRecovery, EntrySide.Credit) when kind is EntryKinds.CryptoSent or EntryKinds.CryptoSold or EntryKinds.SettlementClosed =>
            MerchantMovementType.NetworkFee,
        (AccountCodes.ReceivableFromMerchants, EntrySide.Debit) when kind == EntryKinds.FiatRefunded => MerchantMovementType.Refund,
        (AccountCodes.ReceivableFromMerchants, EntrySide.Debit) when kind == EntryKinds.Chargeback => MerchantMovementType.Chargeback,
        (AccountCodes.ReceivableFromMerchants, EntrySide.Credit) when kind == EntryKinds.ChargebackReversed => MerchantMovementType.ChargebackReversed,
        _ => MerchantMovementType.Other,
    };

    private static void Move(Dictionary<AssetId, Money> sums, Money amount, bool grows)
    {
        var current = sums.TryGetValue(amount.Asset.Id, out var existing) ? existing : Money.Zero(amount.Asset);
        sums[amount.Asset.Id] = grows ? current.Add(amount) : current.Subtract(amount);
    }

    private static List<Money> NotZero(Dictionary<AssetId, Money> sums) =>
        [.. sums.Values.Where(money => money.Amount != 0m).OrderBy(money => money.Asset.Id.ToString(), StringComparer.Ordinal)];
}
