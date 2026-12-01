using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>A payment in crypto that waits for a person, and for how long. <see cref="Overdue"/> is past the review time limit.</summary>
public sealed record CryptoReviewQueueItem(CryptoPaymentOrder Payment, DateTimeOffset HeldSince, TimeSpan Waiting, bool Overdue);

/// <summary>
/// The compliance officer's work list and decisions on payments in crypto, the same as for orders. Held payments are those
/// waiting for a person (<see cref="CryptoPaymentStatus.ComplianceReview"/>) and rejected ones whose crypto must be frozen and
/// reported (<see cref="CryptoPaymentStatus.ComplianceRejected"/>); frozen ones wait for a person to release them for refund.
/// Every decision is recorded on the payment with who made it and why, and saved atomically with the state change under the
/// payment's lock, so a decision never races the sweep that moves the same payment on.
/// </summary>
public sealed class CryptoPaymentReviewService(
    ICryptoPaymentStore payments,
    IOrderLocks locks,
    CryptoPaymentService service,
    IOptions<ComplianceOptions> options,
    TimeProvider time)
{
    private static readonly CryptoPaymentStatus[] HeldStatuses = [CryptoPaymentStatus.ComplianceReview, CryptoPaymentStatus.ComplianceRejected];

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
}
