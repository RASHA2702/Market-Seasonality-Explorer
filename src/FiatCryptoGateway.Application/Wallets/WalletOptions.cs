using FiatCryptoGateway.Domain.Assets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>The rules of people's wallets that the licensed issuer or the law sets, so they are settings and not code.</summary>
public sealed class WalletOptions
{
    public const string SectionName = "Gateway:Wallet";

    /// <summary>The currency a wallet holds, an ISO 4217 code.</summary>
    public string Currency { get; set; } = "INR";

    /// <summary>The most a wallet may hold at any time, in that currency.</summary>
    public decimal MostItMayHold { get; set; } = 200_000m;

    /// <summary>How many days the app stays connected to a wallet it opened.</summary>
    public int SessionDays { get; set; } = 30;

    /// <summary>How often a minute one network address may open a test wallet or move test money.</summary>
    public int SandboxRequestsPerMinute { get; set; } = 30;
}

public sealed class WalletOptionsValidator(AssetCatalog catalog) : IValidateOptions<WalletOptions>
{
    public ValidateOptionsResult Validate(string? name, WalletOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        var currency = catalog.Assets.FirstOrDefault(asset => asset.Kind == AssetKind.Fiat && asset.Id.Code == options.Currency);
        if (currency is null)
        {
            failures.Add($"{WalletOptions.SectionName}:Currency must be a currency the gateway supports, for example INR.");
        }
        else if (options.MostItMayHold <= 0 || decimal.Round(options.MostItMayHold, currency.Scale) != options.MostItMayHold)
        {
            failures.Add(
                $"{WalletOptions.SectionName}:MostItMayHold must be more than 0 and have at most {currency.Scale} decimal places.");
        }

        if (options.SessionDays is < 1 or > 365)
        {
            failures.Add($"{WalletOptions.SectionName}:SessionDays must be from 1 to 365.");
        }

        if (options.SandboxRequestsPerMinute is < 1 or > 1000)
        {
            failures.Add($"{WalletOptions.SectionName}:SandboxRequestsPerMinute must be from 1 to 1000.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
