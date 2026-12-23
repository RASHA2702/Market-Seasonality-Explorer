using System.Globalization;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Domain.Payments;

public enum MerchantRefundStatus
{
    /// <summary>Recorded; the payment network has not yet confirmed the money went back.</summary>
    Pending,

    /// <summary>The payment network returned the money to the customer's card or UPI account.</summary>
    Succeeded,
}

public sealed record MerchantRefundEvent(int Sequence, MerchantRefundStatus? From, MerchantRefundStatus To, DateTimeOffset OccurredAt, string Reason);

/// <summary>
/// How long after a payment a merchant may refund it, and how much the gateway lets one merchant owe it at a time, for refunds it
/// paid and card disputes the network took back, before the merchant has paid them back (in the currency of the payments).
/// </summary>
public sealed record MerchantRefundPolicy(TimeSpan Window, decimal MaxOwedByMerchant);

/// <summary>
/// What a merchant's refund is judged on: the payment taken and when, how much of it earlier refunds already give back
/// (pending or done), and what the merchant owes the gateway now (refunds paid and disputes open or lost, and refunds still waiting).
/// </summary>
public sealed record MerchantRefundFacts(
    Money Taken,
    DateTimeOffset TakenAt,
    decimal AlreadyRefunded,
    decimal OwedByMerchant,
    DateTimeOffset Now);

/// <summary>
/// How much of a payment its merchant can still refund: what is left of it, the most one refund may be now (less than what is left
/// when the merchant would come to owe the gateway more than it may; zero when no refund is possible), and until when.
/// </summary>
public sealed record MerchantRefundAllowance(Money Left, Money Most, DateTimeOffset Until);

/// <summary>The rules a merchant's refund must pass before anything is recorded or sent.</summary>
public static class MerchantRefundRules
{
    /// <summary>
    /// Before the merchant is paid, the money is still the customer's and the gateway returns it itself (a held, rejected or
    /// late payment). A merchant refunds only a payment it has been paid for.
    /// </summary>
    public static void EnsureMerchantPaid(OrderStatus status)
    {
        if (status != OrderStatus.Completed)
        {
            throw new GatewayRuleException(
                "REFUND_NOT_ALLOWED", "A payment can be refunded once you have been paid for it. Until then the gateway returns the money itself if the order does not complete.");
        }
    }

    /// <summary>
    /// A payment the customer's bank has disputed is not also refunded by the merchant: the card network has already taken the
    /// disputed amount back for the customer, and the dispute decides where the money goes. Refunding as well could pay the
    /// customer twice.
    /// </summary>
    public static void EnsureNotDisputed(bool disputed)
    {
        if (disputed)
        {
            throw new GatewayRuleException(
                "PAYMENT_DISPUTED", "The customer's bank has disputed this payment, so it cannot also be refunded: the card network has already taken the disputed amount back.");
        }
    }

    /// <summary>
    /// How much of the payment can still be refunded, by the same rules as <see cref="EnsureAllowed"/>: a refund of
    /// <see cref="MerchantRefundAllowance.Most"/> passes them, and one of any more does not.
    /// </summary>
    public static MerchantRefundAllowance Allowance(MerchantRefundPolicy policy, MerchantRefundFacts facts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);
        var until = facts.TakenAt + policy.Window;
        var left = facts.Taken.Amount - facts.AlreadyRefunded;
        var most = facts.Now > until ? 0m : Math.Max(0m, Math.Min(left, policy.MaxOwedByMerchant - facts.OwedByMerchant));
        return new MerchantRefundAllowance(new Money(left, facts.Taken.Asset), Money.RoundDown(most, facts.Taken.Asset), until);
    }

    /// <summary>Refuses a refund of <paramref name="requested"/> that breaks a rule, for the rule it breaks.</summary>
    public static void EnsureAllowed(MerchantRefundPolicy policy, MerchantRefundFacts facts, Money requested)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(requested);

        if (requested.Asset.Id != facts.Taken.Asset.Id)
        {
            throw new GatewayRuleException("REFUND_CURRENCY_MISMATCH", $"A refund is made in the currency the customer paid in ({facts.Taken.Asset.Id}).");
        }

        if (!requested.IsPositive)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "amount must be more than zero.");
        }

        if (facts.Now > facts.TakenAt + policy.Window)
        {
            throw new GatewayRuleException(
                "REFUND_WINDOW_CLOSED",
                $"A payment can be refunded for {policy.Window.TotalDays.ToString(CultureInfo.InvariantCulture)} days after it was taken; this one was taken on {facts.TakenAt:yyyy-MM-dd}.");
        }

        var left = facts.Taken.Amount - facts.AlreadyRefunded;
        if (requested.Amount > left)
        {
            throw new GatewayRuleException(
                "REFUND_EXCEEDS_PAYMENT",
                left > 0 ? $"Only {new Money(left, facts.Taken.Asset)} of this payment is left to refund." : "All of this payment has been refunded.");
        }

        if (facts.OwedByMerchant + requested.Amount > policy.MaxOwedByMerchant)
        {
            throw new GatewayRuleException(
                "MERCHANT_REFUND_LIMIT",
                $"What you owe the gateway for refunds it has paid and card disputes would come to more than the {policy.MaxOwedByMerchant.ToString(CultureInfo.InvariantCulture)} {facts.Taken.Asset.Id} you may owe it at a time.");
        }
    }
}

