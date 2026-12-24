using System.Text.RegularExpressions;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Domain.Payments;

/// <summary>The payment network a bank transfer came over. The bank limits each one: see the transfer rail.</summary>
public enum TransferNetwork
{
    /// <summary>Instant, for amounts up to a limit the bank sets.</summary>
    Imps,

    /// <summary>Any amount, but sent in batches, so it can take a while to arrive.</summary>
    Neft,

    /// <summary>Instant, for large amounts only.</summary>
    Rtgs,
}

/// <summary>
/// Where a credit stands. A credit is first kept as received. Then it either pays the bank transfer that was waiting for it
/// (matched, and applied once that payment is taken) or pays nothing, and is held until it is sent back to the sender.
/// </summary>
public enum BankCreditStatus
{
    /// <summary>The bank told us the money arrived and we kept a record of it. Nothing is decided yet.</summary>
    Received,

    /// <summary>The money pays a bank transfer that was waiting for it. The payment is being completed.</summary>
    Matched,

    /// <summary>The payment it paid was taken. The end.</summary>
    Applied,

    /// <summary>The money pays nothing. It is held, in its own account of the books, until it is sent back.</summary>
    ToReturn,

    /// <summary>The money went back to the sender. The end.</summary>
    Returned,
}

public sealed record BankCreditEvent(int Sequence, BankCreditStatus? From, BankCreditStatus To, DateTimeOffset OccurredAt, string Reason);

/// <summary>Why a credit moved to its next status. A credit that is held says why in the reason of that step: see <see cref="BankCreditReturnReasons"/>.</summary>
public static class BankCreditCauses
{
    public const string Received = "CREDIT_RECEIVED";
    public const string Matched = "MATCHED_TO_PAYMENT";
    public const string Applied = "APPLIED_TO_PAYMENT";
    public const string Returned = "RETURNED_TO_SENDER";
}

/// <summary>Why a credit is sent back to its sender. Stable codes, never free text.</summary>
public static class BankCreditReturnReasons
{
    /// <summary>The account it was sent to is none of ours, or belongs to no bank transfer.</summary>
    public const string UnknownReference = "UNKNOWN_REFERENCE";

    /// <summary>The account is a waiting payment's, but the amount is not the amount asked for.</summary>
    public const string WrongAmount = "WRONG_AMOUNT";

    /// <summary>The payment it was meant for ended before the money arrived: it timed out, was replaced, was declined or failed.</summary>
    public const string LateOrClosed = "LATE_OR_CLOSED";

    /// <summary>The payment, or its order, was already paid.</summary>
    public const string AlreadyPaid = "ALREADY_PAID";

    /// <summary>The order can no longer be paid.</summary>
    public const string OrderClosed = "ORDER_CLOSED";

    public static IReadOnlyList<string> All { get; } = [UnknownReference, WrongAmount, LateOrClosed, AlreadyPaid, OrderClosed];
}

/// <summary>What the gateway does with a credit: it pays the payment waiting for it, or it is sent back for the reason given.</summary>
public sealed record BankCreditDecision(string? ReturnReason)
{
    public bool Pays => ReturnReason is null;

    public static BankCreditDecision Pay { get; } = new((string?)null);

    public static BankCreditDecision SendBack(string reason) => new(reason);
}

