using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>
/// What the gateway needs to know about a merchant to take, judge and settle its payments, wherever the merchant is kept.
/// <paramref name="Name"/> is the name customers see; <paramref name="CheckoutReturnUrl"/> is where the checkout sends them back to.
/// </summary>
public sealed record MerchantProfile(string ClientId, string Name, MerchantTier Tier, MerchantTerms Terms, Uri? CheckoutReturnUrl = null);

/// <summary>The merchants written in the gateway's settings. They are known when it starts and do not change while it runs.</summary>
public interface IConfiguredMerchants
{
    /// <summary>Every merchant in the settings, in the order they are written there.</summary>
    IReadOnlyList<MerchantProfile> All { get; }

    /// <summary>The merchant, or null when the settings have none with this ID (matched exactly).</summary>
    MerchantProfile? Find(string clientId);

    /// <summary>Where the merchant's notifications go and the secret they are signed with; null when it has no webhook.</summary>
    MerchantWebhookTarget? WebhookTarget(string clientId);
}

/// <summary>
/// Takes any ID for a merchant on the gateway's standard rules, for a host that does not say who its merchants are (the services on
/// their own, as in most tests). The API always says: its merchants are the ones in its settings.
/// </summary>
public sealed class AnyMerchant(IOptions<RiskOptions> risk) : IConfiguredMerchants
{
    /// <summary>None can be listed, because any ID is one.</summary>
    public IReadOnlyList<MerchantProfile> All => [];

    public MerchantProfile? Find(string clientId) => new(clientId, clientId, risk.Value.TierOf(clientId), MerchantTerms.Standard);

    public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
}

/// <summary>
/// Who the gateway's merchants are and how each is treated. Everything that needs to know something about a merchant asks here, so
/// that it does not matter where the merchant is kept.
/// </summary>
public sealed class MerchantDirectory(IConfiguredMerchants configured)
{
    /// <summary>The merchant, or null when the gateway does not know it: for example one taken out of the settings since.</summary>
    public Task<MerchantProfile?> FindAsync(string clientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(configured.Find(clientId));
    }

    /// <summary>The merchant's own terms; the gateway's standard rules for a merchant it does not know.</summary>
    public async Task<MerchantTerms> TermsAsync(string clientId, CancellationToken cancellationToken) =>
        (await FindAsync(clientId, cancellationToken))?.Terms ?? MerchantTerms.Standard;

    /// <summary>The limits the merchant is on; the standard ones for a merchant the gateway does not know.</summary>
    public async Task<MerchantTier> TierAsync(string clientId, CancellationToken cancellationToken) =>
        (await FindAsync(clientId, cancellationToken))?.Tier ?? MerchantTier.Standard;

    /// <summary>The name customers see for the merchant; its ID when the gateway does not know it.</summary>
    public async Task<string> NameAsync(string clientId, CancellationToken cancellationToken) =>
        (await FindAsync(clientId, cancellationToken))?.Name ?? clientId;

    /// <summary>The name of each merchant asked for (<see cref="NameAsync"/>), for a list that shows many merchants.</summary>
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(IEnumerable<string> clientIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var clientId in clientIds.Distinct(StringComparer.Ordinal))
        {
            names[clientId] = await NameAsync(clientId, cancellationToken);
        }

        return names;
    }
}

/// <summary>Each merchant's webhook, wherever the merchant is kept.</summary>
public sealed class MerchantWebhookTargets(IConfiguredMerchants configured) : IMerchantWebhookTargets
{
    public Task<MerchantWebhookTarget?> FindAsync(string clientId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(configured.WebhookTarget(clientId));
    }
}
