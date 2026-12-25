using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>A payment in crypto that waits for a person, and for how long. <see cref="Overdue"/> is past the review time limit.</summary>
public sealed record CryptoReviewQueueItem(CryptoPaymentOrder Payment, DateTimeOffset HeldSince, TimeSpan Waiting, bool Overdue);

/// <summary>
/// A payout of rupees that the gateway will not send by itself, and why (<see cref="CryptoPayoutProblems"/>): the payment's own
/// destination (<see cref="Destination"/>, in any state) and the merchant's destination of that kind in use now
/// (<see cref="MerchantsCurrent"/>, if there is one), which a person can redirect the payout to.
/// </summary>
public sealed record CryptoPayoutQueueItem(
    CryptoPaymentOrder Payment,
    string Problem,
    DateTimeOffset WaitingSince,
    TimeSpan Waiting,
    PayoutDestination? Destination,
    PayoutDestination? MerchantsCurrent);

/// <summary>Why a payout waits for a person.</summary>
public static class CryptoPayoutProblems
{
    /// <summary>The bank account or UPI address the payment is paid into is no longer approved: the merchant or a reviewer withdrew it.</summary>
    public const string DestinationWithdrawn = "DESTINATION_WITHDRAWN";

    /// <summary>The payout failed and the gateway will not send it again by itself: the bank sent it back, a limit, or no attempts left.</summary>
    public const string RetriesStopped = "RETRIES_STOPPED";
}

