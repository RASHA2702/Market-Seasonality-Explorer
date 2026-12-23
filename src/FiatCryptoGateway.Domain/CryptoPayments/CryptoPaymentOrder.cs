using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Settlement;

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

    /// <summary>A merchant paid in rupees: the customer's stablecoin has been sold for rupees, and the payout has not started.</summary>
    Sold,

    /// <summary>A merchant paid in rupees: the payout has been sent over a payout network and not yet confirmed.</summary>
    PayoutInitiated,

    /// <summary>A merchant paid in rupees: the payout did not go through. It is tried again; the merchant is still owed the rupees.</summary>
    PayoutFailed,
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
/// The customer's stablecoin sold for rupees on an exchange. <see cref="Sold"/> is exactly what the customer paid;
/// <see cref="Proceeds"/> is what the exchange paid for it, at <see cref="Rate"/> (rupees per unit of the stablecoin).
/// </summary>
public sealed record CryptoSale(
    string Provider,
    string ExecutionId,
    Guid PaymentId,
    Money Sold,
    Money Proceeds,
    decimal Rate,
    DateTimeOffset ExecutedAt);

/// <summary>
/// A merchant's rupees sent to its bank account or UPI address over a payout network. <see cref="Reference"/> is the network's
/// own number for the payout (a UTR, for example); <see cref="DestinationLabel"/> names where it went in words that never
/// give a whole account number away. <see cref="CompletedAt"/> is set once the network confirms the payout.
/// </summary>
public sealed record RupeePayout(
    string Provider,
    string Reference,
    Guid PaymentId,
    PayoutRail Rail,
    Money Amount,
    Money NetworkFeePaid,
    string DestinationLabel,
    DateTimeOffset InitiatedAt,
    DateTimeOffset? CompletedAt);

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
        // A settlement taken whole for what the merchant owed the gateway leaves nothing to send: the payment is complete (RecordSetOff).
        [CryptoPaymentStatus.ReadyToSettle] = [CryptoPaymentStatus.SettlementSent, CryptoPaymentStatus.Completed, CryptoPaymentStatus.Sold, CryptoPaymentStatus.Failed],
        [CryptoPaymentStatus.SettlementSent] = [CryptoPaymentStatus.Completed, CryptoPaymentStatus.Failed],
        // A merchant paid in rupees: the stablecoin is sold, the payout is sent, and either confirmed or tried again.
        [CryptoPaymentStatus.Sold] = [CryptoPaymentStatus.PayoutInitiated, CryptoPaymentStatus.Failed],
        [CryptoPaymentStatus.PayoutInitiated] = [CryptoPaymentStatus.Completed, CryptoPaymentStatus.PayoutFailed],
        [CryptoPaymentStatus.PayoutFailed] = [CryptoPaymentStatus.PayoutInitiated, CryptoPaymentStatus.Failed],
        // Rejected crypto is frozen and reported first; it can only be released by a later, reasoned decision.
        [CryptoPaymentStatus.ComplianceRejected] = [CryptoPaymentStatus.Frozen],
        [CryptoPaymentStatus.Frozen] = [CryptoPaymentStatus.RefundPending],
        [CryptoPaymentStatus.RefundPending] = [CryptoPaymentStatus.Refunded],
    };

    private readonly List<CryptoPaymentEvent> _events = [];
    private readonly List<ComplianceDecision> _complianceHistory = [];
    private readonly List<ReviewAction> _reviewActions = [];
    private readonly List<RupeePayout> _payouts = [];

    private CryptoPaymentOrder(
        Guid paymentId,
        string clientId,
        string customerId,
        CryptoPaymentQuote quote,
        string merchantAddress,
        Guid? payoutDestinationId,
        DateTimeOffset createdAt)
    {
        PaymentId = paymentId;
        ClientId = clientId;
        CustomerId = customerId;
        Quote = quote;
        MerchantAddress = merchantAddress;
        PayoutDestinationId = payoutDestinationId;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid PaymentId { get; }

    public string ClientId { get; }

    public string CustomerId { get; }

    public CryptoPaymentQuote Quote { get; }

    /// <summary>The merchant's settlement wallet the stablecoin is sent to. Empty for a merchant paid in rupees.</summary>
    public string MerchantAddress { get; }

    /// <summary>The merchant's payout destination (bank account or UPI address) the rupees are sent to. Null for a merchant paid in a stablecoin.</summary>
    public Guid? PayoutDestinationId { get; private set; }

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

    /// <summary>
    /// When the merchant falls due to be paid in the stablecoin: the merchant's payout schedule applied to the moment the payment was
    /// first seen ready to settle. Set once and never changed. Null until then, and for a payment that is not settled in a stablecoin.
    /// </summary>
    public DateTimeOffset? SettlementDueAt { get; private set; }

    /// <summary>
    /// What the merchant owed the gateway that was taken out of this settlement (M4, fourth part). Decided once the merchant falls
    /// due to be paid and before the stablecoin is sent, and kept even when it takes nothing; <see cref="AmountToSend"/> is what is
    /// left. Null before that, for a payment sent before set-offs existed, and for a payment paid out in rupees.
    /// </summary>
    public SettlementSetOff? SetOff { get; private set; }

    /// <summary>What the merchant's wallet is sent: the settlement amount, less what was taken for what the merchant owed.</summary>
    public Money AmountToSend
    {
        get
        {
            var terms = Quote.Settlement as StablecoinTerms ?? throw new InvalidOperationException("This payment is not settled in a stablecoin.");
            return SetOff is null ? terms.Amount : terms.Amount.Subtract(SetOff.Taken);
        }
    }

    public CryptoRefund? Refund { get; private set; }

    /// <summary>The sale of the customer's stablecoin for rupees (a merchant paid in rupees).</summary>
    public CryptoSale? Sale { get; private set; }

    /// <summary>The latest payout of the merchant's rupees; every one sent is in <see cref="Payouts"/>.</summary>
    public RupeePayout? Payout => _payouts.Count == 0 ? null : _payouts[^1];

    /// <summary>Every payout sent for this payment, in order: the failed ones, then the latest (see <see cref="Payout"/>).</summary>
    public IReadOnlyList<RupeePayout> Payouts => _payouts.AsReadOnly();

    /// <summary>How many times the payout has been sent, counting the first.</summary>
    public int PayoutAttempts => _events.Count(step => step.To == CryptoPaymentStatus.PayoutInitiated);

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
        DateTimeOffset now,
        Guid? payoutDestinationId = null)
    {
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);

        // Where the merchant is paid follows from how: a wallet for a stablecoin, a payout destination for rupees, never both.
        switch (quote.Settlement)
        {
            case StablecoinTerms:
                ArgumentException.ThrowIfNullOrWhiteSpace(merchantAddress);
                if (payoutDestinationId is not null)
                {
                    throw new ArgumentException("A merchant paid in a stablecoin has no payout destination.", nameof(payoutDestinationId));
                }

                break;
            case RupeeTerms:
                if (payoutDestinationId is null || payoutDestinationId == Guid.Empty)
                {
                    throw new ArgumentException("A merchant paid in rupees needs a payout destination.", nameof(payoutDestinationId));
                }

                if (!string.IsNullOrEmpty(merchantAddress))
                {
                    throw new ArgumentException("A merchant paid in rupees has no settlement wallet.", nameof(merchantAddress));
                }

                break;
            default:
                throw new NotSupportedException("Payments settled this way cannot be created yet.");
        }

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

        var payment = new CryptoPaymentOrder(paymentId, clientId, customerId, quote, merchantAddress, payoutDestinationId, now);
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

    /// <summary>
    /// Fixes when the merchant falls due to be paid, which is never before <paramref name="now"/>. It is done once, when the payment
    /// is first seen ready to settle, and what the merchant's schedule says later does not move it.
    /// </summary>
    public void ScheduleSettlement(DateTimeOffset dueAt, DateTimeOffset now)
    {
        EnsureStatus(CryptoPaymentStatus.ReadyToSettle);
        if (Quote.Settlement is not StablecoinTerms)
        {
            throw new InvalidOperationException("This payment is not settled in a stablecoin.");
        }

        if (SettlementDueAt is not null)
        {
            throw new GatewayRuleException("PAYMENT_STATE_CONFLICT", "The time the merchant falls due to be paid is already fixed.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(dueAt, now);
        SettlementDueAt = dueAt;
        UpdatedAt = now;
    }

    /// <summary>True once the merchant has fallen due to be paid. A payment whose time is not fixed yet is not due.</summary>
    public bool IsSettlementDue(DateTimeOffset now) => SettlementDueAt is { } due && due <= now;

    /// <summary>
    /// Records what the merchant owed that is taken out of this settlement, once the merchant falls due to be paid and before
    /// anything is sent. The debt is in the currency the payment was priced in and the stablecoin taken is the settlement's own,
    /// never more than the merchant would be sent. When it takes all of that, nothing is left to send and the payment is complete.
    /// </summary>
    public void RecordSetOff(SettlementSetOff setOff, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(setOff);
        EnsureStatus(CryptoPaymentStatus.ReadyToSettle);
        var terms = Quote.Settlement as StablecoinTerms ?? throw new InvalidOperationException("This payment is not settled in a stablecoin.");
        if (!IsSettlementDue(now))
        {
            throw new GatewayRuleException("SETTLEMENT_NOT_DUE", "The merchant is not due to be paid yet.");
        }

        if (SetOff is not null)
        {
            throw new GatewayRuleException("SET_OFF_ALREADY_RECORDED", "What the merchant owed has already been taken out of this settlement.");
        }

        if (setOff.Repaid.Asset != Quote.Price.Asset || setOff.Repaid.IsNegative)
        {
            throw new GatewayRuleException("SET_OFF_MISMATCH", $"A set-off repays an amount in {Quote.Price.Asset.Id}, the currency the payment was priced in.");
        }

        if (setOff.Taken.Asset != terms.Amount.Asset || setOff.Taken.IsNegative || setOff.Taken.Amount > terms.Amount.Amount)
        {
            throw new GatewayRuleException(
                "SET_OFF_MISMATCH", $"A set-off takes an amount of {terms.Amount.Asset.Id}, no more than the merchant would be sent.");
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

        MoveTo(CryptoPaymentStatus.Completed, now, "SETTLED_BY_SET_OFF");
    }

    /// <summary>
    /// Records the transfer that paid the merchant. It must be exactly the settlement amount, to the merchant's wallet, and it is
    /// not made before the merchant falls due to be paid.
    /// </summary>
    public void RecordSettlementTransfer(CryptoTransfer transfer, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        EnsureSamePayment(transfer.OrderId);
        EnsureStatus(CryptoPaymentStatus.ReadyToSettle);

        if (Quote.Settlement is not StablecoinTerms)
        {
            throw new InvalidOperationException("This payment is not settled in a stablecoin.");
        }

        if (!IsSettlementDue(now))
        {
            throw new GatewayRuleException("SETTLEMENT_NOT_DUE", "The merchant is not due to be paid yet.");
        }

        if (transfer.Amount != AmountToSend || !string.Equals(transfer.DestinationAddress, MerchantAddress, StringComparison.Ordinal))
        {
            throw new GatewayRuleException(
                "TRANSFER_MISMATCH", "The transfer does not match the settlement amount (less any set-off) and the merchant's wallet.");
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

    /// <summary>
    /// Records that the customer's stablecoin was sold for rupees. It must be the whole amount the customer paid, sold for the
    /// currency the merchant is paid in. What the merchant is owed does not depend on the price the exchange gave: it was fixed in
    /// the quote.
    /// </summary>
    public void RecordSale(CryptoSale sale, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sale);
        EnsureSamePayment(sale.PaymentId);
        EnsureStatus(CryptoPaymentStatus.ReadyToSettle);
        var terms = Quote.Settlement as RupeeTerms ?? throw new InvalidOperationException("This payment is not settled in rupees.");
        ArgumentException.ThrowIfNullOrWhiteSpace(sale.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(sale.ExecutionId);

        if (sale.Sold != Quote.PayAmount || sale.Proceeds.Asset != terms.Amount.Asset || !sale.Proceeds.IsPositive || sale.Rate <= 0)
        {
            throw new GatewayRuleException("SALE_MISMATCH", "The sale must be of everything the customer paid, for the currency the merchant is paid in.");
        }

        Sale = sale;
        MoveTo(CryptoPaymentStatus.Sold, now, "CRYPTO_SOLD");
    }

    /// <summary>
    /// Records that the merchant's rupees were sent over a payout network: the first time after the sale, or again after a failure.
    /// It must be exactly what the merchant is owed, over the network chosen in the quote.
    /// </summary>
    public void RecordPayoutInitiated(RupeePayout payout, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payout);
        EnsureSamePayment(payout.PaymentId);
        EnsureStatus(CryptoPaymentStatus.Sold, CryptoPaymentStatus.PayoutFailed);
        var terms = Quote.Settlement as RupeeTerms ?? throw new InvalidOperationException("This payment is not settled in rupees.");
        ArgumentException.ThrowIfNullOrWhiteSpace(payout.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(payout.Reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(payout.DestinationLabel);

        if (payout.Amount != terms.Amount || payout.Rail != terms.Rail || payout.NetworkFeePaid.Asset != terms.Amount.Asset || payout.NetworkFeePaid.IsNegative)
        {
            throw new GatewayRuleException("PAYOUT_MISMATCH", "The payout must be exactly what the merchant is owed, over the network chosen in the quote.");
        }

        var retry = Status == CryptoPaymentStatus.PayoutFailed;
        _payouts.Add(payout with { CompletedAt = null });
        MoveTo(CryptoPaymentStatus.PayoutInitiated, now, retry ? "PAYOUT_RETRIED" : "PAYOUT_INITIATED");
    }

    /// <summary>
    /// Records a payout that turned out to be on its way to another account than the one it was just sent to: the network had taken the
    /// same attempt before, and its answer was lost. It is recorded like any other payout. <paramref name="destination"/> is the
    /// merchant's account it goes to, and becomes the payment's own, so that a payout sent again follows it. One the merchant has
    /// withdrawn since does not: a withdrawn account is never paid into.
    /// </summary>
    public void RecordPayoutFound(RupeePayout payout, PayoutDestination destination, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(destination);
        RecordPayoutInitiated(payout, now);
        if (destination.Status == PayoutDestinationStatus.Approved)
        {
            PayoutDestinationId = destination.DestinationId;
        }
    }

    /// <summary>
    /// The payout network confirms that the merchant has the rupees. The payment is complete. <paramref name="completedAt"/> is when the
    /// network says the payout went through, kept with the payout so it matches the network's own report; without it, or when it is
    /// later than <paramref name="now"/> (the network's clock is ahead of ours), the payout is taken to have gone through now.
    /// </summary>
    public void RecordPayoutCompleted(string reference, DateTimeOffset now, DateTimeOffset? completedAt = null)
    {
        EnsureStatus(CryptoPaymentStatus.PayoutInitiated);
        if (Payout is null || !string.Equals(Payout.Reference, reference, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("PAYOUT_MISMATCH", "The confirmation is for a different payout.");
        }

        if (completedAt < Payout.InitiatedAt)
        {
            throw new GatewayRuleException("PAYOUT_MISMATCH", "A payout cannot have gone through before it was sent.");
        }

        _payouts[^1] = Payout with { CompletedAt = completedAt is { } reported && reported < now ? reported : now };
        MoveTo(CryptoPaymentStatus.Completed, now, "PAYOUT_COMPLETED");
    }

    /// <summary>
    /// The payout did not go through. <paramref name="reason"/> says why, in words a merchant may see (the merchant is told it). The
    /// merchant is still owed the rupees.
    /// </summary>
    public void RecordPayoutFailed(string reason, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        EnsureStatus(CryptoPaymentStatus.PayoutInitiated);
        MoveTo(CryptoPaymentStatus.PayoutFailed, now, reason);
    }

    /// <summary>
    /// A person's decision on a payout that waits for one, recorded with who decided and why: send it again to the same
    /// destination after a failure (<see cref="ReviewActionKind.RetryPayout"/>), or send it to another of the merchant's
    /// destinations (<see cref="ReviewActionKind.RedirectPayout"/>, after a failure or while the payment waits, sold, because its
    /// destination was withdrawn). The new destination must be the merchant's and of the kind the quoted network pays into; the
    /// service checks that before calling this. The payout itself is sent by the service first, and recorded together with this
    /// decision only once the network has taken it.
    /// </summary>
    public void ReviewPayout(ReviewActionKind kind, string reviewer, string reason, Guid? destinationId, DateTimeOffset now)
    {
        EnsurePayoutReviewable(kind, reviewer, reason, destinationId);
        if (kind == ReviewActionKind.RedirectPayout)
        {
            PayoutDestinationId = destinationId;
        }

        _reviewActions.Add(new ReviewAction(_reviewActions.Count + 1, kind, reviewer, reason, null, now));
        UpdatedAt = now;
    }

    /// <summary>
    /// Checks, without changing anything, that a person may decide <paramref name="kind"/> on this payment's payout now: checked before
    /// anything is sent, so a decision that is not allowed never moves money.
    /// </summary>
    public void EnsurePayoutReviewable(ReviewActionKind kind, string reviewer, string reason, Guid? destinationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 2000)
        {
            throw new GatewayRuleException("REASON_REQUIRED", "Every review action needs a reason (at most 2,000 characters).");
        }

        if (Quote.Settlement is not RupeeTerms)
        {
            throw new GatewayRuleException("PAYMENT_STATE_CONFLICT", "Only a payment paid out in rupees has a payout for a person to decide on.");
        }

        switch (kind)
        {
            case ReviewActionKind.RetryPayout:
                EnsureStatus(CryptoPaymentStatus.PayoutFailed);
                if (destinationId is not null)
                {
                    throw new ArgumentException("A payout sent again goes where it went before.", nameof(destinationId));
                }

                break;
            case ReviewActionKind.RedirectPayout:
                EnsureStatus(CryptoPaymentStatus.Sold, CryptoPaymentStatus.PayoutFailed);
                if (destinationId is not { } target || target == Guid.Empty)
                {
                    throw new ArgumentException("A payout is redirected to a destination.", nameof(destinationId));
                }

                if (target == PayoutDestinationId)
                {
                    throw new GatewayRuleException("SAME_PAYOUT_DESTINATION", "The payout already goes to that destination; send it again instead.");
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a decision on a payout.");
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
        // Once part of the settlement has gone to what the merchant owed, the books have repaid that debt: the payment can only be
        // sent the rest, never written off as failed with the set-off left standing.
        if (SetOff is { TakesAnything: true })
        {
            throw new GatewayRuleException("SET_OFF_RECORDED", "Part of this settlement already repaid what the merchant owed; send the rest.");
        }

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
        int version,
        SettlementSetOff? setOff,
        Guid? payoutDestinationId = null,
        CryptoSale? sale = null,
        IEnumerable<RupeePayout>? payouts = null,
        DateTimeOffset? settlementDueAt = null)
    {
        var payment = new CryptoPaymentOrder(paymentId, clientId, customerId, quote, merchantAddress, payoutDestinationId, createdAt)
        {
            UpdatedAt = updatedAt,
            DepositProvider = depositProvider,
            DepositAddress = depositAddress,
            Deposit = deposit,
            SettlementTransfer = settlementTransfer,
            SettlementConfirmations = settlementConfirmations,
            SettlementDueAt = settlementDueAt,
            SetOff = setOff,
            Refund = refund,
            Sale = sale,
            Version = version,
        };
        payment._complianceHistory.AddRange(complianceHistory);
        payment._reviewActions.AddRange(reviewActions.OrderBy(action => action.Sequence));
        payment._events.AddRange(events.OrderBy(step => step.Sequence));
        payment._payouts.AddRange(payouts ?? []);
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
