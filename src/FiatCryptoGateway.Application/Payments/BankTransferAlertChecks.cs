using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// What needs a person among the money that arrived by bank transfer. The gateway handles all of it by itself within seconds, so
/// money it has not finished with after the time its step allows (<see cref="BankCreditWaits"/>) means something is wrong: the sweep
/// is not running, the payment it pays cannot be completed, or the bank will not take it back.
/// <para>
/// Money not yet matched to a payment, and money for a payment that is not yet completed, is urgent: a customer has paid and nothing
/// has come of it. Money waiting to go back is a warning, as a refund that waits is: the customer is waiting for their money.
/// </para>
/// <para>
/// A payment is approved by a bank transfer only once its money is matched, and that money stays matched until the payment is
/// taken, so an approved transfer that cannot be captured is always found here; <see cref="AlertChecks"/> leaves it to this check.
/// </para>
/// The texts carry no customer detail and no amount: the merchant, short ids and the time only.
/// </summary>
public sealed class BankTransferAlertChecks(IBankCreditStore credits, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    /// <summary>The most credits looked at, the money that arrived first first; a flood is worth one look, not hundreds of lines.</summary>
    private const int MaximumLookedAt = 200;

    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var settings = alerts.Value;
        var now = time.GetUtcNow();
        return
        [
            .. (await credits.ListUnfinishedAsync(MaximumLookedAt, cancellationToken))
                .Where(credit => BankCreditWaits.IsOverdue(credit, now, settings))
                .Select(credit => Problem(credit, Length(now - credit.CreatedAt))),
        ];
    }

    private static AlertProblem Problem(BankCredit credit, string waited) =>
        credit.Status switch
        {
            BankCreditStatus.ToReturn => new($"bank:return:{credit.CreditId:N}", AlertSeverity.Warning,
                $"Money that arrived by bank transfer and pays nothing ({Whose(credit)}) has waited {waited} to be sent back. The gateway keeps trying."),
            BankCreditStatus.Matched => new($"bank:unapplied:{credit.CreditId:N}", AlertSeverity.Urgent,
                $"Money for order {Short(credit.OrderId!.Value)} ({credit.ClientId}) arrived by bank transfer and has waited {waited} for its payment to be completed. " +
                "The gateway keeps trying."),
            _ => new($"bank:unmatched:{credit.CreditId:N}", AlertSeverity.Urgent,
                $"Money that arrived by bank transfer (credit {Short(credit.CreditId)}) has waited {waited} and has not been matched to a payment or set aside to be sent back. " +
                "Check that the gateway is running, and its log."),
        };

    private static string Whose(BankCredit credit) =>
        credit.OrderId is { } order ? $"order {Short(order)} of {credit.ClientId}" : "sent to an account that is none of ours";
}
