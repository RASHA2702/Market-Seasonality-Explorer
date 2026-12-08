using System.Text.RegularExpressions;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Domain.Payments;

/// <summary>Where a card dispute stands. What can happen to an open dispute (the merchant's answer, the network's decision) comes later.</summary>
public enum CardDisputeStatus
{
    /// <summary>
    /// The customer's bank has disputed the payment and the card network has taken the disputed amount back from the
    /// processor. The merchant may answer until the network's deadline.
    /// </summary>
    Open,
}

/// <summary>Why the customer's bank says a card payment should be reversed, as the card network reports it.</summary>
public enum CardDisputeReason
{
    /// <summary>The cardholder says they did not make the payment.</summary>
    Fraud,

    /// <summary>The customer says they did not get what they paid for.</summary>
    NotReceived,

    /// <summary>The customer says what they got is not what was described.</summary>
    NotAsDescribed,

    /// <summary>The customer says they were charged more than once.</summary>
    Duplicate,

    /// <summary>The customer says a refund they were promised never came.</summary>
    CreditNotProcessed,

    /// <summary>Any other reason the network gives.</summary>
    Other,
}

public sealed record CardDisputeEvent(int Sequence, CardDisputeStatus? From, CardDisputeStatus To, DateTimeOffset OccurredAt, string Reason);

/// <summary>
/// What the card network says when a customer's bank disputes a payment: its own case identifier, its reference for the
/// payment (the one it gave when the payment was approved), how much it took back and why, when it did (by its clock), and
/// the time by which the merchant may answer.
/// </summary>
public sealed record CardDisputeNotice(
    string NetworkCaseId,
    string RailReference,
    Money Amount,
    CardDisputeReason Reason,
    DateTimeOffset OpenedAt,
    DateTimeOffset RespondBy);

/// <summary>The checks a card network's dispute must pass before the gateway records it.</summary>
public static class CardDisputeRules
{
    /// <summary>
    /// A dispute is recorded here for a card payment the gateway's processor took and kept, of an order the merchant was paid
    /// for, in the payment's currency, and for more than zero and no more than was taken.
    /// </summary>
    public static void EnsureDisputable(PaymentAttempt payment, OrderStatus orderStatus, CardDisputeNotice notice)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(notice);
        if (payment.Method != PaymentMethod.Card || payment.Status != PaymentAttemptStatus.Captured)
        {
            throw new GatewayRuleException("DISPUTE_NOT_SUPPORTED", "Only a card payment the gateway's processor took and kept is disputed here.");
        }

        if (orderStatus != OrderStatus.Completed)
        {
            throw new GatewayRuleException("DISPUTE_NOT_SUPPORTED", "A dispute is handled here only for an order the merchant has been paid for.");
        }

        if (notice.Amount.Asset.Id != payment.Amount.Asset.Id)
        {
            throw new GatewayRuleException("DISPUTE_CURRENCY_MISMATCH", $"A dispute is in the currency the customer paid in ({payment.Amount.Asset.Id}).");
        }

        if (!notice.Amount.IsPositive || notice.Amount.Amount > payment.Amount.Amount)
        {
            throw new GatewayRuleException(
                "DISPUTE_EXCEEDS_PAYMENT", $"A dispute is for more than zero and at most the {payment.Amount} that was taken.");
        }
    }
}

/// <summary>
/// A customer's bank disputing a card payment through the card network (a chargeback). The network takes the disputed amount
/// back from the processor when the dispute opens, and from then on the merchant, who was already paid for the order, owes it
/// to the gateway; the merchant gets it back if it wins the dispute. A payment is disputed once. Every step is kept in an
/// append-only history.
/// </summary>
public sealed partial class CardDispute
{
    private readonly List<CardDisputeEvent> _events = [];

