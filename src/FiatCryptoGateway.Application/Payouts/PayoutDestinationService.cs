using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Payouts;

public sealed class PayoutOptions
{
    public const string SectionName = "Gateway:Payouts";

    /// <summary>
    /// Hours a new destination waits before it can be paid into, so a merchant can notice and disable one it did not register
    /// (for example one added with a stolen API key).
    /// </summary>
    public int CoolingOffHours { get; set; } = 24;
}

public sealed class PayoutOptionsValidator : IValidateOptions<PayoutOptions>
{
    public ValidateOptionsResult Validate(string? name, PayoutOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.CoolingOffHours is < 0 or > 720
            ? ValidateOptionsResult.Fail("Payouts CoolingOffHours must be between 0 and 720.")
            : ValidateOptionsResult.Success;
    }
}

/// <summary>What a merchant may see of a destination's state; the holder's name and the screening stay with reviewers.</summary>
public static class PayoutDestinationView
{
    public static string Status(PayoutDestination destination, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return destination.Status switch
        {
            PayoutDestinationStatus.UnderReview => "UnderReview",
            PayoutDestinationStatus.Rejected => "NotAccepted",
            PayoutDestinationStatus.Disabled => "Disabled",
            _ when now < destination.UsableFrom => "CoolingOff",
            _ when destination.RetiredAt <= now => "Replaced",
            _ => "Active",
        };
    }
}

