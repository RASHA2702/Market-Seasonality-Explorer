using FiatCryptoGateway.Domain.Ledger;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>
/// The books of people's wallets. The money is in the account of the licensed company that issued the wallet (an asset: it is held there
/// for these people) and is owed to the people (a liability, never revenue), in a wallet or on its way between a wallet and a card. Every
/// entry changes both by the same amount, so in each currency what is held is always exactly what is owed. The entry of a movement belongs to
/// the movement, and what happens to a card before, after or instead of that belongs to the top-up or to the sending back.
/// </summary>
public static class WalletPostings
{
    public static JournalEntry For(WalletBalance balance, WalletMovement movement) => Of(balance, movement, new JournalEntryBuilder());

    /// <summary>
    /// The movement that puts a card's money into the wallet. The company exchanges it, so what it held in the card's currency it holds in the
    /// wallet's from now on. It owes the gateway the fee and the tax on it.
    /// </summary>
    public static JournalEntry For(WalletBalance balance, WalletMovement movement, TopUp topUp)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(topUp);
        var (_, fee, tax, _, _, charged) = topUp.Cost;
        return Of(
            balance,
            movement,
            new JournalEntryBuilder()
                .Debit(LedgerAccount.WalletCardMoney(charged.Asset.Id), charged)
                .Credit(LedgerAccount.WalletFunds(balance.Issuer, charged.Asset.Id), charged)
                .Debit(LedgerAccount.ReceivableFromWalletIssuer(balance.Issuer, fee.Asset.Id), fee.Add(tax))
                .Credit(LedgerAccount.WalletFees(fee.Asset.Id), fee)
                .Credit(LedgerAccount.WalletGstPayable(tax.Asset.Id), tax));
    }

    /// <summary>
    /// The movement that takes what goes back to a card out of the wallet. The company exchanges it, so what it held in the wallet's currency it
    /// holds in the card's from now on, and still owes it to the person until the card has it.
    /// </summary>
    public static JournalEntry For(WalletBalance balance, WalletMovement movement, SendBack sendBack)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(sendBack);
        var returned = sendBack.Cost.Returned;
        return Of(
            balance,
            movement,
            new JournalEntryBuilder()
                .Debit(LedgerAccount.WalletFunds(balance.Issuer, returned.Asset.Id), returned)
                .Credit(LedgerAccount.WalletCardMoney(returned.Asset.Id), returned));
    }

    /// <summary>The network took the money from the card. The licensed company has it, and owes it to the person.</summary>
    public static JournalEntry CardCharged(string issuer, TopUp topUp, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        var charged = topUp.Cost.Charged;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.WalletFunds(issuer, charged.Asset.Id), charged)
            .Credit(LedgerAccount.WalletCardMoney(charged.Asset.Id), charged)
            .Build(
                EntryKinds.WalletCardCharged,
                topUp.TopUpId,
                at,
                new ExternalReference(issuer, topUp.Card!.RailReference!, charged, topUp.Card.TakenAt!.Value));
    }

    /// <summary>The network gave all of it back to the card, at <paramref name="returnedAt"/> by its own clock.</summary>
    public static JournalEntry CardReturned(string issuer, TopUp topUp, DateTimeOffset returnedAt, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        return CardReturned(topUp.TopUpId, new ExternalReference(issuer, topUp.Card!.RailReference!, topUp.Cost.Charged, returnedAt), at);
    }

    /// <summary>
    /// The network gave what was left in the wallet back to the card, at <paramref name="returnedAt"/> by its own clock. One payment by card can
    /// get money back more than once, so the reference is that of this one time.
    /// </summary>
    public static JournalEntry CardReturned(string issuer, SendBack sendBack, DateTimeOffset returnedAt, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(sendBack);
        return CardReturned(sendBack.SendBackId, new ExternalReference(issuer, sendBack.RefundKey, sendBack.Cost.Returned, returnedAt), at);
    }

    /// <summary>
    /// What the issuer calls the movement. No issuer is connected: in the sandbox the gateway plays it, and the reference is made from the
    /// movement's own identifier.
    /// </summary>
    public static string ReferenceOf(WalletMovement movement)
    {
        ArgumentNullException.ThrowIfNull(movement);
        return $"sbx_wm_{movement.MovementId:N}";
    }

    private static JournalEntry CardReturned(Guid subject, ExternalReference returned, DateTimeOffset at) =>
        new JournalEntryBuilder()
            .Debit(LedgerAccount.WalletCardMoney(returned.Amount.Asset.Id), returned.Amount)
            .Credit(LedgerAccount.WalletFunds(returned.Provider, returned.Amount.Asset.Id), returned.Amount)
            .Build(EntryKinds.WalletCardReturned, subject, at, returned);

    private static JournalEntry Of(WalletBalance balance, WalletMovement movement, JournalEntryBuilder entry)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(movement);
        var currency = movement.Amount.Asset.Id;
        var held = LedgerAccount.WalletFunds(balance.Issuer, currency);
        var owed = LedgerAccount.WalletBalances(currency);
        entry = movement.IsIn
            ? entry.Debit(held, movement.Amount).Credit(owed, movement.Amount)
            : entry.Debit(owed, movement.Amount).Credit(held, movement.Amount);
        return entry.Build(
            KindOf(movement.Kind),
            movement.MovementId,
            movement.At,
            new ExternalReference(balance.Issuer, ReferenceOf(movement), movement.Amount, movement.At));
    }

    private static string KindOf(WalletMovementKind kind) => kind switch
    {
        WalletMovementKind.MoneyAdded => EntryKinds.WalletMoneyAdded,
        WalletMovementKind.Payment => EntryKinds.WalletPayment,
        WalletMovementKind.SentBack => EntryKinds.WalletSentBack,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "This kind of movement has no entry in the books yet."),
    };
}