    private CardDispute(
        Guid disputeId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        string networkCaseId,
        Money amount,
        CardDisputeReason reason,
        CardDisputeStatus status,
        DateTimeOffset openedAt,
        DateTimeOffset respondBy,
        DateTimeOffset createdAt)
    {
        DisputeId = disputeId;
        OrderId = orderId;
        AttemptId = attemptId;
        ClientId = clientId;
        NetworkCaseId = networkCaseId;
        Amount = amount;
        Reason = reason;
        Status = status;
        OpenedAt = openedAt;
        RespondBy = respondBy;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid DisputeId { get; }

    public Guid OrderId { get; }

    /// <summary>The captured card payment the customer's bank disputed.</summary>
    public Guid AttemptId { get; }

    public string ClientId { get; }

    /// <summary>The card network's identifier for the dispute: what the ledger refers to and the daily report lists.</summary>
    public string NetworkCaseId { get; }

    /// <summary>What the network took back for the customer.</summary>
    public Money Amount { get; }

    public CardDisputeReason Reason { get; }

    public CardDisputeStatus Status { get; }

    /// <summary>When the network opened the dispute and took the money, by its clock.</summary>
    public DateTimeOffset OpenedAt { get; }

    /// <summary>The network's deadline for the merchant's answer.</summary>
    public DateTimeOffset RespondBy { get; }

    /// <summary>When the gateway recorded the dispute.</summary>
    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyList<CardDisputeEvent> Events => _events.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change.</summary>
    public int Version { get; internal set; }

    /// <summary>Records the network's <paramref name="notice"/> about <paramref name="payment"/> as an open dispute.</summary>
    public static CardDispute Open(Guid disputeId, PaymentAttempt payment, CardDisputeNotice notice, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(notice);
        if (disputeId == Guid.Empty)
        {
            throw new ArgumentException("A dispute needs its own identifier.", nameof(disputeId));
        }

        if (!string.Equals(notice.RailReference, payment.RailReference, StringComparison.Ordinal))
        {
            throw new ArgumentException("The network's notice is about another payment.", nameof(notice));
        }

        if (!NetworkCaseIdPattern().IsMatch(notice.NetworkCaseId))
        {
            throw new ArgumentException("A network case identifier is 1 to 64 letters, digits, hyphens or underscores.", nameof(notice));
        }

        if (notice.RespondBy <= notice.OpenedAt)
        {
            throw new ArgumentException("The network's deadline for an answer comes after the dispute opened.", nameof(notice));
        }

        var dispute = new CardDispute(
            disputeId,
            payment.OrderId,
            payment.AttemptId,
            payment.ClientId,
            notice.NetworkCaseId,
            notice.Amount,
            notice.Reason,
            CardDisputeStatus.Open,
            notice.OpenedAt,
            notice.RespondBy,
            now);
        dispute._events.Add(new CardDisputeEvent(1, null, CardDisputeStatus.Open, now, "DISPUTE_OPENED"));
        return dispute;
    }

    /// <summary>An independent copy, for stores that keep disputes in memory.</summary>
    public CardDispute Copy() => Restore(
        DisputeId, OrderId, AttemptId, ClientId, NetworkCaseId, Amount, Reason, Status, OpenedAt, RespondBy, CreatedAt, UpdatedAt, Version, _events);

    internal static CardDispute Restore(
        Guid disputeId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        string networkCaseId,
        Money amount,
        CardDisputeReason reason,
        CardDisputeStatus status,
        DateTimeOffset openedAt,
        DateTimeOffset respondBy,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        int version,
        IEnumerable<CardDisputeEvent> events)
    {
        var dispute = new CardDispute(disputeId, orderId, attemptId, clientId, networkCaseId, amount, reason, status, openedAt, respondBy, createdAt)
        {
            UpdatedAt = updatedAt,
            Version = version,
        };
        var history = events.OrderBy(entry => entry.Sequence).ToList();

        // The status and the history are saved together, so they always agree; a record where they do not is refused.
        if (history.Count == 0 || history[^1].To != status)
        {
            throw new InvalidOperationException($"Dispute {disputeId} is {status} but its history does not agree.");
        }

        dispute._events.AddRange(history);
        return dispute;
    }

    // \z, not $: a case identifier with a line break after it is not one.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NetworkCaseIdPattern();
}
