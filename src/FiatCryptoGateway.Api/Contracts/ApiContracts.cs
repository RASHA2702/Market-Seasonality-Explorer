using System.Globalization;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Api.Contracts;

// Amounts and rates travel as strings so JSON clients (notably JavaScript) never lose precision.

public sealed record CreateQuoteRequest(string? SourceCurrency, decimal? SourceAmount, string? DestinationAsset);

/// <summary><c>DestinationAddress</c> is refused if sent: orders pay out to the merchant's active settlement wallet.</summary>
public sealed record CreateOrderRequest(Guid? QuoteId, string? CustomerId, string? DestinationAddress);

public sealed record SimulatePaymentRequest(decimal? Amount, int? LateByMinutes);

public sealed record SimulateConfirmationsRequest(int? Confirmations);

/// <summary>
/// Sandbox only: the customer's bank sends a bank transfer for an order. <c>Amount</c> is in rupees (the order's amount when left
/// out); <c>Network</c> is <c>Imps</c>, <c>Neft</c> or <c>Rtgs</c> (when left out, IMPS, or RTGS above what IMPS carries).
/// </summary>
public sealed record SimulateBankTransferRequest(decimal? Amount, string? Network);

/// <summary>
/// The money that was sent and what became of it. <c>Status</c> is <c>Paid</c>, <c>Arrived</c> (the payment is still being
/// completed), <c>BeingReturned</c>, <c>Returned</c> (with why in <c>ReturnReason</c>) or <c>OnItsWay</c>: the bank credits it
/// later, at <c>CreditedAt</c>, as NEFT does in batches, and the gateway takes it then.
/// </summary>
public sealed record SandboxBankTransferResponse(
    string AccountNumber, string Amount, string Network, DateTimeOffset CreditedAt, string Status, string? ReturnReason, OrderResponse Order);

public sealed record ReviewActionRequest(string? Reason, string? ReportReference);

public sealed record ErrorDetail(string Code, string Message);

public sealed record ErrorResponse(ErrorDetail Error);

public sealed record WebhookAcknowledgement(string Status);

public sealed record EnvironmentResponse(string Mode, bool RealFundsMovement, string FiatProvider, string LiquidityProvider, string Custodian);

public sealed record AssetResponse(string Id, string Kind, string Name, int Scale, string? NetworkFeeAsset)
{
    public static AssetResponse From(Asset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return new AssetResponse(asset.Id.ToString(), asset.Kind.ToString(), asset.Name, asset.Scale, asset.NetworkFeeAsset?.ToString());
    }
}

public sealed record PriceResponse(string Base, string Quote, string Rate, DateTimeOffset ObservedAt, DateTimeOffset AvailableAt, string Source)
{
    public static PriceResponse From(PriceObservation price)
    {
        ArgumentNullException.ThrowIfNull(price);
        return new PriceResponse(
            price.BaseAsset.ToString(), price.QuoteAsset.ToString(), Format.Rate(price.Rate), price.ObservedAt, price.AvailableAt, price.Source);
    }
}

public sealed record QuoteResponse(
    Guid QuoteId,
    string SourceCurrency,
    string SourceAmount,
    string ServiceFee,
    string Gst,
    string NetSourceAmount,
    string DestinationAsset,
    string GrossDestinationAmount,
    string NetworkFee,
    string DestinationAmount,
    string MarketRate,
    string CustomerRate,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<PriceResponse> PricePath)
{
    public static QuoteResponse From(Quote quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        return new QuoteResponse(
            quote.QuoteId,
            quote.SourceAmount.Asset.Id.ToString(),
            quote.SourceAmount.ToFixedString(),
            quote.ServiceFee.ToFixedString(),
            quote.Gst.ToFixedString(),
            quote.NetSourceAmount.ToFixedString(),
            quote.DestinationAmount.Asset.Id.ToString(),
            quote.GrossDestinationAmount.ToFixedString(),
            quote.NetworkFee.ToFixedString(),
            quote.DestinationAmount.ToFixedString(),
            Format.Rate(quote.MarketRate),
            Format.Rate(quote.CustomerRate),
            quote.CreatedAt,
            quote.ExpiresAt,
            [.. quote.PricePath.Select(PriceResponse.From)]);
    }
}

