using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// Whether a payment the gateway's processor took should wait for a reviewer before the merchant is settled
/// (<see cref="PaymentRiskRules.HoldReasons"/>), worked out from the processor's own records: the payment that was taken, and how often
/// its card or UPI address had been declined in the instrument window up to it (the payment itself, taken, is never a decline). These
/// are the processor's rules: a payment taken some other way (the earlier simulated partner) has none of these records and is never
/// held by them.
/// </summary>
public sealed class PaymentRiskHolds(IPaymentAttemptStore attempts, MerchantDirectory merchants, IOptions<RiskOptions> options)
{
    /// <summary>Added to the screener's name on a decision these rules changed.</summary>
    public const string Screener = "risk-rules";

    /// <summary>The <see cref="RiskHoldReasons"/> that apply to the payment taken for <paramref name="order"/>; empty when none does.</summary>
    public async Task<IReadOnlyList<string>> ReasonsAsync(PaymentOrder order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        var taken = await attempts.FindCapturedForOrderAsync(order.OrderId, cancellationToken);
        if (taken is null)
        {
            return [];
        }

        var policy = options.Value.ToPolicy();
        var declines = taken.Instrument.IdentifiesCustomer
            ? await attempts.CountDeclinesAsync(
                taken.Instrument.Method, taken.Instrument.Label, taken.CreatedAt - policy.InstrumentWindow, taken.CreatedAt, cancellationToken)
            : 0;
        var tier = await merchants.TierAsync(order.ClientId, cancellationToken);
        return PaymentRiskRules.HoldReasons(policy, new TakenPaymentFacts(tier, taken.Amount, declines));
    }

    /// <summary>
    /// The screening's decision with the risk rules' reasons added: a payment the screening approved, or held, now waits for a reviewer
    /// for these reasons too; one it rejected stays rejected. The decision keeps the screener's name, with <see cref="Screener"/> added,
    /// so the history shows which reasons came from where. Unchanged when there are no reasons.
    /// </summary>
    public static ComplianceDecision Combine(ComplianceDecision screening, IReadOnlyList<string> holds)
    {
        ArgumentNullException.ThrowIfNull(screening);
        ArgumentNullException.ThrowIfNull(holds);
        return holds.Count == 0
            ? screening
            : screening with
            {
                Outcome = screening.Outcome == ComplianceOutcome.Rejected ? ComplianceOutcome.Rejected : ComplianceOutcome.ManualReview,
                Reasons = [.. screening.Reasons, .. holds],
                Screener = $"{screening.Screener}+{Screener}",
            };
    }
}
