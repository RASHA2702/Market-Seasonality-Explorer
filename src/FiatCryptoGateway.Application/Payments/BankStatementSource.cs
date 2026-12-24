using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>The kinds a bank's statement uses that the books do not (see <see cref="IBankTransferRail.GetStatementAsync"/>).</summary>
public static class BankStatementKinds
{
    /// <summary>Money that arrived at the bank, whatever it was for.</summary>
    public const string CreditReceived = "BANK_CREDIT_RECEIVED";
}

/// <summary>
/// The bank's statement, checked each day against what the gateway recorded of each transfer. It finds money the gateway never
/// heard of (a credit its feed lost), money it recorded that the bank does not show, and a return or a refund that only one of
/// the two knows of. The processor's daily report ties the gateway's records to the books; this ties them to the bank.
/// </summary>
public sealed class BankStatementSource(
    PaymentRailSet rails,
    IBankCreditStore credits,
    IPaymentAttemptStore attempts,
    IMerchantRefundStore merchantRefunds) : ISettlementRecordsSource
{
    public string Provider => Bank.Name;

    private IBankTransferRail Bank => rails.BankTransfers ?? throw new InvalidOperationException("There is no bank transfer rail to ask for a statement.");

    public async Task<SettlementReport> GetReportAsync(DateOnly day, DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        new(Provider, day, await Bank.GetStatementAsync(windowStart, windowEnd, cancellationToken));

    public async Task<IReadOnlyList<SettlementLine>> GetRecordsAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken)
    {
        var records = new List<SettlementLine>();
        foreach (var credit in await credits.ListReceivedBetweenAsync(windowStart, windowEnd, cancellationToken))
        {
            records.Add(new SettlementLine(BankStatementKinds.CreditReceived, credit.BankCreditId, credit.OrderId, credit.Amount, credit.ReceivedAt));
        }

        foreach (var credit in await credits.ListReturnedBetweenAsync(windowStart, windowEnd, cancellationToken))
        {
            records.Add(new SettlementLine(EntryKinds.BankCreditReturned, credit.ReturnReference!, credit.OrderId, credit.Amount, credit.ReturnedAt!.Value));
        }

        // Refunds of payments made by bank transfer only: the whole payment (a held one a reviewer refunds), and merchants' refunds.
        foreach (var attempt in await attempts.ListSettledBetweenAsync(windowStart, windowEnd, cancellationToken))
        {
            if (attempt.Method == PaymentMethod.BankTransfer && attempt.RefundedAt is { } at && at >= windowStart && at < windowEnd)
            {
                records.Add(new SettlementLine(EntryKinds.FiatRefunded, attempt.RefundId!, attempt.OrderId, attempt.Amount, at));
            }
        }

        foreach (var refund in await merchantRefunds.ListRefundedBetweenAsync(windowStart, windowEnd, cancellationToken))
        {
            var attempt = await attempts.FindAsync(refund.AttemptId, cancellationToken)
                ?? throw new InvalidOperationException($"Refund {refund.RefundId} is for payment {refund.AttemptId}, which was never stored.");
            if (attempt.Method == PaymentMethod.BankTransfer)
            {
                records.Add(new SettlementLine(EntryKinds.FiatRefunded, refund.ProviderRefundId, refund.OrderId, refund.Amount, refund.RefundedAt!.Value));
            }
        }

        return records;
    }
}
