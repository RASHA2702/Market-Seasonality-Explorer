using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Domain.Ledger;

/// <summary>
/// The journal entries of money that reached the gateway's bank for no payment to apply it to. A credit that pays a bank transfer is
/// booked as any payment is, as money received on its order, and needs nothing here. One that pays nothing is held in its own
/// liability account from the moment it is known to pay nothing, and leaves it when it is sent back, so what the gateway holds
/// for want of a payment is always visible and is zero once everything has been returned. Each entry belongs to the credit.
/// </summary>
public static class BankCreditPostings
{
    /// <summary>The money is held: the bank has it, and it is owed back to its sender.</summary>
    public static JournalEntry Held(BankCredit credit, string provider, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(credit);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (!credit.WasHeld)
        {
            throw new InvalidOperationException($"Bank credit {credit.CreditId} is {credit.Status}: only money that pays nothing is held.");
        }

        var asset = credit.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing(provider, asset), credit.Amount)
            .Credit(LedgerAccount.UnmatchedBankCredits(asset), credit.Amount)
            .Build(
                EntryKinds.BankCreditHeld,
                credit.CreditId,
                at,
                new ExternalReference(provider, credit.BankCreditId, credit.Amount, credit.ReceivedAt));
    }

    /// <summary>The held money went back to its sender.</summary>
    public static JournalEntry Returned(BankCredit credit, string provider, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(credit);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (credit.Status != BankCreditStatus.Returned || credit.ReturnReference is not { } reference || credit.ReturnedAt is not { } returnedAt)
        {
            throw new InvalidOperationException($"Bank credit {credit.CreditId} is {credit.Status}: only money that was sent back is booked as returned.");
        }

        var asset = credit.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.UnmatchedBankCredits(asset), credit.Amount)
            .Credit(LedgerAccount.PspClearing(provider, asset), credit.Amount)
            .Build(EntryKinds.BankCreditReturned, credit.CreditId, at, new ExternalReference(provider, reference, credit.Amount, returnedAt));
    }
}
