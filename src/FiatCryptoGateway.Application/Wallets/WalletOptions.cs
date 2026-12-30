using FiatCryptoGateway.Application.Payments;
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

    /// <summary>How often a minute one network address may move money in the sandbox, each step of adding some by card included.</summary>
    public int SandboxRequestsPerMinute { get; set; } = 30;

    /// <summary>The currencies a card can add money in: ISO 4217 codes, separated by commas. The person says which one their card is in.</summary>
    public string CardCurrencies { get; set; } = "USD,GBP,EUR,AUD,CAD";

    /// <summary>
    /// The countries whose cards add no money: ISO 3166 two-letter codes, separated by commas. India is one, because a visitor's wallet is
    /// filled with money from abroad only. A card whose country is not known adds none either.
    /// </summary>
    public string RefusedCardCountries { get; set; } = "IN";

    /// <summary>
    /// How much less than the market rate people get for the money on their card, in basis points (100 is 1%). It is part of the rate they are
    /// shown. A placeholder until there is an agreement with whoever exchanges the money.
    /// </summary>
    public int ExchangeMarginBasisPoints { get; set; } = 100;

    /// <summary>
    /// The fee for adding money, as a part of what goes into the wallet, in basis points (200 is 2%). It comes on top, and so does the GST on
    /// it (<c>Gateway:Pricing:GstBasisPoints</c>). A placeholder.
    /// </summary>
    public int FeeBasisPoints { get; set; } = 200;

    /// <summary>The least that can be added at once, in the wallet's currency.</summary>
    public decimal LeastAddedAtOnce { get; set; } = 500m;

    /// <summary>
    /// The most that can be added in a calendar month, in the wallet's currency. Months are those of India. Spending the money, or sending it
    /// back to the card, makes no new room.
    /// </summary>
    public decimal MostAddedInAMonth { get; set; } = 200_000m;

    /// <summary>For how many minutes the exchange rate and the fee that somebody was shown are held for them.</summary>
    public int OfferMinutes { get; set; } = 10;

    /// <summary>How often somebody can try to add money with a card in 24 hours, however it ends. It keeps stolen cards from being tried out here.</summary>
    public int MostCardTriesInADay { get; set; } = 10;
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
        else if (options.LeastAddedAtOnce <= 0 ||
                 options.LeastAddedAtOnce > Math.Min(options.MostItMayHold, options.MostAddedInAMonth) ||
                 decimal.Round(options.LeastAddedAtOnce, currency.Scale) != options.LeastAddedAtOnce ||
                 decimal.Round(options.MostAddedInAMonth, currency.Scale) != options.MostAddedInAMonth)
        {
            failures.Add(
                $"{WalletOptions.SectionName}:LeastAddedAtOnce must be more than 0 and no more than MostItMayHold and MostAddedInAMonth, " +
                $"and have at most {currency.Scale} decimal places, as MostAddedInAMonth must.");
        }

        CheckRange(options.SandboxRequestsPerMinute, 1, 1_000, nameof(options.SandboxRequestsPerMinute), failures);
        CheckRange(options.ExchangeMarginBasisPoints, 0, 2_000, nameof(options.ExchangeMarginBasisPoints), failures);
        CheckRange(options.FeeBasisPoints, 0, 2_000, nameof(options.FeeBasisPoints), failures);
        CheckRange(options.OfferMinutes, 1, 60, nameof(options.OfferMinutes), failures);
        CheckRange(options.MostCardTriesInADay, 1, 100, nameof(options.MostCardTriesInADay), failures);

        var currencies = RiskOptions.List(options.CardCurrencies).ToList();
        if (currencies.Count == 0 || currencies.Any(code => !catalog.Assets.Any(asset => asset.Kind == AssetKind.Fiat && asset.Id.Code == code)))
        {
            failures.Add($"{WalletOptions.SectionName}:CardCurrencies must be currencies the gateway supports, for example USD,GBP.");
        }

        if (RiskOptions.List(options.RefusedCardCountries).Any(code => code.Length != 2 || !code.All(char.IsAsciiLetterUpper)))
        {
            failures.Add($"{WalletOptions.SectionName}:RefusedCardCountries must be ISO 3166 two-letter codes such as IN, separated by commas.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void CheckRange(int value, int minimum, int maximum, string setting, List<string> failures)
    {
        if (value < minimum || value > maximum)
        {
            failures.Add($"{WalletOptions.SectionName}:{setting} must be from {minimum} to {maximum}.");
        }
    }
}
