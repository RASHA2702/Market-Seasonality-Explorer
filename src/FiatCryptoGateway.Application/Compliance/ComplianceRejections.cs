using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Compliance;

namespace FiatCryptoGateway.Application.Compliance;

/// <summary>
/// What a merchant is told when screening rejects a customer or a wallet before any money moves. Sanctions and wallet
/// findings are reported only as <c>ORDER_NOT_PERMITTED</c>, so the service does not tip off a customer who is under
/// suspicion; only limit, KYC and country reasons are shared.
/// </summary>
public static class ComplianceRejections
{
    public const string NotPermitted = "ORDER_NOT_PERMITTED";

    private static readonly HashSet<string> ShareableReasons =
        new(["KYC_REQUIRED", "KYC_LIMIT_EXCEEDED", "DAILY_LIMIT_EXCEEDED", "MONTHLY_LIMIT_EXCEEDED", "COUNTRY_NOT_SUPPORTED"], StringComparer.Ordinal);

    /// <summary>
    /// Does nothing unless <paramref name="decision"/> rejects, in which case it throws the error to show the merchant:
    /// not found for an unknown customer, the single shareable reason when every reason is shareable, and
    /// <see cref="NotPermitted"/> otherwise. <paramref name="subject"/> is "order" or "payment", for the message.
    /// </summary>
    public static void ThrowIfRejected(ComplianceDecision decision, string subject)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        if (decision.Outcome != ComplianceOutcome.Rejected)
        {
            return;
        }

        if (decision.Reasons.Contains("CUSTOMER_NOT_FOUND"))
        {
            throw new ResourceNotFoundException("CUSTOMER_NOT_FOUND", "The customer does not exist.");
        }

        var code = decision.Reasons.Count > 0 && decision.Reasons.All(ShareableReasons.Contains) ? decision.Reasons[0] : NotPermitted;
        throw new GatewayRuleException(code, $"This customer or destination cannot use the service for this {subject}.");
    }
}