public sealed record OrderEventResponse(int Sequence, string? From, string To, DateTimeOffset OccurredAt, string Reason);

public sealed record OrderResponse(
    Guid OrderId,
    string Status,
    Guid QuoteId,
    string CustomerId,
    string DestinationAddress,
    string SourceCurrency,
    string SourceAmount,
    string DestinationAsset,
    string DestinationAmount,
    Uri? CheckoutUrl,
    DateTimeOffset PaymentDeadline,
    string? TransactionHash,
    int Confirmations,
    DateTimeOffset? SettlementDueAt,
    IReadOnlyList<OrderEventResponse> Events,
    SettlementSetOffResponse? SetOff = null)
{
    /// <summary>
    /// The merchant view hides compliance detail (see <see cref="MerchantView"/>); reviewers get the full view.
    /// <c>CheckoutUrl</c> is the gateway's hosted page the merchant sends its customer to. <c>SettlementDueAt</c> is when the
    /// merchant falls due to be paid, known once the crypto is bought (its payout schedule applied to the purchase time): the
    /// crypto is sent no earlier, and an order waiting for that time shows <c>CryptoPurchased</c> until then. Null before the
    /// purchase, and for an order bought before payout schedules existed. <c>SetOff</c> says what the merchant owed the gateway that
    /// was taken out of this settlement, and what was sent: null when nothing was taken, or before the merchant fell due.
    /// </summary>
    public static OrderResponse From(PaymentOrder order, CheckoutLinks links, bool fullDetail = false)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(links);
        IEnumerable<OrderEventResponse> events = fullDetail
            ? order.Events.Select(e => new OrderEventResponse(e.Sequence, e.From?.ToString(), e.To.ToString(), e.OccurredAt, e.Reason))
            : MerchantView.Events(order).Select(e => new OrderEventResponse(e.Sequence, e.From, e.To, e.OccurredAt, e.Reason));
        return new OrderResponse(
            order.OrderId,
            fullDetail ? order.Status.ToString() : MerchantView.Status(order.Status),
            order.Quote.QuoteId,
            order.CustomerId,
            order.DestinationAddress,
            order.Quote.SourceAmount.Asset.Id.ToString(),
            order.Quote.SourceAmount.ToFixedString(),
            order.Quote.DestinationAmount.Asset.Id.ToString(),
            order.Quote.DestinationAmount.ToFixedString(),
            links.Url(order.OrderId),
            order.PaymentDeadline,
            order.Transfer?.TransactionHash,
            order.Confirmations,
            order.SettlementDueAt,
            [.. events],
            order.SetOff is { TakesAnything: true } setOff
                ? new SettlementSetOffResponse(
                    setOff.Repaid.Asset.Id.ToString(), setOff.Repaid.ToFixedString(), setOff.Taken.ToFixedString(), order.AmountToSend.ToFixedString())
                : null);
    }
}

/// <summary>
/// What a merchant owed the gateway for refunds and card disputes that was taken out of one settlement, an order's or a payment
/// made in a stablecoin: the debt repaid (<c>OwedRepaid</c>, in <c>OwedCurrency</c>, the currency the customer paid or the
/// payment was priced in), the crypto kept back for it (<c>Taken</c>, in the settlement's own asset, at the payment's market rate)
/// and what was left to send (<c>AmountSent</c>; zero when all of it was taken, and the order or payment is then complete with
/// nothing sent).
/// </summary>
public sealed record SettlementSetOffResponse(string OwedCurrency, string OwedRepaid, string Taken, string AmountSent);

/// <summary>
/// A merchant's refund of all or part of a payment it has been paid for: the amount in the currency the customer paid
/// (<c>INR</c>), and why. The reason is kept with the refund.
/// </summary>
public sealed record CreateRefundRequest(decimal? Amount, string? Currency, string? Reason);

/// <summary>
/// A refund as its merchant sees it. <c>Status</c> is <c>Pending</c> until the payment network has returned the money, then
/// <c>Succeeded</c> with the time it did.
/// </summary>
public sealed record RefundResponse(
    Guid RefundId,
    Guid OrderId,
    string Status,
    string Amount,
    string Currency,
    string Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RefundedAt)
{
    public static RefundResponse From(MerchantRefund refund)
    {
        ArgumentNullException.ThrowIfNull(refund);
        return new RefundResponse(
            refund.RefundId,
            refund.OrderId,
            refund.Status.ToString(),
            refund.Amount.ToFixedString(),
            refund.Amount.Asset.Id.ToString(),
            refund.Reason,
            refund.CreatedAt,
            refund.RefundedAt);
    }
}

