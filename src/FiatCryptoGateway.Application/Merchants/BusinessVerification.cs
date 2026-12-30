using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>What a merchant may see of where its business stands; the registered name, what was found and why stay with reviewers.</summary>
public static class BusinessCheckView
{
    public static string Status(BusinessCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.Status switch
        {
            BusinessCheckStatus.UnderReview => "UnderReview",
            BusinessCheckStatus.Approved => "Verified",
            _ => "NotAccepted",
        };
    }
}

/// <summary>
/// Checks the businesses behind the merchants the gateway keeps. The merchant sends the number its business is registered under, the
/// verification company says what it knows about it, and a reviewer decides where that is not clear. The number goes to the company and
/// nowhere else: the gateway keeps a masked form.
/// </summary>
public sealed partial class BusinessVerification(MerchantRegistry registry, IBusinessVerifier verifier, TimeProvider time, ILogger<BusinessVerification> logger)
{
    private readonly OneAtATime<string> _checks = new();

    /// <summary>
    /// The merchant sends its business. One in the merchant's own name about which nothing is found is verified at once; any other waits
    /// for a reviewer. One the company does not know is refused, and the merchant can send another.
    /// </summary>
    public Task<BusinessCheck> SendAsync(string clientId, string? registrationNumber, CancellationToken cancellationToken)
    {
        var number = BusinessNumber.Read(registrationNumber);
        return _checks.DoAsync(
            clientId,
            "BUSINESS_CHECK_UNAVAILABLE",
            "Your business is being checked already. Wait a moment, then try again.",
            () => CheckAsync(clientId, number, cancellationToken));
    }

    private async Task<BusinessCheck> CheckAsync(string clientId, BusinessNumber number, CancellationToken cancellationToken)
    {
        var asking = await registry.GetAsync(clientId, cancellationToken);
        asking.EnsureCanSendBusiness(time.GetUtcNow());

        // The company is asked before the merchant is locked: nothing shared is touched while it answers.
        var report = await AskAsync(clientId, number, asking.Details.Name, cancellationToken);
        if (report is null)
        {
            await registry.ChangeAsync(clientId, (merchant, now) => merchant.NoteBusinessNotFound(number, now), cancellationToken);
            throw new GatewayRuleException("BUSINESS_NOT_FOUND", "No open business is registered under that number. Check it and try again.");
        }

        var changed = await registry.ChangeAsync(
            clientId, (merchant, now) => merchant.SendBusiness(Guid.NewGuid(), number, report, now), cancellationToken);
        return changed.Business!;
    }

    /// <summary>A reviewer accepts the business that is waiting. A reason is required.</summary>
    public Task<Merchant> ApproveAsync(string clientId, Guid checkId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        registry.ChangeAsync(clientId, (merchant, now) => merchant.ApproveBusiness(checkId, reviewer, reason, now), cancellationToken);

    /// <summary>A reviewer refuses the business that is waiting. A reason is required.</summary>
    public Task<Merchant> RejectAsync(string clientId, Guid checkId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        registry.ChangeAsync(clientId, (merchant, now) => merchant.RejectBusiness(checkId, reviewer, reason, now), cancellationToken);

    /// <summary>A reviewer takes an approval back, of a merchant that is not active and on the standard limits. A reason is required.</summary>
    public Task<Merchant> RevokeApprovalAsync(string clientId, Guid checkId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        registry.ChangeAsync(clientId, (merchant, now) => merchant.RevokeBusinessApproval(checkId, reviewer, reason, now), cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Fail closed: if the verification company cannot be reached, nothing is verified, and the merchant is told to try again.")]
    private async Task<BusinessReport?> AskAsync(string clientId, BusinessNumber number, string merchantName, CancellationToken cancellationToken)
    {
        try
        {
            return await verifier.CheckAsync(number, merchantName, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken) && exception is not GatewayRuleException)
        {
            LogNoAnswer(logger, clientId, exception);
            throw new GatewayRuleException(
                "BUSINESS_CHECK_UNAVAILABLE", "The business could not be checked just now, and nothing was kept. Try again later.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The verification company could not check the business of merchant {ClientId}; nothing was kept.")]
    private static partial void LogNoAnswer(ILogger logger, string clientId, Exception exception);
}
