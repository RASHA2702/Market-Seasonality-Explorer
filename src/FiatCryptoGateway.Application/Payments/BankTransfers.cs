using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Payments;

public sealed class BankCreditConcurrencyException : Exception
{
    public BankCreditConcurrencyException()
        : base("The bank credit changed since it was loaded.")
    {
    }

    public BankCreditConcurrencyException(string message)
        : base(message)
    {
    }

    public BankCreditConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What storing a credit the bank reported did: the credit as it is stored, and whether this call stored it.</summary>
public sealed record BankCreditAdded(BankCredit Credit, bool IsNew);

/// <summary>
/// The gateway's own record of the money that reached its account at the bank, and the books of the money that pays nothing. A
/// credit is kept once however often the bank reports it (the feed delivers at least once), and each change to it is saved with
/// the steps of its history that are new and the journal entries of that change, in one transaction, so a crash can never leave
/// a credit moved without its books or its books without the move.
/// </summary>
public interface IBankCreditStore
{
    /// <summary>
    /// Stores a credit the bank reported, once. If the bank's identifier for it is already stored, nothing changes and the credit
    /// stored earlier is returned, as it stands now, with <see cref="BankCreditAdded.IsNew"/> false.
    /// </summary>
    Task<BankCreditAdded> AddIfNewAsync(BankCredit credit, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a changed credit with the steps of its history that are new and the journal entries of the change. Throws
    /// <see cref="BankCreditConcurrencyException"/> if it changed since it was loaded. Matching a second credit to a payment that
    /// another credit already pays is a programming error (<see cref="InvalidOperationException"/>): the processor decides one
    /// credit at a time under the payment's lock.
    /// </summary>
    Task SaveAsync(BankCredit credit, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    Task<BankCredit?> FindAsync(Guid creditId, CancellationToken cancellationToken);

    /// <summary>The credit the bank gave this identifier.</summary>
    Task<BankCredit?> FindByBankIdAsync(string bankCreditId, CancellationToken cancellationToken);

    /// <summary>The credit that was matched to this payment and whose payment is still being completed, if there is one.</summary>
    Task<BankCredit?> FindMatchedForAttemptAsync(Guid attemptId, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> credits in this status, the one that arrived first first.</summary>
    Task<IReadOnlyList<BankCredit>> ListByStatusAsync(BankCreditStatus status, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Credits that were held for want of a payment (to be sent back, or sent back since) whose money arrived within
    /// [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by the bank's clock, for the daily report.
    /// </summary>
    Task<IReadOnlyList<BankCredit>> ListHeldBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);

    /// <summary>Credits sent back within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by the bank's clock, for the daily report.</summary>
    Task<IReadOnlyList<BankCredit>> ListReturnedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}
