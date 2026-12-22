using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>What the gateway needs to know about a merchant to take, judge and settle its payments, wherever the merchant is kept.</summary>
/// <param name="ClientId">Its ID in the API and the books.</param>
/// <param name="Name">The name customers see.</param>
/// <param name="Tier">The limits its payments are judged by.</param>
/// <param name="Terms">Its own fees and payout schedule.</param>
/// <param name="CheckoutReturnUrl">Where the checkout sends its customers back to.</param>
/// <param name="Status">Whether it may take payments. A merchant in the settings always may: it is stopped by taking it out.</param>
public sealed record MerchantProfile(
    string ClientId,
    string Name,
    MerchantTier Tier,
    MerchantTerms Terms,
    Uri? CheckoutReturnUrl = null,
    MerchantStatus Status = MerchantStatus.Active);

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
/// their own, as in most tests). The API always says: its merchants are the ones in its settings and the ones it keeps itself.
/// </summary>
public sealed class AnyMerchant(IOptions<RiskOptions> risk) : IConfiguredMerchants
{
    /// <summary>None can be listed, because any ID is one.</summary>
    public IReadOnlyList<MerchantProfile> All => [];

    public MerchantProfile? Find(string clientId) => new(clientId, clientId, risk.Value.TierOf(clientId), MerchantTerms.Standard);

    public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
}

/// <summary>
/// Who the gateway's merchants are and how each is treated: the ones in its settings and the ones it keeps itself. Everything that
/// needs to know something about a merchant asks here, so that it does not matter where the merchant is kept. A change staff make to
/// a merchant counts from the next question on, on every instance.
/// </summary>
public sealed class MerchantDirectory(IConfiguredMerchants configured, IMerchantStore kept)
{
    /// <summary>The merchant, or null when the gateway does not know it: for example one taken out of the settings since.</summary>
    public async Task<MerchantProfile?> FindAsync(string clientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        cancellationToken.ThrowIfCancellationRequested();
        return configured.Find(clientId) ?? (await kept.FindDetailsAsync([clientId], cancellationToken)).Select(Profile).SingleOrDefault();
    }

    /// <summary>
    /// The merchant, when it may do new business: be quoted a price, create an order or a payment in crypto, or have a customer start
    /// to pay. Refused while its account is being set up, once it is suspended, and when the gateway does not know it.
    /// </summary>
    public async Task<MerchantProfile> RequireActiveAsync(string clientId, CancellationToken cancellationToken)
    {
        var merchant = await FindAsync(clientId, cancellationToken);
        return merchant is { Status: MerchantStatus.Active }
            ? merchant
            : throw new GatewayRuleException(
                "MERCHANT_NOT_ACTIVE",
                merchant?.Status switch
                {
                    MerchantStatus.Onboarding => "This merchant account is still being set up, so it cannot take payments yet.",
                    MerchantStatus.Suspended => "This merchant account is suspended, so it cannot take new payments.",
                    _ => "The gateway has no merchant with this ID, so it cannot take payments.",
                });
    }

    /// <summary>
    /// Refuses a suspended merchant, or one the gateway does not know, a change to where it is paid. A merchant still being set up may
    /// make it, to be ready when it starts. <paramref name="change"/> completes "it cannot ...".
    /// </summary>
    public async Task RequireNotSuspendedAsync(string clientId, string change, CancellationToken cancellationToken)
    {
        if (await FindAsync(clientId, cancellationToken) is not { } merchant)
        {
            throw new GatewayRuleException("MERCHANT_NOT_ACTIVE", $"The gateway has no merchant with this ID, so it cannot {change}.");
        }

        if (merchant.Status == MerchantStatus.Suspended)
        {
            throw new GatewayRuleException("MERCHANT_SUSPENDED", $"This merchant account is suspended, so it cannot {change}.");
        }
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

    /// <summary>
    /// The name of each merchant asked for (<see cref="NameAsync"/>), for a list that shows many merchants. The storage is asked once,
    /// however many there are.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(IEnumerable<string> clientIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        var names = clientIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => configured.Find(id)?.Name, StringComparer.Ordinal);
        var notInSettings = names.Where(name => name.Value is null).Select(name => name.Key).ToList();
        foreach (var merchant in await kept.FindDetailsAsync(notInSettings, cancellationToken))
        {
            names[merchant.ClientId] = merchant.Name;
        }

        return names.ToDictionary(name => name.Key, name => name.Value ?? name.Key, StringComparer.Ordinal);
    }

    private static MerchantProfile Profile(MerchantDetails merchant) =>
        new(
            merchant.ClientId,
            merchant.Name,
            merchant.Tier,
            new MerchantTerms(merchant.Fees, merchant.Schedule),
            merchant.ReturnUrl is { } url ? new Uri(url) : null,
            merchant.Status);
}

/// <summary>
/// Where each merchant's notifications go: what the settings say for a merchant that is written there, and what the merchant set itself
/// for one the gateway keeps. Only the settings are trusted to name a place that is not on the internet.
/// </summary>
public sealed class MerchantWebhookTargets(
    IConfiguredMerchants configured, IMerchantStore kept, SecretProtector secrets, IOptions<MerchantSettingsOptions> options) : IMerchantWebhookTargets
{
    public async Task<MerchantWebhookTarget?> FindAsync(string clientId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (configured.Find(clientId) is not null)
        {
            return configured.WebhookTarget(clientId);
        }

        return await kept.FindWebhookAsync(clientId, cancellationToken) is { } webhook
            ? new MerchantWebhookTarget(
                new Uri(webhook.Url),
                secrets.Reveal(webhook.Secret, MerchantSecrets.Webhook(clientId)),
                OnTheInternetOnly: !options.Value.AllowLocalUrls)
            : null;
    }
}
