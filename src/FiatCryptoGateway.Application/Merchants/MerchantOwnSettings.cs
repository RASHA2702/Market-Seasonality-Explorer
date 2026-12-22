using System.Buffers.Text;
using System.Security.Cryptography;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>What merchants may set up themselves. Section <c>Gateway:MerchantSettings</c>.</summary>
public sealed class MerchantSettingsOptions
{
    public const string SectionName = "Gateway:MerchantSettings";

    /// <summary>
    /// For trying the gateway out on your own machine: a merchant's URLs may then be http, and its notifications may go to what is not on
    /// the internet, such as http://localhost:9000/hooks.
    /// </summary>
    public bool AllowLocalUrls { get; set; }
}

/// <summary>
/// Refuses local URLs on a gateway that others can reach: a merchant could then make it call what is open to the gateway and to
/// nobody outside.
/// </summary>
public sealed class MerchantSettingsOptionsValidator(IOptions<CheckoutOptions> checkout) : IValidateOptions<MerchantSettingsOptions>
{
    public ValidateOptionsResult Validate(string? name, MerchantSettingsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AllowLocalUrls && !IsThisMachine()
            ? ValidateOptionsResult.Fail(
                $"{MerchantSettingsOptions.SectionName}:AllowLocalUrls is only for a gateway on your own machine, and " +
                $"{CheckoutOptions.SectionName}:BaseUrl says that this one is somewhere else. Turn it off.")
            : ValidateOptionsResult.Success;
    }

    private bool IsThisMachine()
    {
        try
        {
            return checkout.Value.BaseUrl is { IsAbsoluteUri: true, IsLoopback: true };
        }
        catch (OptionsValidationException)
        {
            return true; // Reported by the checkout's own check, not twice.
        }
    }
}

/// <summary>
/// The secrets the gateway makes for merchants' notifications: 256 random bits behind a prefix that says what it is and that it is for
/// testing. The whole of it, prefix included, is the key of the signature.
/// </summary>
public static class MerchantWebhookSecrets
{
    public const string Prefix = "gws_test_";
    private const int RandomBytes = 32;

    public static string New() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomBytes));
}

/// <summary>
/// What a merchant sets itself, besides its API keys (<see cref="MerchantRegistry"/>): where its notifications go, and where the checkout
/// sends its customers back to. Staff can take either away (<see cref="MerchantRegistry"/>) and never set it.
/// </summary>
public sealed class MerchantOwnSettings(MerchantRegistry registry, SecretProtector secrets, IOptions<MerchantSettingsOptions> options)
{
    /// <summary>
    /// Sends the merchant's notifications to <paramref name="url"/> from now on. <c>Secret</c> is what they are signed with when that
    /// was made just now: it is returned here and kept only encrypted. It is null when the merchant had one, which stays.
    /// </summary>
    public async Task<(Merchant Merchant, string? Secret)> SetWebhookAsync(string clientId, string? url, CancellationToken cancellationToken)
    {
        var plain = MerchantUrls.Check(url, options.Value.AllowLocalUrls);
        string? made = null;
        var merchant = await registry.ChangeAsync(
            clientId,
            (merchant, now) =>
            {
                made = merchant.Webhook is null ? MerchantWebhookSecrets.New() : null;
                merchant.SetWebhook(Guid.NewGuid(), plain, made is null ? null : Protect(clientId, made), now);
            },
            cancellationToken);
        return (merchant, made);
    }

    /// <summary>Gives the merchant another secret for its notifications, which are signed with it from now on. It is returned here and kept only encrypted.</summary>
    public async Task<(Merchant Merchant, string Secret)> ReplaceWebhookSecretAsync(string clientId, CancellationToken cancellationToken)
    {
        var made = MerchantWebhookSecrets.New();
        var merchant = await registry.ChangeAsync(
            clientId, (merchant, now) => merchant.ReplaceWebhookSecret(Guid.NewGuid(), Protect(clientId, made), now), cancellationToken);
        return (merchant, made);
    }

    public Task<Merchant> RemoveWebhookAsync(string clientId, CancellationToken cancellationToken) =>
        registry.ChangeAsync(clientId, (merchant, now) => merchant.RemoveWebhook(clientId, null, now), cancellationToken);

    /// <summary>Sends customers back to <paramref name="url"/> from the checkout, from now on.</summary>
    public Task<Merchant> SetReturnUrlAsync(string clientId, string? url, CancellationToken cancellationToken)
    {
        var plain = MerchantUrls.Check(url, options.Value.AllowLocalUrls);
        return registry.ChangeAsync(clientId, (merchant, now) => merchant.SetReturnUrl(plain, now), cancellationToken);
    }

    public Task<Merchant> RemoveReturnUrlAsync(string clientId, CancellationToken cancellationToken) =>
        registry.ChangeAsync(clientId, (merchant, now) => merchant.RemoveReturnUrl(clientId, null, now), cancellationToken);

    private string Protect(string clientId, string secret) => secrets.Protect(secret, MerchantSecrets.Webhook(clientId));
}