/// <summary>
/// A merchant giving a customer back all or part of a payment after the merchant was paid for it. The gateway's processor
/// returns the money to the customer's card or UPI account, and from then on the merchant owes it to the gateway. A payment
/// may be refunded in several parts, as long as together they are no more than what was taken. Every step is kept in an
/// append-only history.
/// </summary>
public sealed class MerchantRefund
{
    public const int MaxReasonLength = 500;

    private readonly List<MerchantRefundEvent> _events = [];

    private MerchantRefund(
        Guid refundId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        Money amount,
        string reason,
        string providerRefundId,
        MerchantRefundStatus status,
        DateTimeOffset createdAt)
    {
        RefundId = refundId;
        OrderId = orderId;
        AttemptId = attemptId;
        ClientId = clientId;
        Amount = amount;
        Reason = reason;
        ProviderRefundId = providerRefundId;
        Status = status;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid RefundId { get; }

    public Guid OrderId { get; }

    /// <summary>The captured payment attempt the money goes back to.</summary>
    public Guid AttemptId { get; }

    public string ClientId { get; }

    public Money Amount { get; }

    /// <summary>Why the merchant refunded, in its own words.</summary>
    public string Reason { get; }

    /// <summary>The processor's identifier for this refund: what the ledger refers to and the daily report lists.</summary>
    public string ProviderRefundId { get; }

    public MerchantRefundStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>When the payment network returned the money, by its clock. Null while pending.</summary>
    public DateTimeOffset? RefundedAt { get; private set; }

    public IReadOnlyList<MerchantRefundEvent> Events => _events.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change.</summary>
    public int Version { get; internal set; }

    public static MerchantRefund Request(
        Guid refundId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        Money amount,
        string reason,
        string providerRefundId,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(amount);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerRefundId);
        if (refundId == Guid.Empty || orderId == Guid.Empty || attemptId == Guid.Empty)
        {
            throw new ArgumentException("A refund needs its own, its order's and its payment's identifiers.");
        }

        if (!amount.IsPositive)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "amount must be more than zero.");
        }

        var refund = new MerchantRefund(
            refundId, orderId, attemptId, clientId, amount, CheckReason(reason), providerRefundId, MerchantRefundStatus.Pending, now);
        refund._events.Add(new MerchantRefundEvent(1, null, MerchantRefundStatus.Pending, now, "REFUND_REQUESTED"));
        return refund;
    }

    /// <summary>The payment network returned the money at <paramref name="refundedAt"/> (by its clock).</summary>
    public void Complete(DateTimeOffset refundedAt, DateTimeOffset now)
    {
        if (Status != MerchantRefundStatus.Pending)
        {
            throw new InvalidOperationException($"Refund {RefundId} is {Status}; only a pending refund is completed.");
        }

        _events.Add(new MerchantRefundEvent(_events.Count + 1, Status, MerchantRefundStatus.Succeeded, now, "REFUNDED"));
        Status = MerchantRefundStatus.Succeeded;
        RefundedAt = refundedAt;
        UpdatedAt = now;
    }

    /// <summary>An independent copy, for stores that keep refunds in memory.</summary>
    public MerchantRefund Copy() => Restore(
        RefundId, OrderId, AttemptId, ClientId, Amount, Reason, ProviderRefundId, Status, CreatedAt, UpdatedAt, RefundedAt, Version, _events);

    internal static MerchantRefund Restore(
        Guid refundId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        Money amount,
        string reason,
        string providerRefundId,
        MerchantRefundStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        DateTimeOffset? refundedAt,
        int version,
        IEnumerable<MerchantRefundEvent> events)
    {
        var refund = new MerchantRefund(refundId, orderId, attemptId, clientId, amount, reason, providerRefundId, status, createdAt)
        {
            UpdatedAt = updatedAt,
            RefundedAt = refundedAt,
            Version = version,
        };
        var history = events.OrderBy(entry => entry.Sequence).ToList();

        // The status and the history are saved together, so they always agree; a record where they do not is refused.
        if (history.Count == 0 || history[^1].To != status || (status == MerchantRefundStatus.Succeeded) != (refundedAt is not null))
        {
            throw new InvalidOperationException($"Refund {refundId} is {status} but its history or refund time does not agree.");
        }

        refund._events.AddRange(history);
        return refund;
    }

    /// <summary>
    /// The merchant's reason is its own words, kept as evidence. It is plain text (line breaks and tabs allowed) and can never
    /// hold a card number: a run of 13 or more digits, with or without single spaces or hyphens between them, is refused, as
    /// the database refuses it too.
    /// </summary>
    private static string CheckReason(string reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
        {
            throw new GatewayRuleException("REASON_REQUIRED", $"Every refund needs a reason (at most {MaxReasonLength} characters).");
        }

        if (!MerchantText.IsPlainWithoutCardNumber(trimmed))
        {
            throw new GatewayRuleException("INVALID_REASON", "A refund reason is plain text and must not contain a card number.");
        }

        return trimmed;
    }
}