/// <summary>Registers, checks, reviews and withdraws the bank accounts and UPI addresses merchants are paid into.</summary>
public sealed partial class PayoutDestinationService(
    IPayoutDestinationStore store,
    IBeneficiaryDirectory directory,
    MerchantDirectory merchants,
    IOrderLocks locks,
    IOptions<PayoutOptions> options,
    TimeProvider time,
    ILogger<PayoutDestinationService> logger)
{
    /// <summary>
    /// Registers a bank account after checking its shape and asking the payout partner about it. One in the merchant's own
    /// name, with a clean screening, can be paid into after the cooling-off period; anything else waits for a reviewer.
    /// Registering the same account again returns it. A suspended merchant cannot register one.
    /// </summary>
    public Task<(PayoutDestination Destination, bool Created)> RegisterBankAccountAsync(
        string clientId,
        string merchantName,
        string? accountNumber,
        string? ifsc,
        string? label,
        CancellationToken cancellationToken)
    {
        if (!PayoutDestinationFormats.TryAccountNumber(accountNumber, out var number))
        {
            throw new GatewayRuleException("INVALID_PAYOUT_DESTINATION", "Not a valid bank account number: it has 9 to 18 digits.");
        }

        if (!PayoutDestinationFormats.TryIfsc(ifsc, out var code))
        {
            throw new GatewayRuleException("INVALID_PAYOUT_DESTINATION", "Not a valid IFSC code: four letters, a zero, then six letters or digits.");
        }

        return RegisterAsync(clientId, merchantName, BeneficiaryDetails.Bank(number, code), label, cancellationToken);
    }

    /// <summary>The same for a UPI address.</summary>
    public Task<(PayoutDestination Destination, bool Created)> RegisterUpiAddressAsync(
        string clientId,
        string merchantName,
        string? upiAddress,
        string? label,
        CancellationToken cancellationToken)
    {
        if (!PayoutDestinationFormats.TryUpiAddress(upiAddress, out var address))
        {
            throw new GatewayRuleException("INVALID_PAYOUT_DESTINATION", "Not a valid UPI address: a name, an at sign and the handle, like name@bank.");
        }

        return RegisterAsync(clientId, merchantName, BeneficiaryDetails.Upi(address), label, cancellationToken);
    }

    public async Task<IReadOnlyList<PayoutDestination>> ListAsync(string clientId, CancellationToken cancellationToken)
    {
        var payouts = await store.GetAsync(clientId, cancellationToken);
        return [.. payouts.Destinations.Reverse()];
    }

    /// <summary>The destination of <paramref name="kind"/> that the merchant is paid into now, if any.</summary>
    public async Task<PayoutDestination?> CurrentAsync(string clientId, PayoutDestinationKind kind, CancellationToken cancellationToken) =>
        (await store.GetAsync(clientId, cancellationToken)).Current(kind, time.GetUtcNow());

    /// <summary>One of this merchant's destinations, in any state; null when the merchant has none with that ID (another merchant's included).</summary>
    public async Task<PayoutDestination?> FindAsync(string clientId, Guid destinationId, CancellationToken cancellationToken) =>
        (await store.GetAsync(clientId, cancellationToken)).Find(destinationId);

    /// <summary>
    /// This merchant's destination that the payout partner knows as <paramref name="reference"/>, in any state (an approved one, if there
    /// are several); null when it is not one of this merchant's.
    /// </summary>
    public async Task<PayoutDestination?> FindByReferenceAsync(string clientId, string reference, CancellationToken cancellationToken) =>
        (await store.GetAsync(clientId, cancellationToken)).FindByReference(reference);

    /// <summary>The merchant withdraws one of its own destinations.</summary>
    public Task<PayoutDestination> DisableByMerchantAsync(string clientId, Guid destinationId, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, destinationId, (payouts, now) => payouts.Disable(destinationId, clientId, null, now), cancellationToken);

    public Task<IReadOnlyList<PayoutDestination>> ListForReviewAsync(CancellationToken cancellationToken) =>
        store.ListUnderReviewAsync(cancellationToken);

    public async Task<PayoutDestination> GetForReviewAsync(Guid destinationId, CancellationToken cancellationToken)
    {
        var owner = await OwnerAsync(destinationId, cancellationToken);
        return (await store.GetAsync(owner, cancellationToken)).Find(destinationId)!;
    }

    public async Task<PayoutDestination> ApproveAsync(Guid destinationId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        await ChangeAsync(
            await OwnerAsync(destinationId, cancellationToken),
            destinationId,
            (payouts, now) => payouts.Approve(destinationId, reviewer, reason ?? string.Empty, now),
            cancellationToken);

    public async Task<PayoutDestination> RejectAsync(Guid destinationId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        await ChangeAsync(
            await OwnerAsync(destinationId, cancellationToken),
            destinationId,
            (payouts, now) => payouts.Reject(destinationId, reviewer, reason ?? string.Empty, now),
            cancellationToken);

    /// <summary>A reviewer stops a destination being paid into, for example after new information. A reason is required.</summary>
    public async Task<PayoutDestination> DisableByReviewerAsync(Guid destinationId, string reviewer, string? reason, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new GatewayRuleException("REASON_REQUIRED", "Every review decision needs a reason.");
        }

        return await ChangeAsync(
            await OwnerAsync(destinationId, cancellationToken),
            destinationId,
            (payouts, now) => payouts.Disable(destinationId, reviewer, reason, now),
            cancellationToken);
    }

    private async Task<(PayoutDestination Destination, bool Created)> RegisterAsync(
        string clientId,
        string merchantName,
        BeneficiaryDetails details,
        string? label,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(merchantName);
        await merchants.RequireNotSuspendedAsync(clientId, "register a payout destination", cancellationToken);
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();

        // The partner is asked before the merchant's destinations are locked: nothing shared is touched while it answers.
        var check = await CheckAsync(details, merchantName, cancellationToken);
        await using (await locks.AcquireAsync(OrderLockKeys.Payouts(clientId), cancellationToken))
        {
            var payouts = await store.GetAsync(clientId, cancellationToken);
            var registered = payouts.Register(
                Guid.NewGuid(),
                check,
                merchantName,
                cleanLabel,
                actor: clientId,
                time.GetUtcNow(),
                TimeSpan.FromHours(options.Value.CoolingOffHours),
                out var created);
            if (created)
            {
                await store.SaveAsync(payouts, cancellationToken);
            }

            return (registered, created);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Fail closed: if the partner cannot be reached, nothing is registered, and the merchant is told to try again.")]
    private async Task<BeneficiaryCheck> CheckAsync(BeneficiaryDetails details, string merchantName, CancellationToken cancellationToken)
    {
        BeneficiaryCheck? check;
        try
        {
            check = await directory.CheckAsync(details, merchantName, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken) && exception is not GatewayRuleException)
        {
            LogCheckFailed(logger, details.Kind, exception);
            throw new GatewayRuleException(
                "PAYOUT_VERIFICATION_UNAVAILABLE", "The account could not be checked just now; nothing was registered. Try again later.");
        }

        if (check is null)
        {
            throw new GatewayRuleException(
                "PAYOUT_DESTINATION_NOT_VERIFIED", "The account could not be verified. Check the details and try again.");
        }

        if (check.Kind != details.Kind)
        {
            throw new InvalidOperationException("The payout partner answered for another kind of destination.");
        }

        return check;
    }

    private async Task<PayoutDestination> ChangeAsync(
        string clientId,
        Guid destinationId,
        Action<MerchantPayouts, DateTimeOffset> change,
        CancellationToken cancellationToken)
    {
        await using (await locks.AcquireAsync(OrderLockKeys.Payouts(clientId), cancellationToken))
        {
            var payouts = await store.GetAsync(clientId, cancellationToken);
            var destination = payouts.Find(destinationId)
                ?? throw new ResourceNotFoundException("PAYOUT_DESTINATION_NOT_FOUND", "The destination does not exist.");
            change(payouts, time.GetUtcNow());
            await store.SaveAsync(payouts, cancellationToken);
            return destination;
        }
    }

    private async Task<string> OwnerAsync(Guid destinationId, CancellationToken cancellationToken) =>
        await store.FindOwnerAsync(destinationId, cancellationToken)
            ?? throw new ResourceNotFoundException("PAYOUT_DESTINATION_NOT_FOUND", "The destination does not exist.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "The payout partner could not check a {Kind} destination; nothing was registered.")]
    private static partial void LogCheckFailed(ILogger logger, PayoutDestinationKind kind, Exception exception);
}
