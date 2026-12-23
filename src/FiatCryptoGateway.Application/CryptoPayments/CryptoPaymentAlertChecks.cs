using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.CryptoPayments;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>
/// What needs a person among payments in crypto: payments held for a person or rejected too long, payments the gateway's own
/// sweep cannot move on (it should take seconds: the customer's crypto is in custody and the merchant has not been paid, or the
/// customer has not been refunded; a payment waiting for the day its merchant falls due to be paid is not one of them, and is counted
/// from that day), a refund too small to be worth sending, and a transfer that is still short of
/// confirmations long after it was made. For a merchant paid in rupees: a payout that waits for a person's decision, one the
/// gateway cannot send because the payout network cannot be reached, and one the network has not confirmed long after it was
/// sent. A payment the sweep cannot move on is urgent: a customer's money is involved. Texts carry no customer details, no
/// wallet and no account: short payment IDs, merchants and times only.
/// </summary>
public sealed class CryptoPaymentAlertChecks(
    ICryptoPaymentStore payments,
    CryptoPaymentReviewService reviews,
    ICustodyProvider custody,
    IOptions<AlertOptions> alerts,
    IOptions<ComplianceOptions> compliance,
    IOptions<RupeeSettlementOptions> rupeeSettlement,
    TimeProvider time) : IAlertCheck
{
    /// <summary>The most payments of each kind named at once; a flood is worth one look, not hundreds of lines.</summary>
    private const int MaximumPerKind = 200;

    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var settings = alerts.Value;
        var now = time.GetUtcNow();
        var limit = compliance.Value.ReviewSlaHours;
        var warnAfter = TimeSpan.FromHours(settings.ReviewWarnAfterHours);
        var stuckAfter = TimeSpan.FromMinutes(settings.StuckPaymentAfterMinutes);
        var unconfirmedAfter = TimeSpan.FromMinutes(settings.DepositUnconfirmedAfterMinutes);
        var problems = new List<AlertProblem>();

        foreach (var held in await reviews.GetQueueAsync(cancellationToken))
        {
            var id = held.Payment.PaymentId;
            if (held.Overdue)
            {
                problems.Add(new($"crypto:held:{id:N}:overdue", AlertSeverity.Urgent,
                    $"Held payment in crypto {Short(id)} for {held.Payment.ClientId} has waited {Hours(held.Waiting)} hours, past the {limit}-hour limit."));
            }
            else if (held.Waiting >= warnAfter)
            {
                problems.Add(new($"crypto:held:{id:N}:due", AlertSeverity.Warning,
                    $"Held payment in crypto {Short(id)} for {held.Payment.ClientId} has waited {Hours(held.Waiting)} hours; the limit is {limit} hours."));
            }
        }

        // These steps are the sweep's own, and take seconds. Anything past the threshold means the sweep cannot finish: the
        // custody partner or the screening is down, or the database is.
        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.Received], stuckAfter, cancellationToken))
        {
            problems.Add(new($"crypto:stuck:{payment.PaymentId:N}:screening", AlertSeverity.Urgent,
                $"The crypto for payment {Short(payment.PaymentId)} ({payment.ClientId}) was received {Minutes(waiting)} minutes ago, and the gateway has not been " +
                "able to screen it. It keeps trying."));
        }

        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.ReadyToSettle], stuckAfter, cancellationToken, since: PaidOutFrom))
        {
            problems.Add(new($"crypto:stuck:{payment.PaymentId:N}:payout", AlertSeverity.Urgent,
                $"Payment {Short(payment.PaymentId)} ({payment.ClientId}) was paid in crypto and approved, and the merchant fell due to be paid {Minutes(waiting)} minutes ago, " +
                "but has not been paid. The gateway keeps trying."));
        }

        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.RefundPending], stuckAfter, cancellationToken))
        {
            var deposit = payment.Deposit!.Amount;
            var fee = await custody.EstimateCustomerNetworkFeeAsync(deposit.Asset, cancellationToken);
            if (deposit.Amount <= fee.Amount)
            {
                // Not worth sending: the network would charge more than the deposit is worth, so a person decides.
                problems.Add(new($"crypto:dust:{payment.PaymentId:N}", AlertSeverity.Warning,
                    $"The refund for payment {Short(payment.PaymentId)} ({payment.ClientId}) has waited {Minutes(waiting)} minutes: it is worth less than what the network " +
                    "charges to send it, so nothing is sent until a person decides."));
            }
            else
            {
                problems.Add(new($"crypto:refund:{payment.PaymentId:N}", AlertSeverity.Urgent,
                    $"The refund for payment {Short(payment.PaymentId)} ({payment.ClientId}) has not gone out for {Minutes(waiting)} minutes. The gateway keeps trying."));
            }
        }

        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.Confirming], unconfirmedAfter, cancellationToken))
        {
            problems.Add(new($"crypto:deposit:{payment.PaymentId:N}", AlertSeverity.Warning,
                $"The transfer for payment {Short(payment.PaymentId)} ({payment.ClientId}) has had too few confirmations for {Hours(waiting)} hours. " +
                "It may have been dropped or replaced on the network."));
        }

        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.SettlementSent], unconfirmedAfter, cancellationToken))
        {
            problems.Add(new($"crypto:payout:{payment.PaymentId:N}", AlertSeverity.Warning,
                $"The payout to {payment.ClientId} for payment {Short(payment.PaymentId)} has had too few confirmations for {Hours(waiting)} hours. " +
                "It may have been dropped or replaced on the network."));
        }

        await FindRupeePayoutProblemsAsync(problems, limit, stuckAfter, cancellationToken);
        return problems;
    }

    /// <summary>
    /// Payouts of rupees. One that waits for a person is reported at once, since nobody else will take the decision, and as urgent
    /// once it has waited past the review limit. One the gateway keeps sending without an answer is urgent after the usual wait: a
    /// send the network does not answer uses up no attempt, so it would never come to a person by itself. The text does not say
    /// that nothing was sent, because the network may have taken the payout, and a merchant paid by hand would then be paid twice.
    /// One the network took but has not confirmed as paid is a warning.
    /// </summary>
    private async Task FindRupeePayoutProblemsAsync(List<AlertProblem> problems, int limit, TimeSpan stuckAfter, CancellationToken cancellationToken)
    {
        var waitingForAPerson = new HashSet<Guid>();
        foreach (var item in await reviews.GetPayoutQueueAsync(cancellationToken))
        {
            var id = item.Payment.PaymentId;
            waitingForAPerson.Add(id);
            var overdue = item.Waiting > TimeSpan.FromHours(limit);
            problems.Add(new($"crypto:rupees:{id:N}:{(overdue ? "overdue" : "waiting")}", overdue ? AlertSeverity.Urgent : AlertSeverity.Warning,
                PayoutWaitingText(item, overdue ? $"has waited {Hours(item.Waiting)} hours, past the {limit}-hour limit" : $"has waited {Ago(item.Waiting)}")));
        }

        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.Sold], stuckAfter, cancellationToken, waitingForAPerson))
        {
            problems.Add(new($"crypto:stuck:{payment.PaymentId:N}:rupees", AlertSeverity.Urgent,
                $"Payment {Short(payment.PaymentId)} ({payment.ClientId}) was sold {Ago(waiting)} ago, but the payout network has not confirmed a payout to the merchant. " +
                "The gateway keeps trying; the payout network may be unreachable."));
        }

        var retryAfter = rupeeSettlement.Value.PayoutRetryAfter;
        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.PayoutFailed], retryAfter + stuckAfter, cancellationToken, waitingForAPerson))
        {
            problems.Add(new($"crypto:stuck:{payment.PaymentId:N}:rupee-retry", AlertSeverity.Urgent,
                $"The payout to {payment.ClientId} for payment {Short(payment.PaymentId)} failed {Ago(waiting)} ago, and the payout network has not confirmed " +
                "another one. The gateway keeps trying; the payout network may be unreachable."));
        }

        var unconfirmedAfter = TimeSpan.FromMinutes(alerts.Value.RupeePayoutUnconfirmedAfterMinutes);
        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.PayoutInitiated], unconfirmedAfter, cancellationToken))
        {
            problems.Add(new($"crypto:rupees:{payment.PaymentId:N}:unconfirmed", AlertSeverity.Warning,
                $"The payout of rupees to {payment.ClientId} for payment {Short(payment.PaymentId)} was sent {Ago(waiting)} ago and the payout network has not " +
                "confirmed it. Check it with the payout partner by its reference; the gateway keeps asking."));
        }
    }

    private static string PayoutWaitingText(CryptoPayoutQueueItem item, string waited)
    {
        var payment = item.Payment;
        var account = ((RupeeTerms)payment.Quote.Settlement).Rail == PayoutRail.Upi ? "UPI address" : "bank account";
        var start = $"The payout for payment {Short(payment.PaymentId)} ({payment.ClientId}) {waited}: ";
        if (item.Problem == CryptoPayoutProblems.DestinationWithdrawn)
        {
            return item.MerchantsCurrent is null
                ? start + $"the merchant withdrew the {account} it was for and has no other in use. The merchant has to add one before a person can send it."
                : start + $"the merchant withdrew the {account} it was for. A person must send it to the {account} in use now.";
        }

        var why = payment.Events[^1].Reason switch
        {
            PayoutFailureReasons.DestinationRejected => "the bank sent it back",
            PayoutFailureReasons.LimitExceeded => "it went over a limit of the payout network",
            var reason when PayoutFailureReasons.IsWorthRetrying(reason) => $"it failed {Count(payment.PayoutAttempts, "time")}",
            _ => "it failed",
        };
        return start + why + ", and the gateway will not send it again by itself. A person must send it again, or to the account the merchant has in use now.";
    }

    /// <summary>How long ago, in minutes under an hour and in whole hours after.</summary>
    private static string Ago(TimeSpan span) =>
        span < TimeSpan.FromHours(1) ? Count((int)Math.Floor(span.TotalMinutes), "minute") : Count((int)Math.Floor(span.TotalHours), "hour");

    /// <summary>
    /// A payment that is ready to settle is the gateway's to move on from the later of its approval and the day its merchant falls due
    /// to be paid: until that day it is waiting for its schedule, not stuck.
    /// </summary>
    private static DateTimeOffset PaidOutFrom(CryptoPaymentOrder payment)
    {
        var approved = payment.Events[^1].OccurredAt;
        return payment.SettlementDueAt is { } due && due > approved ? due : approved;
    }

    /// <summary>
    /// Payments in one of <paramref name="statuses"/> for longer than <paramref name="threshold"/>, with how long they have been
    /// there (since their last change, or since the time <paramref name="since"/> gives), longest first. The store is asked by status;
    /// each payment is read to see it is still there.
    /// </summary>
    private async Task<IReadOnlyList<(CryptoPaymentOrder Payment, TimeSpan Waiting)>> WaitingAsync(
        IReadOnlyCollection<CryptoPaymentStatus> statuses,
        TimeSpan threshold,
        CancellationToken cancellationToken,
        HashSet<Guid>? except = null,
        Func<CryptoPaymentOrder, DateTimeOffset>? since = null)
    {
        var now = time.GetUtcNow();
        var found = new List<(CryptoPaymentOrder, TimeSpan)>();
        foreach (var paymentId in await payments.FindByStatusAsync(statuses, cancellationToken))
        {
            if (except?.Contains(paymentId) == true)
            {
                continue;
            }

            if (await payments.FindAsync(paymentId, cancellationToken) is { } payment && statuses.Contains(payment.Status))
            {
                var waiting = now - (since?.Invoke(payment) ?? payment.Events[^1].OccurredAt);
                if (waiting >= threshold)
                {
                    found.Add((payment, waiting));
                }
            }
        }

        return found.OrderByDescending(entry => entry.Item2).Take(MaximumPerKind).ToList().AsReadOnly();
    }
}
