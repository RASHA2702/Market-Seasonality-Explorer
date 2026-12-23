using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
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

    /// <summary>
    /// Of the money that arrived for this order and was held to be sent back (or was sent back since), the one that arrived last,
    /// by the bank's clock. Null if there is none. Money sent to an account that is none of ours names no order, so it is never found.
    /// </summary>
    Task<BankCredit?> FindLatestHeldForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> credits in this status, the one that arrived first first.</summary>
    Task<IReadOnlyList<BankCredit>> ListByStatusAsync(BankCreditStatus status, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Up to <paramref name="limit"/> credits the gateway has not finished with (still to be decided, paying a payment that is not
    /// yet completed, or waiting to be sent back), the one that arrived first first.
    /// </summary>
    Task<IReadOnlyList<BankCredit>> ListUnfinishedAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> credits that were sent back, the one sent back last first.</summary>
    Task<IReadOnlyList<BankCredit>> ListLatestReturnedAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Every credit whose money arrived within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by the bank's clock.</summary>
    Task<IReadOnlyList<BankCredit>> ListReceivedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);

    /// <summary>
    /// Credits that were held for want of a payment (to be sent back, or sent back since) whose money arrived within
    /// [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by the bank's clock, for the daily report.
    /// </summary>
    Task<IReadOnlyList<BankCredit>> ListHeldBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);

    /// <summary>Credits sent back within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by the bank's clock, for the daily report.</summary>
    Task<IReadOnlyList<BankCredit>> ListReturnedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}

/// <summary>
/// Where the customer sends the money for one payment, and how much: the account made for that payment alone, at the gateway's
/// bank, and the networks that can carry this amount. Nothing of the customer's own is in it.
/// </summary>
public sealed record BankTransferInstructions(
    string BeneficiaryName,
    string AccountNumber,
    string Ifsc,
    string BankName,
    Money Amount,
    IReadOnlyList<TransferNetwork> Networks);

/// <summary>
/// A credit as the bank reports it, before the gateway has decided anything about it: the bank's own identifier, the account it was
/// sent to, how much, over which network, from whom (as the bank describes the sender, masked, or null) and when, by the bank's clock.
/// </summary>
public sealed record IncomingBankCredit(
    string BankCreditId,
    string AccountNumber,
    Money Amount,
    TransferNetwork Network,
    string? SenderLabel,
    DateTimeOffset ReceivedAt);

/// <summary>What the bank says when money is sent back to its sender: its own reference for the return, and when, by its clock.</summary>
public sealed record BankCreditReturn(string ReturnReference, DateTimeOffset ReturnedAt);

/// <summary>
/// The rail for bank transfers. Besides taking a payment's account and refunding it like any rail, it is where the gateway reads
/// the money that arrives at its bank and where it sends money back. The feed delivers a credit at least once, until the gateway
/// acknowledges it, so the gateway keeps each credit once however often it is delivered. Money is sent back whole and at most once
/// for a credit: asking again for the same credit gives the same answer. A bank that does not answer in time is a
/// <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface IBankTransferRail : IPaymentRail
{
    /// <summary>Where to send the money for the payment whose account this rail made, for this amount.</summary>
    BankTransferInstructions InstructionsFor(string accountNumber, Money amount);

    /// <summary>Up to <paramref name="limit"/> credits the bank has reported and the gateway has not acknowledged, the one that arrived first first.</summary>
    Task<IReadOnlyList<IncomingBankCredit>> PollCreditsAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Tells the bank these credits are safely kept, so it stops delivering them. Acknowledging a credit it does not know, or twice, is harmless.</summary>
    Task AcknowledgeCreditsAsync(IReadOnlyList<string> bankCreditIds, CancellationToken cancellationToken);

    /// <summary>
    /// Sends the whole credit back to its sender, for a reason (one of <see cref="BankCreditReturnReasons"/>). Asking again for the
    /// same credit gives the return already made, not a second one.
    /// </summary>
    Task<BankCreditReturn> ReturnCreditAsync(string bankCreditId, Money amount, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// The bank's own statement of [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), which is checked each day against
    /// the gateway's records (<see cref="BankStatementSource"/>): each credit that arrived (kind
    /// <see cref="BankStatementKinds.CreditReceived"/>, reference the bank's credit id), each one sent back
    /// (<see cref="EntryKinds.BankCreditReturned"/>, the return reference) and each refund (<see cref="EntryKinds.FiatRefunded"/>,
    /// the idempotency key it was asked for with). The bank knows no orders.
    /// </summary>
    Task<IReadOnlyList<SettlementLine>> GetStatementAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}
