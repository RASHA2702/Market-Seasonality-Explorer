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
/// customer has not been refunded), a refund too small to be worth sending, and a transfer that is still short of
/// confirmations long after it was made. A payment the sweep cannot move on is urgent: a customer's money is involved. Texts
/// carry no customer details and no wallet: short payment IDs, merchants and times only.
/// </summary>
public sealed class CryptoPaymentAlertChecks(
    ICryptoPaymentStore payments,
    CryptoPaymentReviewService reviews,
    ICustodyProvider custody,
    IOptions<AlertOptions> alerts,
    IOptions<ComplianceOptions> compliance,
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

        foreach (var (payment, waiting) in await WaitingAsync([CryptoPaymentStatus.ReadyToSettle], stuckAfter, cancellationToken))
        {
            problems.Add(new($"crypto:stuck:{payment.PaymentId:N}:payout", AlertSeverity.Urgent,
                $"Payment {Short(payment.PaymentId)} ({payment.ClientId}) was paid in crypto and approved {Minutes(waiting)} minutes ago, but the merchant has not been paid. " +
                "The gateway keeps trying."));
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

        return problems;
    }

    /// <summary>
    /// Payments in one of <paramref name="statuses"/> for longer than <paramref name="threshold"/>, with how long they have been
    /// there (since their last change), longest first. The store is asked by status; each payment is read to see it is still there.
    /// </summary>
    private async Task<IReadOnlyList<(CryptoPaymentOrder Payment, TimeSpan Waiting)>> WaitingAsync(
        IReadOnlyCollection<CryptoPaymentStatus> statuses, TimeSpan threshold, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var found = new List<(CryptoPaymentOrder, TimeSpan)>();
        foreach (var paymentId in await payments.FindByStatusAsync(statuses, cancellationToken))
        {
            if (await payments.FindAsync(paymentId, cancellationToken) is { } payment && statuses.Contains(payment.Status))
            {
                var waiting = now - payment.Events[^1].OccurredAt;
                if (waiting >= threshold)
                {
                    found.Add((payment, waiting));
                }
            }
        }

        return found.OrderByDescending(entry => entry.Item2).Take(MaximumPerKind).ToList().AsReadOnly();
    }
}
