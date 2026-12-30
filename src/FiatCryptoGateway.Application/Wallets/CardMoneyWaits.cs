using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>
/// How long money may be on its way between a card and a wallet before a person is told. On the way into the wallet it has the time of a stuck
/// payment (<c>Gateway:Alerts:StuckPaymentAfterMinutes</c>), and on the way back to the card that of a refund (<c>RefundPendingAfterMinutes</c>).
/// The time is counted from when it got where it stands now. A card that nobody has answered about is no money on its way: nothing was taken
/// from it.
/// </summary>
public static class CardMoneyWaits
{
    public static bool IsOverdue(TopUp topUp, DateTimeOffset now, AlertOptions alerts)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        ArgumentNullException.ThrowIfNull(alerts);
        return topUp.IsOnItsWay &&
            HasWaited(topUp.Since, now, topUp.Status == TopUpStatus.Returning ? alerts.RefundPendingAfterMinutes : alerts.StuckPaymentAfterMinutes);
    }

    public static bool IsOverdue(SendBack sendBack, DateTimeOffset now, AlertOptions alerts)
    {
        ArgumentNullException.ThrowIfNull(sendBack);
        ArgumentNullException.ThrowIfNull(alerts);
        return sendBack.Status == SendBackStatus.Returning && HasWaited(sendBack.Since, now, alerts.RefundPendingAfterMinutes);
    }

    private static bool HasWaited(DateTimeOffset since, DateTimeOffset now, int minutes) => now - since >= TimeSpan.FromMinutes(minutes);
}