/// <summary>
/// Sandbox only: the simulated card network disputes the order's card payment. <c>Amount</c> is how much the customer's bank
/// disputes, in the currency the customer paid (<c>INR</c>): all the customer has not had back unless given. <c>Reason</c> is
/// <c>Fraud</c> unless given: also <c>NotReceived</c>, <c>NotAsDescribed</c>, <c>Duplicate</c>, <c>CreditNotProcessed</c> or
/// <c>Other</c>.
/// </summary>
public sealed record SimulateDisputeRequest(decimal? Amount, string? Reason);

/// <summary>The merchant's answer to a dispute: its evidence, in its own words, as plain text (at most 5,000 characters, and no card number).</summary>
public sealed record AnswerDisputeRequest(string? Text);

/// <summary>
/// Sandbox only: the simulated card network rules on a dispute. <c>Outcome</c> is <c>Won</c> (for the merchant, only once the
/// merchant has answered) or <c>Lost</c> (against it, whenever the dispute is still going).
/// </summary>
public sealed record DecideDisputeRequest(string? Outcome);

/// <summary>The evidence the merchant gave in answer to a dispute, and when.</summary>
public sealed record DisputeEvidenceResponse(string Text, DateTimeOffset SubmittedAt)
{
    public static DisputeEvidenceResponse? From(CardDisputeEvidence? evidence) => evidence is null ? null : new(evidence.Text, evidence.SubmittedAt);
}

/// <summary>
/// A card network's dispute of one of the merchant's payments. The network took <c>Amount</c> back from the gateway when it
/// opened the dispute (<c>OpenedAt</c>), and the merchant owes it until the dispute is <c>Won</c>. <c>RespondBy</c> is the
/// network's deadline for the merchant's answer; <c>NetworkCaseId</c> is the network's own reference for the dispute.
/// <c>Status</c> is <c>Open</c> until the merchant answers (then <c>UnderReview</c>) or accepts (then <c>Lost</c>), and
/// <c>Won</c> or <c>Lost</c> once the network has ruled; an <c>Open</c> dispute not answered by <c>RespondBy</c> is <c>Lost</c>.
/// <c>Cause</c> is why it last changed (<c>DISPUTE_OPENED</c>, <c>EVIDENCE_SUBMITTED</c>, <c>DISPUTE_ACCEPTED</c>,
/// <c>DEADLINE_PASSED</c>, <c>NETWORK_RULED_FOR_MERCHANT</c> or <c>NETWORK_RULED_AGAINST_MERCHANT</c>), the same as in the
/// notification sent for that change. <c>DecidedAt</c> is when the network ruled, if it has.
/// </summary>
public sealed record DisputeResponse(
    Guid DisputeId,
    Guid OrderId,
    string Status,
    string Amount,
    string Currency,
    string Reason,
    string NetworkCaseId,
    DateTimeOffset OpenedAt,
    DateTimeOffset RespondBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Cause,
    DisputeEvidenceResponse? Evidence,
    DateTimeOffset? DecidedAt)
{
    public static DisputeResponse From(CardDispute dispute)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        return new DisputeResponse(
            dispute.DisputeId,
            dispute.OrderId,
            dispute.Status.ToString(),
            dispute.Amount.ToFixedString(),
            dispute.Amount.Asset.Id.ToString(),
            dispute.Reason.ToString(),
            dispute.NetworkCaseId,
            dispute.OpenedAt,
            dispute.RespondBy,
            dispute.CreatedAt,
            dispute.UpdatedAt,
            dispute.Events[^1].Reason,
            DisputeEvidenceResponse.From(dispute.Evidence),
            dispute.DecidedAt);
    }
}