/// <summary>
/// The rules that say whether a credit pays a payment. A credit is matched by the account it was sent to, never by a remark the
/// customer wrote, and it is accepted only when the account is a bank transfer's of ours, the payment is still waiting, it came in
/// time, the order can still be paid and the amount is exactly the amount asked for. Anything else goes back, with the reason.
/// Nothing is guessed: money that does not fit is not made to.
/// </summary>
public static class BankCreditMatching
{
    /// <param name="credit">The credit that arrived.</param>
    /// <param name="payment">The bank transfer attempt whose account the credit was sent to, if there is one.</param>
    /// <param name="orderPayment">The attempt of that order that was taken, if any attempt was (this one or another).</param>
    /// <param name="order">The order the attempt is for.</param>
    public static BankCreditDecision Judge(BankCredit credit, PaymentAttempt? payment, PaymentAttempt? orderPayment, PaymentOrder? order)
    {
        ArgumentNullException.ThrowIfNull(credit);
        if (payment is null || payment.Method != PaymentMethod.BankTransfer
            || !string.Equals(payment.RailReference, credit.AccountNumber, StringComparison.Ordinal))
        {
            return BankCreditDecision.SendBack(BankCreditReturnReasons.UnknownReference);
        }

        // An approved transfer is one whose money was already matched: a second credit for it is a second payment of the same order.
        if (orderPayment is not null || payment.WasCaptured || payment.Status == PaymentAttemptStatus.Authorized)
        {
            return BankCreditDecision.SendBack(BankCreditReturnReasons.AlreadyPaid);
        }

        // The bank's own clock decides whether it came in time: a credit that was in time but noticed late is still honoured.
        if (payment.Status != PaymentAttemptStatus.AwaitingAuthentication || credit.ReceivedAt >= payment.ExpiresAt)
        {
            return BankCreditDecision.SendBack(BankCreditReturnReasons.LateOrClosed);
        }

        if (order is null || order.Status != OrderStatus.AwaitingFiatPayment || credit.ReceivedAt >= order.PaymentDeadline)
        {
            return BankCreditDecision.SendBack(BankCreditReturnReasons.OrderClosed);
        }

        return credit.Amount == payment.Amount ? BankCreditDecision.Pay : BankCreditDecision.SendBack(BankCreditReturnReasons.WrongAmount);
    }
}

/// <summary>
/// Money that reached the gateway's account at the bank, as the bank reported it: the bank's own identifier for it, the account
/// it was sent to (a bank transfer's virtual account, which is how it is matched), how much came, over which network, from whom,
/// and when (by the bank's clock). It moves through a fixed set of steps, each kept in an append-only history. A credit is
/// kept once, whatever number of times the bank reports it. Nothing here holds a bank login, and the sender is kept only as the
/// short, masked label the bank gives.
/// </summary>
public sealed partial class BankCredit
{
    public const int MaxSenderLabelLength = 64;

    private static readonly Dictionary<BankCreditStatus, BankCreditStatus[]> Legal =
        new()
        {
            [BankCreditStatus.Received] = [BankCreditStatus.Matched, BankCreditStatus.ToReturn],
            [BankCreditStatus.Matched] = [BankCreditStatus.Applied],
            [BankCreditStatus.ToReturn] = [BankCreditStatus.Returned],
        };

    private readonly List<BankCreditEvent> _events = [];

