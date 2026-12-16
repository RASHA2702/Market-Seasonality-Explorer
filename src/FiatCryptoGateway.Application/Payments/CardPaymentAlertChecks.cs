using FiatCryptoGateway.Application.Alerts;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// What needs a person among card disputes and the refunds merchants asked for.
/// <para>
/// A dispute still waiting for the merchant is reported once the merchant has <c>Gateway:Alerts:DisputeDeadlineWarnHours</c>
/// or less to answer (a warning: a dispute the merchant does not answer by the deadline is lost, so a person may ask it to).
/// One still open <c>StuckPaymentAfterMinutes</c> after its deadline is urgent: the gateway closes such a dispute by itself within
/// seconds, so one left open means its sweep is not running. A dispute the merchant has answered, or that the network has
/// ruled on, is nobody's concern here.
/// </para>
/// <para>
/// A refund the card network has not confirmed <c>RefundPendingAfterMinutes</c> after the merchant asked for it is a warning:
/// the gateway keeps sending it, but the network may be down or keep refusing it, and the customer is waiting for the money.
/// </para>
/// The texts carry no customer detail and no amount: the merchant, short ids and the time only.
/// </summary>
public sealed class CardPaymentAlertChecks(
    CardDisputeService disputes,
    MerchantRefundService refunds,
    IOptions<AlertOptions> alerts,
    TimeProvider time) : IAlertCheck
{
    /// <summary>The most disputes and the most refunds named at once; a flood is worth one look, not hundreds of lines.</summary>
    private const int MaximumPerKind = 200;

    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var settings = alerts.Value;
        var now = time.GetUtcNow();
        var problems = new List<AlertProblem>();

        // The disputes still open whose deadline is within the warning time or already behind us, the nearest deadline first.
        var pastDeadlineBy = now - TimeSpan.FromMinutes(settings.StuckPaymentAfterMinutes);
        foreach (var dispute in await disputes.ListOpenDueByAsync(now + TimeSpan.FromHours(settings.DisputeDeadlineWarnHours), MaximumPerKind, cancellationToken))
        {
            if (dispute.RespondBy > now)
            {
                problems.Add(new($"dispute:{dispute.DisputeId:N}:due", AlertSeverity.Warning,
                    $"Card dispute {Short(dispute.DisputeId)} of {dispute.ClientId} has {Length(dispute.RespondBy - now)} left for the merchant to answer, and it has not."));
            }
            else if (dispute.RespondBy <= pastDeadlineBy)
            {
                problems.Add(new($"dispute:{dispute.DisputeId:N}:late", AlertSeverity.Urgent,
                    $"Card dispute {Short(dispute.DisputeId)} of {dispute.ClientId} is {Length(now - dispute.RespondBy)} past the merchant's deadline and still open. " +
                    "The gateway closes it by itself, so check that the gateway is running."));
            }
        }

        // Oldest first, so the first one that has not waited long enough ends the list.
        var warnAfter = TimeSpan.FromMinutes(settings.RefundPendingAfterMinutes);
        foreach (var refund in await refunds.ListPendingForReviewAsync(MaximumPerKind, cancellationToken))
        {
            var waiting = now - refund.CreatedAt;
            if (waiting < warnAfter)
            {
                break;
            }

            problems.Add(new($"refund:pending:{refund.RefundId:N}", AlertSeverity.Warning,
                $"A refund for order {Short(refund.OrderId)} ({refund.ClientId}) has waited {Length(waiting)} for the card network. The gateway keeps sending it again."));
        }

        return problems;
    }

    /// <summary>"under a minute", "45 minutes" or "30 hours": whole units, hours from two hours on.</summary>
    private static string Length(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) ? "under a minute"
        : span < TimeSpan.FromHours(2) ? Count((int)Math.Floor(span.TotalMinutes), "minute")
        : Count((int)Math.Floor(span.TotalHours), "hour");
}