/// <summary>
/// The compliance officer's work list and decisions on payments in crypto, the same as for orders. Held payments are those
/// waiting for a person (<see cref="CryptoPaymentStatus.ComplianceReview"/>) and rejected ones whose crypto must be frozen and
/// reported (<see cref="CryptoPaymentStatus.ComplianceRejected"/>); frozen ones wait for a person to release them for refund.
/// Every decision is recorded on the payment with who made it and why, and saved atomically with the state change under the
/// payment's lock, so a decision never races the sweep that moves the same payment on.
/// </summary>
public sealed partial class CryptoPaymentReviewService(
    ICryptoPaymentStore payments,
    IOrderLocks locks,
    CryptoPaymentService service,
    PayoutDestinationService destinations,
    IOptions<ComplianceOptions> options,
    IOptions<RupeeSettlementOptions> rupeeSettlement,
    TimeProvider time,
    ILogger<CryptoPaymentReviewService> logger)
{
    private static readonly CryptoPaymentStatus[] HeldStatuses = [CryptoPaymentStatus.ComplianceReview, CryptoPaymentStatus.ComplianceRejected];
    private static readonly CryptoPaymentStatus[] PayoutStatuses = [CryptoPaymentStatus.Sold, CryptoPaymentStatus.PayoutFailed];

    /// <summary>Held payments, longest-waiting first, flagged when they exceed the review time limit.</summary>
    public async Task<IReadOnlyList<CryptoReviewQueueItem>> GetQueueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var limit = TimeSpan.FromHours(options.Value.ReviewSlaHours);
        var items = new List<CryptoReviewQueueItem>();
        foreach (var paymentId in await payments.FindByStatusAsync(HeldStatuses, cancellationToken))
        {
            if (await payments.FindAsync(paymentId, cancellationToken) is not { } payment || !HeldStatuses.Contains(payment.Status))
            {
                continue;
            }

            var heldSince = payment.Events[^1].OccurredAt;
            items.Add(new CryptoReviewQueueItem(payment, heldSince, now - heldSince, now - heldSince > limit));
        }

        return items.OrderBy(item => item.HeldSince).ToList().AsReadOnly();
    }

    /// <summary>
    /// Frozen payments, frozen longest ago first. Their crypto waits for a person to release it for refund once that is
    /// allowed; there is no time limit on that, so none is flagged overdue.
    /// </summary>
    public async Task<IReadOnlyList<CryptoReviewQueueItem>> GetFrozenAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var items = new List<CryptoReviewQueueItem>();
        foreach (var paymentId in await payments.FindByStatusAsync([CryptoPaymentStatus.Frozen], cancellationToken))
        {
            if (await payments.FindAsync(paymentId, cancellationToken) is { Status: CryptoPaymentStatus.Frozen } payment)
            {
                var frozenSince = payment.Events[^1].OccurredAt;
                items.Add(new CryptoReviewQueueItem(payment, frozenSince, now - frozenSince, Overdue: false));
            }
        }

        return items.OrderBy(item => item.HeldSince).ToList().AsReadOnly();
    }

    public async Task<CryptoPaymentOrder> GetPaymentAsync(Guid paymentId, CancellationToken cancellationToken) =>
        await payments.FindAsync(paymentId, cancellationToken)
            ?? throw new ResourceNotFoundException("PAYMENT_NOT_FOUND", "The payment does not exist.");

    public async Task<CryptoPaymentOrder> ReviewAsync(
        Guid paymentId,
        ReviewActionKind kind,
        string reviewer,
        string reason,
        string? reportReference,
        CancellationToken cancellationToken)
    {
        await using (await locks.AcquireAsync(paymentId, cancellationToken))
        {
            var payment = await GetPaymentAsync(paymentId, cancellationToken);
            payment.Review(kind, reviewer, reason, reportReference, time.GetUtcNow());
            await payments.SaveAsync(payment, [], cancellationToken);
        }

        // An approval lets the merchant be paid; a release lets the refund go out.
        return await service.ProcessAsync(paymentId, cancellationToken);
    }

    /// <summary>
    /// Payouts of rupees that the gateway will not send by itself, longest-waiting first: their destination was withdrawn, or they
    /// failed in a way that waiting does not mend (the bank sent the payout back, a limit) or ran out of attempts. A person sends them
    /// again (<see cref="RetryPayoutAsync"/>) or to the merchant's current destination (<see cref="RedirectPayoutAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<CryptoPayoutQueueItem>> GetPayoutQueueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var maximumAttempts = rupeeSettlement.Value.MaximumPayoutAttempts;
        var items = new List<CryptoPayoutQueueItem>();
        foreach (var paymentId in await payments.FindByStatusAsync(PayoutStatuses, cancellationToken))
        {
            if (await payments.FindAsync(paymentId, cancellationToken) is not { } payment || !PayoutStatuses.Contains(payment.Status) ||
                payment.Quote.Settlement is not RupeeTerms terms || payment.PayoutDestinationId is not { } destinationId)
            {
                continue;
            }

            var destination = await destinations.FindAsync(payment.ClientId, destinationId, cancellationToken);
            var problem = destination?.Status != PayoutDestinationStatus.Approved ? CryptoPayoutProblems.DestinationWithdrawn
                : payment.Status == CryptoPaymentStatus.PayoutFailed &&
                  (!PayoutFailureReasons.IsWorthRetrying(payment.Events[^1].Reason) || payment.PayoutAttempts >= maximumAttempts)
                    ? CryptoPayoutProblems.RetriesStopped
                    : null;
            if (problem is null)
            {
                continue;
            }

            var current = await destinations.CurrentAsync(payment.ClientId, terms.Rail.DestinationKind(), cancellationToken);
            var since = payment.Events[^1].OccurredAt;
            items.Add(new CryptoPayoutQueueItem(payment, problem, since, now - since, destination, current));
        }

        return items.OrderBy(item => item.WaitingSince).ToList().AsReadOnly();
    }

    /// <summary>A person sends a failed payout once more, to the same destination, now: for example once the merchant has mended its account.</summary>
    public Task<CryptoPaymentOrder> RetryPayoutAsync(Guid paymentId, string reviewer, string reason, CancellationToken cancellationToken) =>
        DecidePayoutAsync(paymentId, ReviewActionKind.RetryPayout, reviewer, reason, cancellationToken);

    /// <summary>
    /// A person sends the payout to the merchant's destination of the same kind in use now (a bank account for IMPS, NEFT and RTGS, a
    /// UPI address for UPI): after the bank sent it back, or when the payment's own destination was withdrawn.
    /// </summary>
    public Task<CryptoPaymentOrder> RedirectPayoutAsync(Guid paymentId, string reviewer, string reason, CancellationToken cancellationToken) =>
        DecidePayoutAsync(paymentId, ReviewActionKind.RedirectPayout, reviewer, reason, cancellationToken);

    /// <summary>
    /// Under the payment's lock: checks the decision is allowed, sends the payout, and only once the network has taken it records the
    /// decision and the payout in one save. When the network does not answer, nothing is recorded and the person is told to try again:
    /// it may have taken the payout all the same, and the next send finds it. Until then only the log says who decided what, also when
    /// the person left before the answer. When the network turns out to have taken a payout for another account, that payout is
    /// recorded, and the decision is refused, because it was not carried out.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any failure of the payout network leaves nothing recorded and must reach the person as 'try again', not as an error of their request.")]
    private async Task<CryptoPaymentOrder> DecidePayoutAsync(
        Guid paymentId, ReviewActionKind kind, string reviewer, string reason, CancellationToken cancellationToken)
    {
        await using (await locks.AcquireAsync(paymentId, cancellationToken))
        {
            var payment = await GetPaymentAsync(paymentId, cancellationToken);
            Guid? target = kind == ReviewActionKind.RedirectPayout ? await CurrentDestinationAsync(payment, cancellationToken) : null;
            payment.EnsurePayoutReviewable(kind, reviewer, reason, target);
            var destinationId = target ?? payment.PayoutDestinationId!.Value;

            SentPayout? sent;
            try
            {
                sent = await service.SendPayoutForReviewerAsync(payment, destinationId, cancellationToken);
            }
            catch (Exception exception) when (exception is not GatewayRuleException)
            {
                LogPayoutNotConfirmed(logger, exception, reviewer, kind, paymentId, payment.PayoutAttempts + 1, destinationId);
                if (exception.IsCancellationBy(cancellationToken))
                {
                    throw;                                                              // the person has left, and nobody reads an answer
                }

                throw new GatewayRuleException(
                    "PAYOUT_NETWORK_UNAVAILABLE",
                    "The payout network did not confirm the payout, and nothing was recorded. The network may still have taken it. " +
                    "Try again shortly: a payout it took is found, not sent twice.");
            }

            if (sent is null)
            {
                throw new GatewayRuleException(
                    "PAYOUT_DESTINATION_NOT_USABLE", "The payout's destination is no longer approved. Redirect the payout to the merchant's current one instead.");
            }

            var now = time.GetUtcNow();
            if (sent.TakenFor is { } account)
            {
                payment.RecordPayoutFound(sent.Payout, account, now);
                await payments.SaveAsync(payment, [], cancellationToken);
                throw new GatewayRuleException(
                    "PAYOUT_ALREADY_SENT",
                    $"The payout network had already taken this payout for {account.Display}: an earlier send reached it, and only its answer was lost. " +
                    "The gateway has recorded that payout and follows it; your decision was not carried out.");
            }

            payment.ReviewPayout(kind, reviewer, reason, target, now);
            payment.RecordPayoutInitiated(sent.Payout, now);
            await payments.SaveAsync(payment, [], cancellationToken);
        }

        // Over UPI the payout is confirmed at once; the others are followed by the sweep.
        return await service.ProcessAsync(paymentId, cancellationToken);
    }

    /// <summary>The merchant's destination in use now of the kind the payment's network pays into.</summary>
    private async Task<Guid> CurrentDestinationAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        var terms = payment.Quote.Settlement as RupeeTerms
            ?? throw new GatewayRuleException("PAYMENT_STATE_CONFLICT", "Only a payment paid out in rupees has a payout for a person to decide on.");
        var kind = terms.Rail.DestinationKind();
        var current = await destinations.CurrentAsync(payment.ClientId, kind, cancellationToken)
            ?? throw new GatewayRuleException(
                "NO_PAYOUT_DESTINATION",
                $"The merchant has no {(kind == PayoutDestinationKind.UpiAddress ? "UPI address" : "bank account")} in use to send the payout to.");
        return current.DestinationId;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reviewer {Reviewer} decided {Decision} on crypto payment {PaymentId}, but the payout network did not confirm payout attempt {Attempt} to destination {DestinationId}. Nothing was recorded; the network may still have taken it.")]
    private static partial void LogPayoutNotConfirmed(
        ILogger logger, Exception exception, string reviewer, ReviewActionKind decision, Guid paymentId, int attempt, Guid destinationId);
}