    private BankCredit(
        Guid creditId,
        string bankCreditId,
        string accountNumber,
        Money amount,
        TransferNetwork network,
        string? senderLabel,
        DateTimeOffset receivedAt,
        BankCreditStatus status,
        DateTimeOffset createdAt)
    {
        CreditId = creditId;
        BankCreditId = bankCreditId;
        AccountNumber = accountNumber;
        Amount = amount;
        Network = network;
        SenderLabel = senderLabel;
        ReceivedAt = receivedAt;
        Status = status;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    /// <summary>The gateway's own identifier for the credit: what the ledger refers to.</summary>
    public Guid CreditId { get; }

    /// <summary>The bank's identifier for the credit (its transaction reference): what the daily report lists, and what makes a credit reported twice the same one.</summary>
    public string BankCreditId { get; }

    /// <summary>The account the money was sent to: the virtual account of a bank transfer, when it is one of ours.</summary>
    public string AccountNumber { get; }

    public Money Amount { get; }

    public TransferNetwork Network { get; }

    /// <summary>The sender as the bank gives it (a name and the end of the account number, masked), or null when the bank gave none.</summary>
    public string? SenderLabel { get; }

    /// <summary>When the money reached the gateway's account, by the bank's clock.</summary>
    public DateTimeOffset ReceivedAt { get; }

    public BankCreditStatus Status { get; private set; }

    /// <summary>The bank transfer the account belongs to. Null while the credit is received, and for money sent to an account that is none of ours.</summary>
    public Guid? AttemptId { get; private set; }

    public Guid? OrderId { get; private set; }

    public string? ClientId { get; private set; }

    /// <summary>Why the money is being sent back: one of <see cref="BankCreditReturnReasons"/>. Null for a credit that pays a payment.</summary>
    public string? ReturnReason { get; private set; }

    /// <summary>The bank's reference for the money it sent back.</summary>
    public string? ReturnReference { get; private set; }

    public DateTimeOffset? ReturnedAt { get; private set; }

    /// <summary>When the gateway first recorded the credit.</summary>
    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyList<BankCreditEvent> Events => _events.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change.</summary>
    public int Version { get; internal set; }

    /// <summary>Whether the money is, or was, held for want of a payment to pay: it sits in the books until it is sent back.</summary>
    public bool WasHeld => Status is BankCreditStatus.ToReturn or BankCreditStatus.Returned;

    /// <summary>Records a credit the bank reported.</summary>
    public static BankCredit Receive(
        Guid creditId,
        string bankCreditId,
        string accountNumber,
        Money amount,
        TransferNetwork network,
        string? senderLabel,
        DateTimeOffset receivedAt,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (creditId == Guid.Empty)
        {
            throw new ArgumentException("A credit needs its own identifier.", nameof(creditId));
        }

        if (bankCreditId is null || !BankCreditIdPattern().IsMatch(bankCreditId))
        {
            throw new ArgumentException("A bank's identifier for a credit is 1 to 64 letters, digits, hyphens or underscores.", nameof(bankCreditId));
        }

        if (accountNumber is null || !AccountNumberPattern().IsMatch(accountNumber))
        {
            throw new ArgumentException("An account number is 4 to 32 letters or digits.", nameof(accountNumber));
        }

        if (!amount.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "A credit is for a positive amount.");
        }

        if (!Enum.IsDefined(network))
        {
            throw new ArgumentOutOfRangeException(nameof(network), "A credit came over a network the gateway knows.");
        }

        if (senderLabel is not null
            && (string.IsNullOrWhiteSpace(senderLabel) || senderLabel.Length > MaxSenderLabelLength || CardNumbers.ContainsCardLikeNumber(senderLabel)))
        {
            throw new ArgumentException($"A sender is described by at most {MaxSenderLabelLength} characters and never by a full account number.", nameof(senderLabel));
        }

        var credit = new BankCredit(creditId, bankCreditId, accountNumber, amount, network, senderLabel, receivedAt, BankCreditStatus.Received, now);
        credit._events.Add(new BankCreditEvent(1, null, BankCreditStatus.Received, now, BankCreditCauses.Received));
        return credit;
    }

    /// <summary>The money pays <paramref name="payment"/>, the bank transfer waiting for it.</summary>
    public void Match(PaymentAttempt payment, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        if (payment.Method != PaymentMethod.BankTransfer
            || !string.Equals(payment.RailReference, AccountNumber, StringComparison.Ordinal)
            || payment.Amount != Amount)
        {
            throw new ArgumentException("The credit does not pay that payment: it must be a bank transfer's account, for exactly its amount.", nameof(payment));
        }

        Move(BankCreditStatus.Matched, BankCreditCauses.Matched, now);
        AttemptId = payment.AttemptId;
        OrderId = payment.OrderId;
        ClientId = payment.ClientId;
    }

    /// <summary>The payment the credit paid was taken.</summary>
    public void Apply(DateTimeOffset now) => Move(BankCreditStatus.Applied, BankCreditCauses.Applied, now);