/// <summary>One merchant notification and how its delivery went (reviewer view).</summary>
public sealed record WebhookDeliveryResponse(
    Guid EventId,
    int OrderEventSequence,
    string Status,
    int Attempts,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? GaveUpAt,
    string? LastError)
{
    public static WebhookDeliveryResponse From(OutboxMessageStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var state = status.DeliveredAt is not null ? "Delivered" : status.DeadAt is not null ? "GaveUp" : "Pending";
        return new WebhookDeliveryResponse(
            status.MessageId, status.Sequence, state, status.Attempts, status.DeliveredAt, status.DeadAt, status.LastError);
    }
}

public sealed record ReconcileRequest(string? Day);

/// <summary>A reviewer's sign-in: username, password and the current 6-digit code from their authenticator app.</summary>
public sealed record ReviewerSignInRequest(string? Username, string? Password, string? Code);

public sealed record ReviewerResponse(string Username, string DisplayName);

/// <summary>
/// The session token to send as <c>Authorization: Bearer</c>, when the session ends at the latest, after how many idle
/// minutes it ends sooner, and the previous sign-in with the failed or refused attempts since, so a reviewer notices
/// someone else trying.
/// </summary>
public sealed record ReviewerSignInResponse(
    string Token,
    DateTimeOffset ExpiresAt,
    int IdleMinutes,
    ReviewerResponse Reviewer,
    DateTimeOffset? PreviousSignInAt,
    int FailedAttemptsSincePrevious);

/// <summary>A notification the gateway gave up delivering. <c>About</c> is <c>payment_order</c>, <c>crypto_payment</c>, <c>settlement_wallet</c> or <c>payout_destination</c>.</summary>
public sealed record FailedDeliveryResponse(
    Guid EventId,
    string Merchant,
    string About,
    Guid AboutId,
    string EventType,
    int Attempts,
    string? LastError,
    DateTimeOffset GaveUpAt)
{
    public static FailedDeliveryResponse From(FailedDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return new FailedDeliveryResponse(
            delivery.MessageId, delivery.ClientId, delivery.AggregateType, delivery.AggregateId, delivery.EventType, delivery.Attempts, delivery.LastError, delivery.GaveUpAt);
    }
}

public sealed record RegisterWalletRequest(string? Network, string? Address, string? Label);

public sealed record ReasonRequest(string? Reason);

/// <summary>A settlement wallet as its merchant sees it: a neutral status and no screening detail.</summary>
public sealed record SettlementWalletResponse(
    Guid WalletId,
    string Network,
    string Address,
    string? Label,
    string Status,
    DateTimeOffset RegisteredAt,
    DateTimeOffset UsableFrom)
{
    public static SettlementWalletResponse From(SettlementWallet wallet, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return new SettlementWalletResponse(
            wallet.WalletId, wallet.Network, wallet.Address, wallet.Label, SettlementWalletView.Status(wallet, now), wallet.RegisteredAt, wallet.UsableFrom);
    }
}

public sealed record SettlementWalletActionResponse(int Sequence, string Action, string Actor, string? Reason, DateTimeOffset OccurredAt);

/// <summary>A settlement wallet as a reviewer sees it, with its screening, what its merchant sees, and its history.</summary>
public sealed record ReviewSettlementWalletResponse(
    Guid WalletId,
    string Merchant,
    string Network,
    string Address,
    string? Label,
    string Status,
    string MerchantSees,
    string ScreeningRisk,
    string Screener,
    string? ScreeningReference,
    DateTimeOffset RegisteredAt,
    DateTimeOffset UsableFrom,
    DateTimeOffset? RetiredAt,
    IReadOnlyList<SettlementWalletActionResponse> History)
{
    public static ReviewSettlementWalletResponse From(SettlementWallet wallet, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return new ReviewSettlementWalletResponse(
            wallet.WalletId,
            wallet.ClientId,
            wallet.Network,
            wallet.Address,
            wallet.Label,
            wallet.Status.ToString(),
            SettlementWalletView.Status(wallet, now),
            wallet.Screening.Risk.ToString(),
            wallet.Screening.Screener,
            wallet.Screening.Reference,
            wallet.RegisteredAt,
            wallet.UsableFrom,
            wallet.RetiredAt,
            [.. wallet.History.Select(action => new SettlementWalletActionResponse(action.Sequence, action.Kind.ToString(), action.Actor, action.Reason, action.OccurredAt))]);
    }
}

