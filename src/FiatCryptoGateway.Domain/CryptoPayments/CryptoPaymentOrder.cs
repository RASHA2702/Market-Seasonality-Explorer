using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Domain.CryptoPayments;

public enum CryptoPaymentStatus
{
    AwaitingDeposit,
    Confirming,
    Received,
    ComplianceReview,
    ReadyToSettle,
    SettlementSent,
    Completed,
    Expired,
    ComplianceRejected,
    Frozen,
    RefundPending,
    Refunded,
    Failed,
}

public sealed record CryptoPaymentEvent(int Sequence, CryptoPaymentStatus? From, CryptoPaymentStatus To, DateTimeOffset OccurredAt, string Reason);

/// <summary>
/// The transfer that decides a payment: the first one seen at the payment's deposit address. <see cref="SeenAt"/> is when the
/// network first showed it (not when the gateway noticed); <see cref="Confirmations"/> counts blocks on top of it.
/// </summary>
public sealed record CryptoDeposit(
    string TransactionHash,
    string FromAddress,
    Money Amount,
    DateTimeOffset SeenAt,
    int Confirmations,
    DateTimeOffset? ConfirmedAt);

/// <summary>
/// Crypto sent back to the paying wallet. <see cref="Amount"/> is what the payer receives; <see cref="FeeKept"/> is what the
/// gateway kept from the deposit to recover the network fee, so <c>Amount + FeeKept</c> is exactly the deposit.
/// <see cref="NetworkFeePaid"/> is what the network charged, in the network's own asset.
/// </summary>
public sealed record CryptoRefund(
    string Provider,
    string TransactionHash,
    Guid PaymentId,
    Money Amount,
    Money FeeKept,
    string ToAddress,
    Money NetworkFeePaid,
    DateTimeOffset RefundedAt);

/// <summary>
/// A payment the customer makes in crypto: the merchant asked for a rupee price, the customer sends the equivalent amount of a
/// stablecoin to a deposit address, and the merchant is paid as the quote's terms say. Every change goes through an explicit,
/// recorded transition; anything not in the allowed list is refused. The deposit decides the payment: the first transfer seen
/// is judged once it is confirmed, and one of the wrong amount or seen too late is refunded, not settled.
/// </summary>
public sealed class CryptoPaymentOrder
{
    private static readonly Dictionary<CryptoPaymentStatus, CryptoPaymentStatus[]> AllowedTransitions = new()
    {
        [CryptoPaymentStatus.AwaitingDeposit] = [CryptoPaymentStatus.Confirming, CryptoPaymentStatus.Expired],
        [CryptoPaymentStatus.Confirming] = [CryptoPaymentStatus.Received, CryptoPaymentStatus.RefundPending],
        // A deposit that turns up after the payment expired is still looked at: it will be refunded unless it was seen in time.
        [CryptoPaymentStatus.Expired] = [CryptoPaymentStatus.Confirming],
        [CryptoPaymentStatus.Received] = [CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.ComplianceReview, CryptoPaymentStatus.ComplianceRejected],
        [CryptoPaymentStatus.ComplianceReview] = [CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.ComplianceRejected],
        [CryptoPaymentStatus.ReadyToSettle] = [CryptoPaymentStatus.SettlementSent, CryptoPaymentStatus.Failed],
        [CryptoPaymentStatus.SettlementSent] = [CryptoPaymentStatus.Completed, CryptoPaymentStatus.Failed],
        // Rejected crypto is frozen and reported first; it can only be released by a later, reasoned decision.
        [CryptoPaymentStatus.ComplianceRejected] = [CryptoPaymentStatus.Frozen],
        [CryptoPaymentStatus.Frozen] = [CryptoPaymentStatus.RefundPending],
        [CryptoPaymentStatus.RefundPending] = [CryptoPaymentStatus.Refunded],
    };

    private readonly List<CryptoPaymentEvent> _events = [];
    private readonly List<ComplianceDecision> _complianceHistory = [];
    private readonly List<ReviewAction> _reviewActions = [];

