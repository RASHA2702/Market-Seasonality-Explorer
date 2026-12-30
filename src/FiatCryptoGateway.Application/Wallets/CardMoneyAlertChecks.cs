using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>
/// What needs a person among the money that people add to their wallets with cards, and send back to them. The gateway brings all of it to an end by
/// itself within seconds, so money that is still on its way after the time it may take (<see cref="CardMoneyWaits"/>) means that something is wrong:
/// the card network cannot be reached or refuses, or the sweep is not running.
/// <para>
/// Money on its way into a wallet is urgent: the bank has agreed, the person was told that it is coming, and they can use no other card until
/// it is there. Money on its way back to a card is a warning, as a refund that waits is.
/// </para>
/// The texts say nothing of the person, the card or the amount: a short name of the wallet and the time only.
/// </summary>
public sealed class CardMoneyAlertChecks(ITopUpStore topUps, ISendBackStore sendBacks, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    /// <summary>The most looked at of each kind, what has waited longest first; a flood is worth one look, not hundreds of lines.</summary>
    private const int MaximumLookedAt = 200;

    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var settings = alerts.Value;
        var now = time.GetUtcNow();
        var waiting = await topUps.ListUnfinishedAsync(now, MaximumLookedAt, cancellationToken);
        var goingBack = await sendBacks.ListUnfinishedAsync(now, MaximumLookedAt, cancellationToken);
        return
        [
            .. waiting.Where(topUp => CardMoneyWaits.IsOverdue(topUp, now, settings)).Select(topUp => Problem(topUp, Length(now - topUp.Since))),
            .. goingBack.Where(sendBack => CardMoneyWaits.IsOverdue(sendBack, now, settings)).Select(sendBack => new AlertProblem(
                $"wallet-card:send-back:{sendBack.SendBackId:N}",
                AlertSeverity.Warning,
                $"Money that somebody sent back from wallet {Short(sendBack.WalletId)} has waited {Length(now - sendBack.Since)} for the card it goes to. " +
                "The gateway keeps trying.")),
        ];
    }

    private static AlertProblem Problem(TopUp topUp, string waited) =>
        topUp.Status switch
        {
            TopUpStatus.Approved => new($"wallet-card:not-taken:{topUp.TopUpId:N}", AlertSeverity.Urgent,
                $"A card payment into wallet {Short(topUp.WalletId)} was approved {waited} ago and could not be taken. The gateway keeps trying."),
            TopUpStatus.Taken => new($"wallet-card:not-added:{topUp.TopUpId:N}", AlertSeverity.Urgent,
                $"Money was taken from a card for wallet {Short(topUp.WalletId)} {waited} ago and is not in the wallet. The gateway keeps trying."),
            _ => new($"wallet-card:return:{topUp.TopUpId:N}", AlertSeverity.Warning,
                $"Money that could not go into wallet {Short(topUp.WalletId)} has waited {waited} to go back to its card. The gateway keeps trying."),
        };
}