/// <summary>A difference between a provider's report and the books. Amounts are null for the side that lacks the movement.</summary>
public sealed record DiscrepancyResponse(
    string Type,
    string Kind,
    string Reference,
    Guid? OrderId,
    string? ReportAmount,
    string? ReportAsset,
    string? LedgerAmount,
    string? LedgerAsset)
{
    public static DiscrepancyResponse From(Discrepancy discrepancy)
    {
        ArgumentNullException.ThrowIfNull(discrepancy);
        return new DiscrepancyResponse(
            discrepancy.Code,
            discrepancy.Kind,
            discrepancy.Reference,
            discrepancy.OrderId,
            discrepancy.ReportAmount?.ToFixedString(),
            discrepancy.ReportAmount?.Asset.Id.ToString(),
            discrepancy.LedgerAmount?.ToFixedString(),
            discrepancy.LedgerAmount?.Asset.Id.ToString());
    }
}

/// <summary>
/// One reconciliation run. <c>LedgerEntries</c> counts what the gateway recorded of that provider's movements that day: entries in
/// the books, or for the bank's statement the records of its transfers.
/// </summary>
public sealed record ReconciliationRunResponse(
    Guid RunId,
    string Provider,
    string Day,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    DateTimeOffset RanAt,
    int ReportLines,
    int LedgerEntries,
    int Matched,
    bool Clean,
    IReadOnlyList<DiscrepancyResponse> Discrepancies)
{
    public static ReconciliationRunResponse From(ReconciliationRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new ReconciliationRunResponse(
            run.RunId,
            run.Provider,
            run.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            run.WindowStart,
            run.WindowEnd,
            run.RanAt,
            run.ReportLines,
            run.LedgerEntries,
            run.Matched,
            run.Clean,
            [.. run.Discrepancies.Select(DiscrepancyResponse.From)]);
    }
}

public sealed record ComplianceDecisionResponse(string Outcome, IReadOnlyList<string> Reasons, string Screener, DateTimeOffset DecidedAt);

public sealed record ReviewActionResponse(
    int Sequence,
    string Action,
    string Reviewer,
    string Reason,
    string? ReportReference,
    DateTimeOffset OccurredAt);

/// <summary>A held order as the reviewer sees it, including the screening reasons merchants never see.</summary>
public sealed record ReviewQueueItemResponse(
    Guid OrderId,
    string Merchant,
    string CustomerId,
    string Status,
    string SourceCurrency,
    string SourceAmount,
    string PivotAmount,
    DateTimeOffset HeldSince,
    double WaitingHours,
    bool Overdue,
    IReadOnlyList<string> Reasons,
    string? ReportReference)
{
    public static ReviewQueueItemResponse From(Application.Compliance.ReviewQueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var order = item.Order;
        return new ReviewQueueItemResponse(
            order.OrderId,
            order.ClientId,
            order.CustomerId,
            order.Status.ToString(),
            order.Quote.SourceAmount.Asset.Id.ToString(),
            order.Quote.SourceAmount.ToFixedString(),
            order.Quote.PivotAmount.ToString(),
            item.HeldSince,
            Math.Round(item.Waiting.TotalHours, 1),
            item.Overdue,
            order.Compliance?.Reasons ?? [],
            order.ReportReference);
    }
}

public sealed record ReviewOrderResponse(
    OrderResponse Order,
    string Merchant,
    string? ReportReference,
    IReadOnlyList<ComplianceDecisionResponse> ComplianceHistory,
    IReadOnlyList<ReviewActionResponse> ReviewActions)
{
    public static ReviewOrderResponse From(PaymentOrder order, CheckoutLinks links)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new ReviewOrderResponse(
            OrderResponse.From(order, links, fullDetail: true),
            order.ClientId,
            order.ReportReference,
            [.. order.ComplianceHistory.Select(d => new ComplianceDecisionResponse(d.Outcome.ToString(), d.Reasons, d.Screener, d.DecidedAt))],
            [.. order.ReviewActions.Select(a => new ReviewActionResponse(a.Sequence, a.Kind.ToString(), a.Reviewer, a.Reason, a.ReportReference, a.OccurredAt))]);
    }
}

public sealed record LedgerLineResponse(string Account, string Asset, string Side, string Amount);

