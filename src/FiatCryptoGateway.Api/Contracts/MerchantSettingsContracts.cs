using System.Text.Json.Serialization;
using FiatCryptoGateway.Domain.Merchants;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>A new API key. The label is the merchant's own and optional.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateMerchantKeyRequest(string? Label);

/// <summary>Where notifications go, or where customers return to: a whole web address, starting with https://.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MerchantUrlRequest(string? Url);

/// <summary>
/// One of the merchant's own API keys: how to tell it apart (its last four characters), and never the key. <c>RevokedBy</c> is
/// <c>Merchant</c>, or <c>Gateway</c> when staff did it.
/// </summary>
public sealed record MerchantKeyResponse(
    Guid KeyId, string EndsWith, string? Label, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt, string? RevokedBy)
{
    public static MerchantKeyResponse From(MerchantApiKey key, string clientId)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new MerchantKeyResponse(
            key.KeyId,
            key.Hint,
            key.Label,
            key.CreatedAt,
            key.LastUsedAt,
            key.RevokedAt,
            key.RevokedBy is null ? null : key.RevokedBy == clientId ? "Merchant" : "Gateway");
    }
}

/// <summary>A key just made. <c>ApiKey</c> is the key itself, shown this once: the gateway keeps only its hash.</summary>
public sealed record CreatedMerchantKeyResponse(string ApiKey, MerchantKeyResponse Key);

/// <summary>Where a merchant's notifications go, since when, and since when they are signed with the secret they are signed with now.</summary>
public sealed record MerchantWebhookResponse(string Url, DateTimeOffset SetAt, DateTimeOffset SecretSetAt)
{
    public static MerchantWebhookResponse? From(MerchantWebhook? webhook) =>
        webhook is null ? null : new MerchantWebhookResponse(webhook.Url, webhook.SetAt, webhook.SecretSetAt);
}

/// <summary>
/// The webhook as it is now. <c>Secret</c> is what notifications are signed with, shown this once, when it was made just now; null when
/// the merchant had one, which stays.
/// </summary>
public sealed record MerchantWebhookSetResponse(MerchantWebhookResponse Webhook, string? Secret)
{
    public static MerchantWebhookSetResponse From((Merchant Merchant, string? Secret) set) =>
        new(MerchantWebhookResponse.From(set.Merchant.Webhook)!, set.Secret);
}

/// <summary>Where the checkout sends the merchant's customers back to from now on.</summary>
public sealed record MerchantReturnUrlResponse(string ReturnUrl);

/// <summary>
/// A merchant's webhook as a reviewer sees it: the site it is on and not the rest, which can be a password in all but name. The times
/// are null for a merchant in the gateway's settings.
/// </summary>
public sealed record ReviewMerchantWebhookResponse(string Site, DateTimeOffset? SetAt, DateTimeOffset? SecretSetAt)
{
    public static ReviewMerchantWebhookResponse? From(MerchantWebhook? webhook) =>
        webhook is null ? null : new ReviewMerchantWebhookResponse(MerchantUrls.SiteOf(webhook.Url), webhook.SetAt, webhook.SecretSetAt);
}
