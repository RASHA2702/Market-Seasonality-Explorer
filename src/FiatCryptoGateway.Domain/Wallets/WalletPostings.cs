using FiatCryptoGateway.Domain.Ledger;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>
/// The books of people's wallets. The money is in the account of the licensed company that issued the wallet (an asset: it is held there
/// for these people) and is owed to the people (a liability, never revenue). Every movement changes both by the same amount, so what is held is
/// always exactly what is owed. Each entry belongs to its movement.
/// </summary>
public static class WalletPostings
{
    public static JournalEntry For(WalletBalance balance, WalletMovement movement)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(movement);
        var currency = movement.Amount.Asset.Id;
        var held = LedgerAccount.WalletFunds(balance.Issuer, currency);
        var owed = LedgerAccount.WalletBalances(currency);
        var entry = new JournalEntryBuilder();
        entry = movement.IsIn
            ? entry.Debit(held, movement.Amount).Credit(owed, movement.Amount)
            : entry.Debit(owed, movement.Amount).Credit(held, movement.Amount);
        return entry.Build(
            KindOf(movement.Kind),
            movement.MovementId,
            movement.At,
            new ExternalReference(balance.Issuer, ReferenceOf(movement), movement.Amount, movement.At));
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

    private static string KindOf(WalletMovementKind kind) => kind switch
    {
        WalletMovementKind.MoneyAdded => EntryKinds.WalletMoneyAdded,
        WalletMovementKind.Payment => EntryKinds.WalletPayment,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "This kind of movement has no entry in the books yet."),
    };
}
