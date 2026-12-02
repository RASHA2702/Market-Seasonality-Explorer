using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The simulated exchange's daily report, for reconciliation: every sale of a customer's crypto it made that day, with what it paid
/// in rupees and its own reference. A real exchange would give this report; here it is made from what the sandbox did, so it forgets
/// everything when the gateway restarts, as the rest of the sandbox does.
/// </summary>
public sealed class SandboxExchangeReport(SandboxExchange exchange) : ISettlementReportSource
{
    public string Provider => SandboxExchange.ProviderName;

    public Task<SettlementReport> GetReportAsync(DateOnly day, DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(SandboxReports.For(Provider, day, exchange.Movements(), windowStart, windowEnd));
}

/// <summary>
/// The simulated payout network's daily report: every payout of rupees that went through that day, with its reference (the UTR)
/// and the time the network says it went through. Payouts still on their way, and ones that failed or came back, moved no money for
/// good and are not listed. Forgets everything when the gateway restarts.
/// </summary>
public sealed class SandboxPayoutReport(SandboxPayoutNetwork network) : ISettlementReportSource
{
    public string Provider => SandboxPayoutNetwork.ProviderName;

    public Task<SettlementReport> GetReportAsync(DateOnly day, DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(SandboxReports.For(Provider, day, network.Movements(), windowStart, windowEnd));
}

internal static class SandboxReports
{
    /// <summary>A day's report: the movements in [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), in time order.</summary>
    public static SettlementReport For(
        string provider, DateOnly day, IEnumerable<SettlementLine> movements, DateTimeOffset windowStart, DateTimeOffset windowEnd) =>
        new(provider, day, movements
            .Where(line => line.OccurredAt >= windowStart && line.OccurredAt < windowEnd)
            .OrderBy(line => line.OccurredAt)
            .ThenBy(line => line.Reference, StringComparer.Ordinal)
            .ToList()
            .AsReadOnly());
}
