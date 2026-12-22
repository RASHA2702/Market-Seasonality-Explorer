using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// How long money that arrived by bank transfer may stay unfinished before a person is told, by where it stands: money that is to
/// be sent back has the time of a refund (<c>Gateway:Alerts:RefundPendingAfterMinutes</c>); money still to be decided, or paying a
/// payment that is not yet completed, has the time of a stuck payment (<c>StuckPaymentAfterMinutes</c>). The time is counted from
/// when the gateway first recorded the money. Money that has been sent back is finished with.
/// </summary>
public static class BankCreditWaits
{
    public static bool IsOverdue(BankCredit credit, DateTimeOffset now, AlertOptions alerts)
    {
        ArgumentNullException.ThrowIfNull(credit);
        ArgumentNullException.ThrowIfNull(alerts);
        var limit = credit.Status switch
        {
            BankCreditStatus.ToReturn => alerts.RefundPendingAfterMinutes,
            BankCreditStatus.Received or BankCreditStatus.Matched => alerts.StuckPaymentAfterMinutes,
            _ => (int?)null,
        };
        return limit is { } minutes && now - credit.CreatedAt >= TimeSpan.FromMinutes(minutes);
    }
}