public sealed record LedgerEntryResponse(Guid EntryId, string Kind, Guid? OrderId, DateTimeOffset PostedAt, IReadOnlyList<LedgerLineResponse> Lines)
{
    public static LedgerEntryResponse From(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new LedgerEntryResponse(
            entry.EntryId,
            entry.Kind,
            entry.OrderId,
            entry.PostedAt,
            [.. entry.Lines.Select(line => new LedgerLineResponse(
                line.Account.Code, line.Account.Asset.ToString(), line.Side.ToString(), line.Amount.ToFixedString()))]);
    }
}

public sealed record BalanceResponse(string Account, string Asset, string DebitMinusCredit);

/// <summary>
/// The whole ledger's balances, whether they balance, and whether every line on a merchant's account belongs to a merchant's payment
/// (<c>merchantsAddUp</c>), so that what the merchants are owed and owe adds up to the ledger's own totals. <c>Wallets</c> says the same of
/// what people have in their wallets.
/// </summary>
public sealed record LedgerBalancesResponse(
    bool BalancedPerAsset,
    IReadOnlyList<BalanceResponse> Balances,
    bool MerchantsAddUp,
    IReadOnlyList<Guid> UnattributedEntries,
    WalletBooksResponse Wallets);

public sealed record BackupRunResponse(DateTimeOffset FinishedAt, bool Succeeded, string? File, long? Bytes, string? Detail)
{
    public static BackupRunResponse? From(BackupRun? run) =>
        run is null ? null : new BackupRunResponse(run.FinishedAt, run.Succeeded, run.File, run.Bytes, run.Detail);
}

/// <summary>
/// <c>State</c> is <c>Ok</c>, <c>Failed</c> (the latest attempt failed), <c>Stale</c> (none succeeded within
/// <c>MaxAgeHours</c>), <c>WaitingForFirst</c> or <c>NotSetUp</c> (no backup container).
/// </summary>
public sealed record BackupStatusResponse(
    string State,
    bool Watched,
    int MaxAgeHours,
    BackupRunResponse? LatestSuccess,
    BackupRunResponse? Latest,
    IReadOnlyList<BackupRunResponse> Recent);

public sealed record AlertProblemResponse(string Severity, string Text);

public sealed record AlertEmailResponse(DateTimeOffset SentAt, string Kind, int Problems, string Summary);

public sealed record AlertStatusResponse(
    bool EmailOn,
    int Recipients,
    int CheckIntervalMinutes,
    int ReviewWarnAfterHours,
    int DisputeDeadlineWarnHours,
    int RefundPendingAfterMinutes,
    int MerchantOwesAfterDays,
    IReadOnlyList<AlertProblemResponse> Open,
    IReadOnlyList<AlertEmailResponse> RecentEmails);

/// <summary>What the gateway reports about itself: backups, the problems the alert check sees now, and recent alert emails.</summary>
public sealed record SystemStatusResponse(DateTimeOffset CheckedAt, BackupStatusResponse Backups, AlertStatusResponse Alerts)
{
    public static SystemStatusResponse From(SystemStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new SystemStatusResponse(
            status.CheckedAt,
            new BackupStatusResponse(
                status.Backups.State.ToString(),
                status.Backups.Watched,
                status.Backups.MaxAgeHours,
                BackupRunResponse.From(status.Backups.LatestSuccess),
                BackupRunResponse.From(status.Backups.Latest),
                [.. status.Backups.Recent.Select(run => BackupRunResponse.From(run)!)]),
            new AlertStatusResponse(
                status.Alerts.EmailOn,
                status.Alerts.Recipients,
                status.Alerts.CheckIntervalMinutes,
                status.Alerts.ReviewWarnAfterHours,
                status.Alerts.DisputeDeadlineWarnHours,
                status.Alerts.RefundPendingAfterMinutes,
                status.Alerts.MerchantOwesAfterDays,
                [.. status.Alerts.Open.Select(problem => new AlertProblemResponse(problem.Severity.ToString(), problem.Text))],
                [.. status.Alerts.RecentEmails.Select(email => new AlertEmailResponse(email.SentAt, email.Kind.ToString(), email.Problems, email.Summary))]));
    }
}

internal static class Format
{
    /// <summary>Invariant culture, no trailing zeros.</summary>
    public static string Rate(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
