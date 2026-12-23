using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Compliance;

/// <summary>
/// Screens one order or payment: the customer's KYC level, sanctions status and country, the wallet's
/// risk, and the amount. It fails closed: if any screening provider errors, the order is held for a
/// person to review and is never approved by default.
/// </summary>
public sealed partial class ComplianceScreeningService(
    ICustomerDirectory customers,
    IWalletScreening walletScreening,
    IEnumerable<ICustomerVolumeSource> volumeSources,
    IOptions<ComplianceOptions> options,
    TimeProvider time,
    ILogger<ComplianceScreeningService> logger)
{
    /// <summary>The screener named on a decision about a payment that sends nothing to a wallet of the merchant's.</summary>
    public const string NoWalletScreener = "no-wallet-involved";

    /// <summary>Screens the customer, the amount and the wallet the payment goes to.</summary>
    public Task<ComplianceDecision> ScreenAsync(
        Guid orderId,
        string clientId,
        string customerId,
        Asset destination,
        string destinationAddress,
        Money pivotAmount,
        CancellationToken cancellationToken) =>
        DecideAsync(orderId, clientId, customerId, pivotAmount, token => walletScreening.ScreenAsync(destination, destinationAddress, token), cancellationToken);

    /// <summary>
    /// Screens the customer and the amount of a payment that goes to no wallet of the merchant's: one paid out in rupees, to a bank
    /// account or UPI address the payout partner checked when the merchant registered it. Every other rule is the same.
    /// </summary>
    public Task<ComplianceDecision> ScreenCustomerAsync(
        Guid orderId,
        string clientId,
        string customerId,
        Money pivotAmount,
        CancellationToken cancellationToken) =>
        DecideAsync(orderId, clientId, customerId, pivotAmount, _ => Task.FromResult(new WalletScreeningResult(WalletRisk.Low, NoWalletScreener, null)), cancellationToken);

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Fail closed: any screening failure must become a manual review, never an approval or a crash mid-payment.")]
    private async Task<ComplianceDecision> DecideAsync(
        Guid orderId,
        string clientId,
        string customerId,
        Money pivotAmount,
        Func<CancellationToken, Task<WalletScreeningResult>> screenWallet,
        CancellationToken cancellationToken)
    {
        try
        {
            var customer = await customers.FindAsync(clientId, customerId, cancellationToken);
            if (customer is null)
            {
                return new ComplianceDecision(orderId, ComplianceOutcome.Rejected, ["CUSTOMER_NOT_FOUND"], "gateway", time.GetUtcNow());
            }

            var wallet = await screenWallet(cancellationToken);
            var now = time.GetUtcNow();

            // Limits apply to everything the customer pays, whichever way they pay it.
            var volume = CustomerVolume.None;
            foreach (var source in volumeSources)
            {
                var part = await source.GetCustomerVolumeAsync(
                    clientId, customerId, pivotAmount.Asset.Id, now.AddHours(-24), now.AddDays(-30), orderId, cancellationToken);
                volume = new CustomerVolume(volume.LastDay + part.LastDay, volume.LastMonth + part.LastMonth);
            }

            var (outcome, reasons) = ComplianceRules.Evaluate(customer, wallet, pivotAmount, volume, options.Value.ToPolicy());
            return new ComplianceDecision(orderId, outcome, reasons, wallet.Screener, time.GetUtcNow());
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogScreeningFailed(logger, exception, orderId);
            return new ComplianceDecision(orderId, ComplianceOutcome.ManualReview, ["SCREENING_UNAVAILABLE"], "fail-closed", time.GetUtcNow());
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compliance screening failed for order {OrderId}; holding it for manual review.")]
    private static partial void LogScreeningFailed(ILogger logger, Exception exception, Guid orderId);
}