    private CryptoPaymentOrder(
        Guid paymentId,
        string clientId,
        string customerId,
        CryptoPaymentQuote quote,
        string merchantAddress,
        DateTimeOffset createdAt)
    {
        PaymentId = paymentId;
        ClientId = clientId;
        CustomerId = customerId;
        Quote = quote;
        MerchantAddress = merchantAddress;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid PaymentId { get; }

    public string ClientId { get; }

    public string CustomerId { get; }

    public CryptoPaymentQuote Quote { get; }

    /// <summary>The merchant's settlement wallet the stablecoin is sent to.</summary>
    public string MerchantAddress { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The locked amount is honoured only for a deposit seen by this time.</summary>
    public DateTimeOffset PayBy => Quote.PayBy;

    public CryptoPaymentStatus Status { get; private set; }

    /// <summary>The partner that allocated the deposit address (it holds the keys; the gateway never does).</summary>
    public string? DepositProvider { get; private set; }

    public string? DepositAddress { get; private set; }

    public CryptoDeposit? Deposit { get; private set; }

    /// <summary>The latest compliance decision; <see cref="ComplianceHistory"/> keeps every one.</summary>
    public ComplianceDecision? Compliance => _complianceHistory.Count == 0 ? null : _complianceHistory[^1];

    public IReadOnlyList<ComplianceDecision> ComplianceHistory => _complianceHistory.AsReadOnly();

    public IReadOnlyList<ReviewAction> ReviewActions => _reviewActions.AsReadOnly();

    /// <summary>The reference of the report filed when the payment's crypto was frozen, if any.</summary>
    public string? ReportReference =>
        _reviewActions.LastOrDefault(action => action.Kind == ReviewActionKind.FreezeAndReport)?.ReportReference;

    /// <summary>The transfer that paid the merchant. Its <c>OrderId</c> is this payment's ID.</summary>
    public CryptoTransfer? SettlementTransfer { get; private set; }

    public int SettlementConfirmations { get; private set; }

    public CryptoRefund? Refund { get; private set; }

    public IReadOnlyList<CryptoPaymentEvent> Events => _events.AsReadOnly();

    /// <summary>Persistence version, used by database stores to detect concurrent updates.</summary>
    public int Version { get; internal set; }

    public static bool IsAllowedTransition(CryptoPaymentStatus from, CryptoPaymentStatus to) =>
        AllowedTransitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static CryptoPaymentOrder Create(
        Guid paymentId,
        string clientId,
        string customerId,
        CryptoPaymentQuote quote,
        string merchantAddress,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(merchantAddress);

        if (paymentId == Guid.Empty)
        {
            throw new ArgumentException("A payment ID is required.", nameof(paymentId));
        }

        if (!string.Equals(quote.ClientId, clientId, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("QUOTE_NOT_FOUND", "The quote does not exist.");
        }

        if (quote.IsExpiredAt(now))
        {
            throw new GatewayRuleException("QUOTE_EXPIRED", "The quote has expired; request a new one.");
        }

        var payment = new CryptoPaymentOrder(paymentId, clientId, customerId, quote, merchantAddress, now);
        payment.Append(null, CryptoPaymentStatus.AwaitingDeposit, now, "PAYMENT_CREATED");
        return payment;
    }

    /// <summary>Keeps the screening done before any deposit in the payment's audit history. No state change.</summary>
    public void RecordPrePaymentScreening(ComplianceDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        EnsureSamePayment(decision.OrderId);
        EnsureStatus(CryptoPaymentStatus.AwaitingDeposit);
        _complianceHistory.Add(decision);
    }

    public void AttachDepositAddress(string provider, string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (DepositAddress is not null)
        {
            throw new InvalidOperationException("A deposit address is already attached.");
        }

        DepositProvider = provider;
        DepositAddress = address;
    }

    /// <summary>
    /// Records the first transfer seen at the deposit address. It is judged once it is confirmed; until then the payment is
    /// confirming. A transfer that turns up after the payment expired is recorded too, so it can be refunded. Because the
    /// payment leaves the awaiting states here, a second transfer is refused: the first one decides the payment.
    /// </summary>
    public void RecordDeposit(CryptoDeposit deposit, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        EnsureStatus(CryptoPaymentStatus.AwaitingDeposit, CryptoPaymentStatus.Expired);

        if (deposit.Amount.Asset != Quote.PayAmount.Asset || !deposit.Amount.IsPositive)
        {
            throw new GatewayRuleException("DEPOSIT_ASSET_MISMATCH", "The deposit is not an amount of the asset the payment is in.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(deposit.TransactionHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(deposit.FromAddress);
        Deposit = deposit with { ConfirmedAt = null };
        MoveTo(CryptoPaymentStatus.Confirming, now, "DEPOSIT_SEEN");
    }

    /// <summary>
    /// Records how deep the deposit is buried. Once it has <paramref name="requiredConfirmations"/> it is judged: the exact
    /// amount, seen in time, is received; any other is refunded.
    /// </summary>
    public void RecordConfirmations(string transactionHash, int confirmations, int requiredConfirmations, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(confirmations);
        ArgumentOutOfRangeException.ThrowIfLessThan(requiredConfirmations, 1);
        EnsureStatus(CryptoPaymentStatus.Confirming);

        if (Deposit is null || !string.Equals(Deposit.TransactionHash, transactionHash, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("TRANSACTION_MISMATCH", "The confirmation is for a different transaction.");
        }

        var depth = Math.Max(Deposit.Confirmations, confirmations);
        if (depth < requiredConfirmations)
        {
            Deposit = Deposit with { Confirmations = depth };
            UpdatedAt = now;
            return;
        }

        Deposit = Deposit with { Confirmations = depth, ConfirmedAt = now };
        if (Deposit.Amount != Quote.PayAmount)
        {
            MoveTo(CryptoPaymentStatus.RefundPending, now, "DEPOSIT_AMOUNT_MISMATCH");
        }
        else if (Deposit.SeenAt > PayBy)
        {
            MoveTo(CryptoPaymentStatus.RefundPending, now, "DEPOSIT_AFTER_DEADLINE");
        }
        else
        {
            MoveTo(CryptoPaymentStatus.Received, now, "DEPOSIT_CONFIRMED");
        }
    }

    public void ApplyCompliance(ComplianceDecision decision, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(decision);
        EnsureSamePayment(decision.OrderId);
        EnsureStatus(CryptoPaymentStatus.Received, CryptoPaymentStatus.ComplianceReview);
        _complianceHistory.Add(decision);

        switch (decision.Outcome)
        {
            case ComplianceOutcome.Approved:
                MoveTo(CryptoPaymentStatus.ReadyToSettle, now, "COMPLIANCE_APPROVED");
                break;
            case ComplianceOutcome.Rejected:
                MoveTo(CryptoPaymentStatus.ComplianceRejected, now, "COMPLIANCE_REJECTED");
                break;
            default:
                if (Status != CryptoPaymentStatus.ComplianceReview)
                {
                    MoveTo(CryptoPaymentStatus.ComplianceReview, now, "COMPLIANCE_REVIEW_REQUIRED");
                }

                break;
        }
    }

    /// <summary>Records the transfer that paid the merchant. It must be exactly the settlement amount, to the merchant's wallet.</summary>
    public void RecordSettlementTransfer(CryptoTransfer transfer, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        EnsureSamePayment(transfer.OrderId);
        EnsureStatus(CryptoPaymentStatus.ReadyToSettle);

        var terms = Quote.Settlement as StablecoinTerms ?? throw new InvalidOperationException("This payment is not settled in a stablecoin.");
        if (transfer.Amount != terms.Amount || !string.Equals(transfer.DestinationAddress, MerchantAddress, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("TRANSFER_MISMATCH", "The transfer does not match the settlement amount and the merchant's wallet.");
        }

        if (transfer.NetworkFeePaid.Asset.Id != Quote.PayAmount.Asset.NetworkFeeAsset)
        {
            throw new GatewayRuleException("TRANSFER_MISMATCH", "The network fee must be paid in the network's fee asset.");
        }

        SettlementTransfer = transfer;
        MoveTo(CryptoPaymentStatus.SettlementSent, now, "SETTLEMENT_BROADCAST");
    }

    public void RecordSettlementConfirmations(string transactionHash, int confirmations, int requiredConfirmations, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(confirmations);
        ArgumentOutOfRangeException.ThrowIfLessThan(requiredConfirmations, 1);
        EnsureStatus(CryptoPaymentStatus.SettlementSent);

        if (SettlementTransfer is null || !string.Equals(SettlementTransfer.TransactionHash, transactionHash, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("TRANSACTION_MISMATCH", "The confirmation is for a different transaction.");
        }

        SettlementConfirmations = Math.Max(SettlementConfirmations, confirmations);
        UpdatedAt = now;
        if (SettlementConfirmations >= requiredConfirmations)
        {
            MoveTo(CryptoPaymentStatus.Completed, now, "SETTLEMENT_CONFIRMED");
        }
    }

    /// <summary>Returns true when the payment expired because nothing was seen at the deposit address in time.</summary>
    public bool ExpireIfOverdue(DateTimeOffset now)
    {
        if (Status != CryptoPaymentStatus.AwaitingDeposit || now <= PayBy)
        {
            return false;
        }

        MoveTo(CryptoPaymentStatus.Expired, now, "PAYMENT_WINDOW_ELAPSED");
        return true;
    }

    /// <summary>
    /// A person's decision on a held payment. Every action needs a reason and is kept in <see cref="ReviewActions"/>: approve
    /// or reject a payment in review; freeze and report a rejected payment's crypto (with the report's reference); or
    /// release frozen crypto for refund once that is allowed.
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
                EnsureStatus(CryptoPaymentStatus.ComplianceReview);
                ApplyCompliance(
                    new ComplianceDecision(
                        PaymentId,
                        kind == ReviewActionKind.Approve ? ComplianceOutcome.Approved : ComplianceOutcome.Rejected,
                        [kind == ReviewActionKind.Approve ? "REVIEWER_APPROVED" : "REVIEWER_REJECTED"],
                        $"reviewer:{reviewer}",
                        now),
                    now);
                break;
            case ReviewActionKind.FreezeAndReport:
                if (string.IsNullOrWhiteSpace(reportReference))
                {
                    throw new GatewayRuleException("REPORT_REFERENCE_REQUIRED", "Freezing crypto requires the reference of the report filed.");
                }

                EnsureStatus(CryptoPaymentStatus.ComplianceRejected);
                MoveTo(CryptoPaymentStatus.Frozen, now, "FROZEN_AND_REPORTED");
                break;
            case ReviewActionKind.ReleaseForRefund:
                EnsureStatus(CryptoPaymentStatus.Frozen);
                MoveTo(CryptoPaymentStatus.RefundPending, now, "RELEASED_FOR_REFUND");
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

    /// <summary>Records the refund to the paying wallet. It must give back the deposit exactly, less the fee kept for the network.</summary>
    public void RecordRefund(CryptoRefund refund, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(refund);
        EnsureSamePayment(refund.PaymentId);
        EnsureStatus(CryptoPaymentStatus.RefundPending);

        if (Deposit is null ||
            !string.Equals(refund.ToAddress, Deposit.FromAddress, StringComparison.Ordinal) ||
            refund.Amount.Asset != Deposit.Amount.Asset ||
            refund.FeeKept.Asset != Deposit.Amount.Asset ||
            !refund.Amount.IsPositive ||
            refund.FeeKept.IsNegative ||
            refund.Amount.Add(refund.FeeKept) != Deposit.Amount)
        {
            throw new GatewayRuleException("REFUND_MISMATCH", "A refund must go to the paying wallet and give back the deposit, less only the fee kept for the network.");
        }

        Refund = refund;
        MoveTo(CryptoPaymentStatus.Refunded, now, "CRYPTO_REFUNDED");
    }

    public void MarkFailed(string reason, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        MoveTo(CryptoPaymentStatus.Failed, now, reason);
    }

    /// <summary>Rebuilds a stored payment exactly as it was saved. For persistence adapters only.</summary>
    internal static CryptoPaymentOrder Restore(
        Guid paymentId,
        string clientId,
        string customerId,
        CryptoPaymentQuote quote,
        string merchantAddress,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        string? depositProvider,
        string? depositAddress,
        CryptoDeposit? deposit,
        CryptoTransfer? settlementTransfer,
        int settlementConfirmations,
        CryptoRefund? refund,
        IEnumerable<ComplianceDecision> complianceHistory,
        IEnumerable<ReviewAction> reviewActions,
        IEnumerable<CryptoPaymentEvent> events,
        int version)
    {
        var payment = new CryptoPaymentOrder(paymentId, clientId, customerId, quote, merchantAddress, createdAt)
        {
            UpdatedAt = updatedAt,
            DepositProvider = depositProvider,
            DepositAddress = depositAddress,
            Deposit = deposit,
            SettlementTransfer = settlementTransfer,
            SettlementConfirmations = settlementConfirmations,
            Refund = refund,
            Version = version,
        };
        payment._complianceHistory.AddRange(complianceHistory);
        payment._reviewActions.AddRange(reviewActions.OrderBy(action => action.Sequence));
        payment._events.AddRange(events.OrderBy(step => step.Sequence));
        if (payment._events.Count == 0)
        {
            throw new InvalidOperationException($"Stored payment {paymentId} has no history.");
        }

        payment.Status = payment._events[^1].To;
        return payment;
    }

    private void MoveTo(CryptoPaymentStatus next, DateTimeOffset now, string reason)
    {
        if (!IsAllowedTransition(Status, next))
        {
            throw new GatewayRuleException("INVALID_PAYMENT_TRANSITION", $"A crypto payment cannot move from {Status} to {next}.");
        }

        Append(Status, next, now, reason);
    }

    private void Append(CryptoPaymentStatus? from, CryptoPaymentStatus to, DateTimeOffset now, string reason)
    {
        _events.Add(new CryptoPaymentEvent(_events.Count + 1, from, to, now, reason));
        Status = to;
        UpdatedAt = now;
    }

    private void EnsureSamePayment(Guid paymentId)
    {
        if (paymentId != PaymentId)
        {
            throw new GatewayRuleException("PAYMENT_MISMATCH", "The event belongs to a different payment.");
        }
    }

    private void EnsureStatus(params ReadOnlySpan<CryptoPaymentStatus> expected)
    {
        foreach (var status in expected)
        {
            if (status == Status)
            {
                return;
            }
        }

        throw new GatewayRuleException("PAYMENT_STATE_CONFLICT", $"The payment is {Status}; this action is not possible now.");
    }
}
