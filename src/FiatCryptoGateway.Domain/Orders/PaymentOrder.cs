using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Domain.Orders;

public enum OrderStatus
{
    AwaitingFiatPayment,
    FiatReceived,
    ComplianceReview,
    ReadyToSettle,
    CryptoPurchased,
    CryptoSent,
    Completed,
    Expired,
    ComplianceRejected,
    Frozen,
    RefundPending,
    Refunded,
    Failed,
}

public sealed record OrderEvent(int Sequence, OrderStatus? From, OrderStatus To, DateTimeOffset OccurredAt, string Reason);

public sealed record FiatPaymentConfirmation(
    string Provider,
    string ProviderPaymentId,
    Guid OrderId,
    Money Amount,
    DateTimeOffset CapturedAt);

public sealed record LiquidityExecution(
    string Provider,
    string ExecutionId,
    Guid OrderId,
    Money FiatSpent,
    Money CryptoReceived,
    DateTimeOffset ExecutedAt);

public sealed record CryptoTransfer(
    string Provider,
    string TransactionHash,
    Guid OrderId,
    Money Amount,
    string DestinationAddress,
    Money NetworkFeePaid,
    DateTimeOffset BroadcastAt);

public sealed record FiatRefund(string Provider, string RefundId, Guid OrderId, Money Amount, DateTimeOffset RefundedAt);

public enum ReviewActionKind
{
    Approve,
    Reject,
    FreezeAndReport,
    ReleaseForRefund,

    /// <summary>A payment in crypto paid out in rupees: send a payout that failed once more, to the same destination.</summary>
    RetryPayout,

    /// <summary>A payment in crypto paid out in rupees: send its payout to another of the merchant's destinations of the same kind.</summary>
    RedirectPayout,

    /// <summary>
    /// An order held by the risk rules alone (every reason <c>RISK_</c>): the customer's money goes back and the merchant is not
    /// settled, without the freeze and report a compliance rejection needs.
    /// </summary>
    RefundRiskHold,
}

/// <summary>One reviewer action, kept forever: who did what, when, and why.</summary>
public sealed record ReviewAction(
    int Sequence,
    ReviewActionKind Kind,
    string Reviewer,
    string Reason,
    string? ReportReference,
    DateTimeOffset OccurredAt);

/// <summary>
/// An on-ramp order: the customer pays fiat and receives crypto. Every change goes through an explicit,
/// recorded transition; anything not in <see cref="AllowedTransitions"/> is refused.
/// Crypto is bought only after fiat is captured and compliance approves, and sent only after it is bought.
/// </summary>
public sealed class PaymentOrder
{
    private static readonly Dictionary<OrderStatus, OrderStatus[]> AllowedTransitions = new()
    {
        [OrderStatus.AwaitingFiatPayment] = [OrderStatus.FiatReceived, OrderStatus.RefundPending, OrderStatus.Expired],
        [OrderStatus.FiatReceived] = [OrderStatus.ReadyToSettle, OrderStatus.ComplianceReview, OrderStatus.ComplianceRejected],
        // A payment held by the risk rules alone may also be refunded at once (RefundRiskHold).
        [OrderStatus.ComplianceReview] = [OrderStatus.ReadyToSettle, OrderStatus.ComplianceRejected, OrderStatus.RefundPending],
        [OrderStatus.ReadyToSettle] = [OrderStatus.CryptoPurchased, OrderStatus.Failed],
        // A settlement taken whole for what the merchant owed the gateway leaves nothing to send: the order is complete (RecordSetOff).
        [OrderStatus.CryptoPurchased] = [OrderStatus.CryptoSent, OrderStatus.Completed, OrderStatus.Failed],
        [OrderStatus.CryptoSent] = [OrderStatus.Completed, OrderStatus.Failed],
        [OrderStatus.Expired] = [OrderStatus.RefundPending],
        // Rejected money is frozen and reported first; it can only be released by a later, reasoned decision.
        [OrderStatus.ComplianceRejected] = [OrderStatus.Frozen],
        [OrderStatus.Frozen] = [OrderStatus.RefundPending],
        [OrderStatus.RefundPending] = [OrderStatus.Refunded],
    };

    private readonly List<OrderEvent> _events = [];
    private readonly List<ComplianceDecision> _complianceHistory = [];
    private readonly List<ReviewAction> _reviewActions = [];

    private PaymentOrder(
        Guid orderId,
        string clientId,
        string customerId,
        Quote quote,
        string destinationAddress,
        DateTimeOffset createdAt,
        DateTimeOffset paymentDeadline)
    {
        OrderId = orderId;
        ClientId = clientId;
        CustomerId = customerId;
        Quote = quote;
        DestinationAddress = destinationAddress;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
        PaymentDeadline = paymentDeadline;
    }

