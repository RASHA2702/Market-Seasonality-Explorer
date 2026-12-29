using FiatCryptoGateway.Application.Alerts;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>
/// What needs a person among the papers of people with a wallet: a passport and a visa the verification company found something about, once
/// they have waited for staff past <c>Gateway:Alerts:ReviewWarnAfterHours</c>. Papers with nothing found wait until the person comes and shows
/// them, however long that takes, so that is no problem. The text names the wallet and the hours only: never the person, their papers, or
/// that something was found.
/// </summary>
public sealed class WalletPapersAlertChecks(IWalletHolderStore people, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var warnAfter = TimeSpan.FromHours(alerts.Value.ReviewWarnAfterHours);
        var now = time.GetUtcNow();
        var problems = new List<AlertProblem>();
        foreach (var person in await people.ListWaitingAsync(cancellationToken))
        {
            if (person.Papers is { Findings.Count: > 0 } papers && now - papers.SentAt is var waiting && waiting >= warnAfter)
            {
                problems.Add(new($"wallet-papers:{papers.CheckId:N}", AlertSeverity.Warning,
                    $"The passport and visa for wallet {Short(person.WalletId)} have waited {Hours(waiting)} hours for review."));
            }
        }

        return problems;
    }
}