    /// <summary>
    /// The money pays nothing and is held until it is sent back, for <paramref name="reason"/> (one of
    /// <see cref="BankCreditReturnReasons"/>). <paramref name="payment"/> is the bank transfer whose account it was sent to: none for an
    /// unknown reference, and always one for any other reason.
    /// </summary>
    public void Hold(string reason, PaymentAttempt? payment, DateTimeOffset now)
    {
        if (reason is null || !BankCreditReturnReasons.All.Contains(reason))
        {
            throw new ArgumentException("A credit is sent back for one of the reasons the gateway knows.", nameof(reason));
        }

        if ((reason == BankCreditReturnReasons.UnknownReference) != (payment is null))
        {
            throw new ArgumentException("Only money sent to an account that is none of ours is sent back as an unknown reference, and then it names no payment.", nameof(payment));
        }

        Move(BankCreditStatus.ToReturn, reason, now);
        ReturnReason = reason;
        if (payment is not null)
        {
            AttemptId = payment.AttemptId;
            OrderId = payment.OrderId;
            ClientId = payment.ClientId;
        }
    }

    /// <summary>The bank sent the money back to the sender, with its own <paramref name="returnReference"/>, at <paramref name="returnedAt"/> (its clock).</summary>
    public void MarkReturned(string returnReference, DateTimeOffset returnedAt, DateTimeOffset now)
    {
        if (returnReference is null || !BankCreditIdPattern().IsMatch(returnReference))
        {
            throw new ArgumentException("A bank's reference for returned money is 1 to 64 letters, digits, hyphens or underscores.", nameof(returnReference));
        }

        Move(BankCreditStatus.Returned, BankCreditCauses.Returned, now);
        ReturnReference = returnReference;
        ReturnedAt = returnedAt;
    }

    /// <summary>An independent copy, for stores that keep credits in memory.</summary>
    public BankCredit Copy() => Restore(
        CreditId, BankCreditId, AccountNumber, Amount, Network, SenderLabel, ReceivedAt, Status, AttemptId, OrderId, ClientId, ReturnReason,
        ReturnReference, ReturnedAt, CreatedAt, UpdatedAt, Version, _events);

    internal static BankCredit Restore(
        Guid creditId,
        string bankCreditId,
        string accountNumber,
        Money amount,
        TransferNetwork network,
        string? senderLabel,
        DateTimeOffset receivedAt,
        BankCreditStatus status,
        Guid? attemptId,
        Guid? orderId,
        string? clientId,
        string? returnReason,
        string? returnReference,
        DateTimeOffset? returnedAt,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        int version,
        IEnumerable<BankCreditEvent> events)
    {
        var credit = new BankCredit(creditId, bankCreditId, accountNumber, amount, network, senderLabel, receivedAt, status, createdAt)
        {
            AttemptId = attemptId,
            OrderId = orderId,
            ClientId = clientId,
            ReturnReason = returnReason,
            ReturnReference = returnReference,
            ReturnedAt = returnedAt,
            UpdatedAt = updatedAt,
            Version = version,
        };
        var history = events.OrderBy(entry => entry.Sequence).ToList();

        // The status and the history are saved together, so they always agree. If they do not, what was read mixes two moments (or
        // the record is damaged), and acting on it could be wrong: refuse it loudly.
        if (history.Count == 0 || history[^1].To != status)
        {
            throw new InvalidOperationException(
                $"Bank credit {creditId} has status {status} but its history ends at {(history.Count == 0 ? "nothing" : history[^1].To)}.");
        }

        credit._events.AddRange(history);
        return credit;
    }

    /// <summary>
    /// Whether <paramref name="value"/> is an identifier the gateway accepts from the bank for a credit (or for the return of one):
    /// 1 to 64 letters, digits, hyphens or underscores. A value that is not may hold anything, so it is never written to a log.
    /// </summary>
    public static bool IsValidBankCreditId(string? value) => value is not null && BankCreditIdPattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex BankCreditIdPattern();

    [GeneratedRegex("^[A-Za-z0-9]{4,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountNumberPattern();

    private void Move(BankCreditStatus next, string reason, DateTimeOffset now)
    {
        if (!Legal.TryGetValue(Status, out var allowed) || !allowed.Contains(next))
        {
            throw new InvalidOperationException($"A bank credit cannot go from {Status} to {next}.");
        }

        _events.Add(new BankCreditEvent(_events.Count + 1, Status, next, now, reason));
        Status = next;
        UpdatedAt = now;
    }
}