    public Guid OrderId { get; }

    public string ClientId { get; }

    public string CustomerId { get; }

    public Quote Quote { get; }

    public string DestinationAddress { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The locked price is honoured only for payments captured by this time.</summary>
    public DateTimeOffset PaymentDeadline { get; }

    public OrderStatus Status { get; private set; }

    public string? FiatSessionId { get; private set; }

    public Uri? CheckoutUrl { get; private set; }

    public FiatPaymentConfirmation? FiatPayment { get; private set; }

    /// <summary>The latest compliance decision; <see cref="ComplianceHistory"/> keeps every one.</summary>
    public ComplianceDecision? Compliance => _complianceHistory.Count == 0 ? null : _complianceHistory[^1];

    public IReadOnlyList<ComplianceDecision> ComplianceHistory => _complianceHistory.AsReadOnly();

    public IReadOnlyList<ReviewAction> ReviewActions => _reviewActions.AsReadOnly();

    /// <summary>The reference of the report filed when the order's money was frozen, if any.</summary>
    public string? ReportReference =>
        _reviewActions.LastOrDefault(action => action.Kind == ReviewActionKind.FreezeAndReport)?.ReportReference;

    public LiquidityExecution? Purchase { get; private set; }

    public CryptoTransfer? Transfer { get; private set; }

    /// <summary>
    /// When the merchant falls due to be paid, set once when the crypto is bought (its payout schedule applied to the purchase
    /// time). The crypto is sent no earlier. Null for an order bought before payout schedules existed, which is paid at once.
    /// </summary>
    public DateTimeOffset? SettlementDueAt { get; private set; }

    /// <summary>
    /// What the merchant owed the gateway that was taken out of this settlement (M4, fourth part). Decided once the merchant falls
    /// due to be paid and before the crypto is sent, and kept even when it takes nothing; <see cref="AmountToSend"/> is what is
    /// left. Null before that, and for an order sent before set-offs existed.
    /// </summary>
    public SettlementSetOff? SetOff { get; private set; }

    /// <summary>What the merchant's wallet is sent: the quoted amount, less what was taken for what the merchant owed.</summary>
    public Money AmountToSend => SetOff is null ? Quote.DestinationAmount : Quote.DestinationAmount.Subtract(SetOff.Taken);

    public FiatRefund? Refund { get; private set; }

    public int Confirmations { get; private set; }

    public IReadOnlyList<OrderEvent> Events => _events.AsReadOnly();

    /// <summary>Persistence version, used by database stores to detect concurrent updates.</summary>
    public int Version { get; internal set; }

    public static bool IsAllowedTransition(OrderStatus from, OrderStatus to) =>
        AllowedTransitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static PaymentOrder Create(
        Guid orderId,
        string clientId,
        string customerId,
        Quote quote,
        string destinationAddress,
        DateTimeOffset now,
        TimeSpan paymentWindow)
    {
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationAddress);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(paymentWindow, TimeSpan.Zero);

        if (orderId == Guid.Empty)
        {
            throw new ArgumentException("An order ID is required.", nameof(orderId));
        }

        if (!string.Equals(quote.ClientId, clientId, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("QUOTE_NOT_FOUND", "The quote does not exist.");
        }

        if (quote.IsExpiredAt(now))
        {
            throw new GatewayRuleException("QUOTE_EXPIRED", "The quote has expired; request a new one.");
        }

        var order = new PaymentOrder(orderId, clientId, customerId, quote, destinationAddress, now, now + paymentWindow);
        order.Append(null, OrderStatus.AwaitingFiatPayment, now, "ORDER_CREATED");
        return order;
    }

    /// <summary>Keeps the screening done before payment in the order's audit history. No state change.</summary>
    public void RecordPrePaymentScreening(ComplianceDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        EnsureSameOrder(decision.OrderId);
        EnsureStatus(OrderStatus.AwaitingFiatPayment);
        _complianceHistory.Add(decision);
    }

    public void AttachPaymentSession(string sessionId, Uri checkoutUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(checkoutUrl);
        if (FiatSessionId is not null)
        {
            throw new InvalidOperationException("A payment session is already attached.");
        }

        FiatSessionId = sessionId;
        CheckoutUrl = checkoutUrl;
    }

    /// <summary>
    /// Records captured fiat. A payment after the deadline, or for a different amount or currency, is
    /// not converted: the order moves to refund instead, because the locked price no longer applies.
    /// </summary>
    public void RecordFiatPayment(FiatPaymentConfirmation payment, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        EnsureSameOrder(payment.OrderId);
        EnsureStatus(OrderStatus.AwaitingFiatPayment, OrderStatus.Expired);
        FiatPayment = payment;

        if (Status == OrderStatus.Expired || payment.CapturedAt > PaymentDeadline)
        {
            MoveTo(OrderStatus.RefundPending, now, "PAYMENT_AFTER_DEADLINE");
        }
        else if (payment.Amount != Quote.SourceAmount)
        {
            MoveTo(OrderStatus.RefundPending, now, "PAYMENT_AMOUNT_MISMATCH");
        }
        else
        {
            MoveTo(OrderStatus.FiatReceived, now, "FIAT_CAPTURED");
        }
    }

    public void ApplyCompliance(ComplianceDecision decision, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(decision);
        EnsureSameOrder(decision.OrderId);
        EnsureStatus(OrderStatus.FiatReceived, OrderStatus.ComplianceReview);
        _complianceHistory.Add(decision);

        switch (decision.Outcome)
        {
            case ComplianceOutcome.Approved:
                MoveTo(OrderStatus.ReadyToSettle, now, "COMPLIANCE_APPROVED");
                break;
            case ComplianceOutcome.Rejected:
                MoveTo(OrderStatus.ComplianceRejected, now, "COMPLIANCE_REJECTED");
                break;
            default:
                if (Status != OrderStatus.ComplianceReview)
                {
                    MoveTo(OrderStatus.ComplianceReview, now, "COMPLIANCE_REVIEW_REQUIRED");
                }

                break;
        }
    }

    /// <summary>
    /// Records that the crypto was bought. <paramref name="settlementDueAt"/> is when the merchant falls due to be paid; left out,
    /// the merchant is paid at once.
    /// </summary>
    public void RecordPurchase(LiquidityExecution execution, DateTimeOffset now, DateTimeOffset? settlementDueAt = null)
    {
        ArgumentNullException.ThrowIfNull(execution);
        EnsureSameOrder(execution.OrderId);
        EnsureStatus(OrderStatus.ReadyToSettle);
        if (settlementDueAt is { } due && due < now)
        {
            throw new ArgumentOutOfRangeException(nameof(settlementDueAt), due, "The merchant cannot fall due to be paid before the crypto is bought.");
        }

        if (execution.FiatSpent != Quote.NetSourceAmount)
        {
            throw new GatewayRuleException("EXECUTION_MISMATCH", "The liquidity provider spent a different fiat amount than quoted.");
        }

        if (execution.CryptoReceived.Asset != Quote.DestinationAmount.Asset || !execution.CryptoReceived.IsPositive)
        {
            throw new GatewayRuleException("EXECUTION_MISMATCH", "The liquidity provider delivered the wrong asset.");
        }

        Purchase = execution;
        SettlementDueAt = settlementDueAt;
        MoveTo(OrderStatus.CryptoPurchased, now, "CRYPTO_PURCHASED");
    }

    /// <summary>Whether the merchant has fallen due to be paid: the crypto may be sent now.</summary>
    public bool IsSettlementDue(DateTimeOffset now) => SettlementDueAt is not { } due || due <= now;

    /// <summary>
    /// Records what the merchant owed that is taken out of this settlement, once it falls due and before anything is sent. The
    /// debt is in the currency the customer paid and the crypto taken in the settlement's own asset, never more than the merchant
    /// would be sent. When it takes all of that, nothing is left to send and the order is complete.
    /// </summary>
    public void RecordSetOff(SettlementSetOff setOff, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(setOff);
        EnsureStatus(OrderStatus.CryptoPurchased);
        if (!IsSettlementDue(now))
        {
            throw new GatewayRuleException("SETTLEMENT_NOT_DUE", "The merchant is not due to be paid yet.");
        }

        if (SetOff is not null)
        {
            throw new GatewayRuleException("SET_OFF_ALREADY_RECORDED", "What the merchant owed has already been taken out of this settlement.");
        }

        if (setOff.Repaid.Asset != Quote.SourceAmount.Asset || setOff.Repaid.IsNegative)
        {
            throw new GatewayRuleException("SET_OFF_MISMATCH", $"A set-off repays an amount in {Quote.SourceAmount.Asset.Id}, the currency the customer paid.");
        }

        if (setOff.Taken.Asset != Quote.DestinationAmount.Asset || setOff.Taken.IsNegative || setOff.Taken.Amount > Quote.DestinationAmount.Amount)
        {
            throw new GatewayRuleException(
                "SET_OFF_MISMATCH", $"A set-off takes an amount of {Quote.DestinationAmount.Asset.Id}, no more than the merchant would be sent.");
        }

        if (setOff.Taken.IsPositive != setOff.Repaid.IsPositive)
        {
            throw new GatewayRuleException("SET_OFF_MISMATCH", "A set-off either takes crypto and repays a debt, or does neither.");
        }

        if (setOff.Rate != Quote.MarketRate)
        {
            throw new GatewayRuleException("SET_OFF_MISMATCH", "A set-off uses the payment's own market rate.");
        }

        SetOff = setOff;
        if (AmountToSend.IsPositive)
        {
            UpdatedAt = now;
            return;
        }

        MoveTo(OrderStatus.Completed, now, "SETTLED_BY_SET_OFF");
    }

    public void RecordTransfer(CryptoTransfer transfer, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        EnsureSameOrder(transfer.OrderId);
        EnsureStatus(OrderStatus.CryptoPurchased);
        if (!IsSettlementDue(now))
        {
            throw new GatewayRuleException("SETTLEMENT_NOT_DUE", "The merchant is not due to be paid yet.");
        }

        if (transfer.Amount != AmountToSend ||
            !string.Equals(transfer.DestinationAddress, DestinationAddress, StringComparison.Ordinal))
        {
            throw new GatewayRuleException(
                "TRANSFER_MISMATCH", "The transfer does not match the quoted amount (less any set-off) and destination.");
        }

        if (transfer.NetworkFeePaid.Asset.Id != Quote.DestinationAmount.Asset.NetworkFeeAsset)
        {
            throw new GatewayRuleException("TRANSFER_MISMATCH", "The network fee must be paid in the network's fee asset.");
        }

        Transfer = transfer;
        MoveTo(OrderStatus.CryptoSent, now, "CRYPTO_BROADCAST");
    }

    public void RecordConfirmations(string transactionHash, int confirmations, int requiredConfirmations, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(confirmations);
        ArgumentOutOfRangeException.ThrowIfLessThan(requiredConfirmations, 1);
        EnsureStatus(OrderStatus.CryptoSent);

        if (Transfer is null || !string.Equals(Transfer.TransactionHash, transactionHash, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("TRANSACTION_MISMATCH", "The confirmation is for a different transaction.");
        }

        Confirmations = Math.Max(Confirmations, confirmations);
        if (Confirmations >= requiredConfirmations)
        {
            MoveTo(OrderStatus.Completed, now, "CHAIN_CONFIRMED");
        }
    }

    /// <summary>Returns true when the order expired because its payment window elapsed without payment.</summary>
    public bool ExpireIfOverdue(DateTimeOffset now)
    {
        if (Status != OrderStatus.AwaitingFiatPayment || now <= PaymentDeadline)
        {
            return false;
        }

        MoveTo(OrderStatus.Expired, now, "PAYMENT_WINDOW_ELAPSED");
        return true;
    }

    /// <summary>
    /// A person's decision on a held order. Every action needs a reason and is kept in
    /// <see cref="ReviewActions"/>:
    /// approve or reject an order in review; freeze and report a rejected order's money (with the
    /// report's reference); release frozen money for refund once that is allowed; or refund at once
    /// an order the risk rules alone held, which the compliance screening found nothing against.
    /// </summary>
    public void Review(ReviewActionKind kind, string reviewer, string reason, string? reportReference, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 2000)
        {
            throw new GatewayRuleException("REASON_REQUIRED", "Every review action needs a reason (at most 2,000 characters).");
        }

        switch (kind)
        {
            case ReviewActionKind.Approve or ReviewActionKind.Reject:
                EnsureStatus(OrderStatus.ComplianceReview);
                ApplyCompliance(
                    new ComplianceDecision(
                        OrderId,
                        kind == ReviewActionKind.Approve ? ComplianceOutcome.Approved : ComplianceOutcome.Rejected,
                        [kind == ReviewActionKind.Approve ? "REVIEWER_APPROVED" : "REVIEWER_REJECTED"],
                        $"reviewer:{reviewer}",
                        now),
                    now);
                break;
            case ReviewActionKind.FreezeAndReport:
                if (string.IsNullOrWhiteSpace(reportReference))
                {
                    throw new GatewayRuleException("REPORT_REFERENCE_REQUIRED", "Freezing money requires the reference of the report filed.");
                }

                EnsureStatus(OrderStatus.ComplianceRejected);
                MoveTo(OrderStatus.Frozen, now, "FROZEN_AND_REPORTED");
                break;
            case ReviewActionKind.ReleaseForRefund:
                EnsureStatus(OrderStatus.Frozen);
                MoveTo(OrderStatus.RefundPending, now, "RELEASED_FOR_REFUND");
                break;
            case ReviewActionKind.RefundRiskHold:
                EnsureStatus(OrderStatus.ComplianceReview);
                if (Compliance is not { Reasons.Count: > 0 } held || !held.Reasons.All(Payments.RiskHoldReasons.IsRiskReason))
                {
                    throw new GatewayRuleException(
                        "REFUND_NOT_ALLOWED",
                        "Only a payment held by the risk rules alone is refunded this way. One the compliance screening held is rejected, then frozen and reported.");
                }

                MoveTo(OrderStatus.RefundPending, now, "REFUNDED_AFTER_RISK_REVIEW");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        _reviewActions.Add(new ReviewAction(
            _reviewActions.Count + 1,
            kind,
            reviewer,
            reason,
            kind == ReviewActionKind.FreezeAndReport ? reportReference : null,
            now));
    }

    public void RecordRefund(FiatRefund refund, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(refund);
        EnsureSameOrder(refund.OrderId);
        EnsureStatus(OrderStatus.RefundPending);

        if (FiatPayment is null || refund.Amount != FiatPayment.Amount)
        {
            throw new GatewayRuleException("REFUND_MISMATCH", "A refund must return exactly what was paid.");
        }

        Refund = refund;
        MoveTo(OrderStatus.Refunded, now, "FIAT_REFUNDED");
    }

    public void MarkFailed(string reason, DateTimeOffset now)
    {
        // Once part of the settlement has gone to what the merchant owed, the books have repaid that debt: the order can only be sent
        // the rest, never written off as failed with the set-off left standing.
        if (SetOff is { TakesAnything: true })
        {
            throw new GatewayRuleException("SET_OFF_RECORDED", "Part of this settlement already repaid what the merchant owed; send the rest.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        MoveTo(OrderStatus.Failed, now, reason);
    }

    /// <summary>Rebuilds a stored order exactly as it was saved. For persistence adapters only.</summary>
    internal static PaymentOrder Restore(
        Guid orderId,
        string clientId,
        string customerId,
        Quote quote,
        string destinationAddress,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        DateTimeOffset paymentDeadline,
        string? fiatSessionId,
        Uri? checkoutUrl,
        FiatPaymentConfirmation? fiatPayment,
        LiquidityExecution? purchase,
        CryptoTransfer? transfer,
        FiatRefund? refund,
        DateTimeOffset? settlementDueAt,
        int confirmations,
        IEnumerable<ComplianceDecision> complianceHistory,
        IEnumerable<ReviewAction> reviewActions,
        IEnumerable<OrderEvent> events,
        int version,
        SettlementSetOff? setOff)
    {
        var order = new PaymentOrder(orderId, clientId, customerId, quote, destinationAddress, createdAt, paymentDeadline)
        {
            UpdatedAt = updatedAt,
            FiatSessionId = fiatSessionId,
            CheckoutUrl = checkoutUrl,
            FiatPayment = fiatPayment,
            Purchase = purchase,
            Transfer = transfer,
            Refund = refund,
            SettlementDueAt = settlementDueAt,
            SetOff = setOff,
            Confirmations = confirmations,
            Version = version,
        };
        order._complianceHistory.AddRange(complianceHistory);
        order._reviewActions.AddRange(reviewActions.OrderBy(action => action.Sequence));
        order._events.AddRange(events.OrderBy(e => e.Sequence));
        if (order._events.Count == 0)
        {
            throw new InvalidOperationException($"Stored order {orderId} has no history.");
        }

        order.Status = order._events[^1].To;
        return order;
    }

    private void MoveTo(OrderStatus next, DateTimeOffset now, string reason)
    {
        if (!IsAllowedTransition(Status, next))
        {
            throw new GatewayRuleException("INVALID_ORDER_TRANSITION", $"An order cannot move from {Status} to {next}.");
        }

        Append(Status, next, now, reason);
    }

    private void Append(OrderStatus? from, OrderStatus to, DateTimeOffset now, string reason)
    {
        _events.Add(new OrderEvent(_events.Count + 1, from, to, now, reason));
        Status = to;
        UpdatedAt = now;
    }

    private void EnsureSameOrder(Guid orderId)
    {
        if (orderId != OrderId)
        {
            throw new GatewayRuleException("ORDER_MISMATCH", "The event belongs to a different order.");
        }
    }

    private void EnsureStatus(params ReadOnlySpan<OrderStatus> expected)
    {
        foreach (var status in expected)
        {
            if (status == Status)
            {
                return;
            }
        }

        throw new GatewayRuleException("ORDER_STATE_CONFLICT", $"The order is {Status}; this action is not possible now.");
    }
}
