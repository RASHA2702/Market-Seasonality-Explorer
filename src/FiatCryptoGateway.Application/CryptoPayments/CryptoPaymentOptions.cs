using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>Settings for payments the customer makes in crypto (<c>Gateway:CryptoPayments</c>).</summary>
public sealed class CryptoPaymentOptions
{
    public const string SectionName = "Gateway:CryptoPayments";

    /// <summary>The seven settlement stablecoins the sandbox knows, by default.</summary>
    internal const string DefaultAcceptedAssets =
        "USDC@ethereum,USDT@ethereum,USDC@polygon,USDT@polygon,USDC@solana,USDT@solana,USDT@tron";

    /// <summary>
    /// How long a customer has to send the crypto. Longer than a card payment's window, because a customer has to open a
    /// wallet and the network has to carry the transfer.
    /// </summary>
    public int PaymentWindowMinutes { get; set; } = 30;

    /// <summary>
    /// The assets customers may pay in, as comma-separated <c>SYMBOL@network</c> IDs. Setting it replaces the default.
    /// Each must be a crypto asset the gateway knows, and the merchant is paid on the same network.
    /// </summary>
    public string? AcceptedAssets { get; set; }

    /// <summary>
    /// How long after a payment expired the gateway still looks for a deposit at its address, to refund one that turns up
    /// late. After that, anything sent there is for a person to deal with.
    /// </summary>
    public int LateDepositWatchHours { get; set; } = 72;

    public TimeSpan PaymentWindow => TimeSpan.FromMinutes(PaymentWindowMinutes);

    public TimeSpan LateDepositWatch => TimeSpan.FromHours(LateDepositWatchHours);

    /// <summary>The accepted assets, each checked against the catalog. Throws <see cref="GatewayRuleException"/> for one that is not usable.</summary>
    public IReadOnlyList<Asset> ToAcceptedAssets(AssetCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var ids = (string.IsNullOrWhiteSpace(AcceptedAssets) ? DefaultAcceptedAssets : AcceptedAssets)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length == 0)
        {
            throw new GatewayRuleException("INVALID_SETTING", "At least one asset has to be accepted.");
        }

        var assets = new List<Asset>();
        foreach (var text in ids)
        {
            var asset = catalog.Get(AssetId.Parse(text));
            if (asset.Kind != AssetKind.Crypto || asset.Id.Network is null)
            {
                throw new GatewayRuleException("INVALID_SETTING", $"{text} is not a crypto asset on a network.");
            }

            if (assets.Any(known => known.Id == asset.Id))
            {
                throw new GatewayRuleException("INVALID_SETTING", $"{text} is listed twice.");
            }

            assets.Add(asset);
        }

        return assets.AsReadOnly();
    }
}

public sealed class CryptoPaymentOptionsValidator(AssetCatalog catalog) : IValidateOptions<CryptoPaymentOptions>
{
    public ValidateOptionsResult Validate(string? name, CryptoPaymentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.PaymentWindowMinutes is < 1 or > 1_440)
        {
            failures.Add("Gateway:CryptoPayments:PaymentWindowMinutes must be between 1 and 1440.");
        }

        if (options.LateDepositWatchHours is < 1 or > 24 * 90)
        {
            failures.Add("Gateway:CryptoPayments:LateDepositWatchHours must be between 1 and 2160.");
        }

        try
        {
            options.ToAcceptedAssets(catalog);
        }
        catch (Exception exception) when (exception is GatewayRuleException or ArgumentException)
        {
            failures.Add($"Gateway:CryptoPayments:AcceptedAssets is invalid: {exception.Message}");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
