using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The simulated custody partner's daily report, for reconciliation: every movement of crypto it made that day, for both ways of
/// paying. For orders paid by card or UPI, the crypto it sent to the merchant. For payments in crypto, what reached the deposit
/// addresses it handed out (including a second transfer, or one in another coin, that no payment accepted), what it paid the merchant
/// and what it sent back to customers. A real partner would give this report; here it is made from what the sandbox did, so it
/// forgets everything when the gateway restarts, as the rest of the sandbox does.
/// </summary>
public sealed class SandboxCustodyReport(SandboxCustodyProvider orders, SandboxCryptoPaymentProvider payments) : ISettlementReportSource
{
    public string Provider => SandboxCustodyProvider.ProviderName;

    public Task<SettlementReport> GetReportAsync(DateOnly day, DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken)
    {
        var lines = orders.Movements()
            .Concat(payments.Movements())
            .Where(line => line.OccurredAt >= windowStart && line.OccurredAt < windowEnd)
            .OrderBy(line => line.OccurredAt)
            .ThenBy(line => line.Reference, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult(new SettlementReport(Provider, day, lines.AsReadOnly()));
    }
}
