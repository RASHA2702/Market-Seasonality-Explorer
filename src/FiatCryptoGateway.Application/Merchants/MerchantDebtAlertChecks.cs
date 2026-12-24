using FiatCryptoGateway.Application.Alerts;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>
/// A merchant that owes the gateway money and has nothing to take it from. What a merchant owes (a refund the gateway paid after the
/// merchant was paid, a card dispute the network took back) is taken out of the merchant's next settlement. A merchant that is paid
/// as soon as it sells will always owe something for a moment before that happens, so the debt is reported only once it has gone
/// <c>Gateway:Alerts:MerchantOwesAfterDays</c> without being repaid and no payment of the merchant is waiting to be paid out: then
/// nothing will take it, and a person has to ask the merchant for the money. A reviewer cannot record a repayment or write the debt
/// off yet (D8), so the debt stays on the books, and in this list, until a settlement takes it.
/// <para>The text carries no amount: the merchant and the time only. The amount is in the reviewer's list of merchants that owe.</para>
/// </summary>
public sealed class MerchantDebtAlertChecks(MerchantAccountService accounts, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var waitedLongEnough = TimeSpan.FromDays(alerts.Value.MerchantOwesAfterDays);
        var now = time.GetUtcNow();
        var problems = new List<AlertProblem>();

        // The longest debt first, so the first one that is not old enough ends the list.
        foreach (var merchant in await accounts.ListOwingAsync(nothingWaitingOnly: true, cancellationToken))
        {
            var owing = now - merchant.OwingSince;
            if (owing < waitedLongEnough)
            {
                break;
            }

            problems.Add(new($"merchant:{merchant.ClientId}:owes", AlertSeverity.Warning,
                $"Merchant {merchant.ClientId} has owed the gateway money for {Count((int)Math.Floor(owing.TotalDays), "day")} and has no payment waiting to be paid out, " +
                "so nothing can take it out of a settlement. The merchants that owe are in the reviewer's list."));
        }

        return problems;
    }
}
