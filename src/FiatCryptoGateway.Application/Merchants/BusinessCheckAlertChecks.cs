using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>
/// What needs a person among the merchants' businesses: one waiting for a reviewer past <c>Gateway:Alerts:ReviewWarnAfterHours</c>, like
/// a new settlement wallet. Its merchant can neither take payments nor send another business until someone decides. The text names the
/// merchant and the hours only, never the business or what was found about it.
/// </summary>
public sealed class BusinessCheckAlertChecks(IMerchantStore merchants, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var warnAfter = TimeSpan.FromHours(alerts.Value.ReviewWarnAfterHours);
        var now = time.GetUtcNow();
        var problems = new List<AlertProblem>();
        foreach (var (details, business) in await merchants.ListAsync(cancellationToken))
        {
            if (business is { Status: BusinessCheckStatus.UnderReview } && now - business.SentAt is var waiting && waiting >= warnAfter)
            {
                problems.Add(new($"merchant-business:{business.CheckId:N}", AlertSeverity.Warning,
                    $"The business of merchant {details.ClientId} has waited {Hours(waiting)} hours for review."));
            }
        }

        return problems;
    }
}
