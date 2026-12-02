using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Domain.Payouts;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Payouts;

/// <summary>
/// What needs a person among the bank accounts and UPI addresses merchants are paid into: one waiting for a reviewer past
/// <c>Gateway:Alerts:ReviewWarnAfterHours</c>, like a new settlement wallet. A merchant cannot be paid in rupees on that kind
/// of destination until someone decides, so a destination left waiting holds up its merchant's payments. The text carries no
/// bank detail and no name from the bank: the kind, the merchant and the hours only.
/// </summary>
public sealed class PayoutDestinationAlertChecks(PayoutDestinationService payouts, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var warnAfter = TimeSpan.FromHours(alerts.Value.ReviewWarnAfterHours);
        var now = time.GetUtcNow();
        var problems = new List<AlertProblem>();
        foreach (var destination in await payouts.ListForReviewAsync(cancellationToken))
        {
            var waiting = now - destination.RegisteredAt;
            if (waiting >= warnAfter)
            {
                var kind = destination.Kind == PayoutDestinationKind.BankAccount ? "bank account" : "UPI address";
                problems.Add(new($"payout-destination:{destination.DestinationId:N}", AlertSeverity.Warning,
                    $"A new {kind} for {destination.ClientId} to be paid into has waited {Hours(waiting)} hours for review."));
            }
        }

        return problems;
    }
}
