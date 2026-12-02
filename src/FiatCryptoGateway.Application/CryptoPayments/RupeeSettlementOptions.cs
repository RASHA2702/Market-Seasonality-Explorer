using System.Globalization;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>
/// Settings for paying merchants in rupees (<c>Gateway:RupeeSettlement</c>). The payout networks' limits and charges here are
/// placeholders, not any bank's or the regulator's rules: they have to come from the partner bank before they mean anything.
/// </summary>
public sealed class RupeeSettlementOptions
{
    public const string SectionName = "Gateway:RupeeSettlement";

    /// <summary>The currency the merchant is paid in. The price of a payment settled this way has to be in it.</summary>
    public const string Currency = "INR";

    /// <summary>The networks in the order they are tried, each as <c>Rail:minimum-maximum:charge</c>, in rupees.</summary>
    internal const string DefaultRails = "Upi:1-100000:0, Imps:1-500000:5, Rtgs:200000-100000000:25, Neft:1-100000000:2";

    /// <summary>The gateway's margin on selling the stablecoin for rupees, taken once from the price (50 is 0.5%).</summary>
    public int SpreadBasisPoints { get; set; } = 50;

    /// <summary>
    /// The payout networks, most preferred first, as comma-separated <c>Rail:minimum-maximum:charge</c> items in rupees, for example
    /// <c>Upi:1-100000:0, Imps:1-500000:5</c>. Rails are <c>Upi</c>, <c>Imps</c>, <c>Neft</c> and <c>Rtgs</c>. The first whose limits hold what
    /// the merchant would be left with, after that network's own charge, is used. Setting it replaces the default.
    /// </summary>
    public string? Rails { get; set; }

    /// <summary>How long after a payout fails the gateway sends it again.</summary>
    public int PayoutRetryMinutes { get; set; } = 15;

    /// <summary>How many times a payout is sent, counting the first, before the gateway stops and a person decides.</summary>
    public int MaximumPayoutAttempts { get; set; } = 5;

    public TimeSpan PayoutRetryAfter => TimeSpan.FromMinutes(PayoutRetryMinutes);

    public RupeeSettlementPolicy ToPolicy()
    {
        var policy = new RupeeSettlementPolicy(Currency, SpreadBasisPoints, ParseRails(string.IsNullOrWhiteSpace(Rails) ? DefaultRails : Rails));
        policy.Validate();
        return policy;
    }

    internal static IReadOnlyList<PayoutRailRule> ParseRails(string text)
    {
        var rules = new List<PayoutRailRule>();
        foreach (var item in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length != 3 || !TryReadRail(parts[0], out var rail) || !TryReadLimits(parts[1], out var minimum, out var maximum) ||
                !TryReadAmount(parts[2], out var charge))
            {
                throw new GatewayRuleException("INVALID_SETTING", $"'{item}' is not a payout network: write Rail:minimum-maximum:charge, for example Upi:1-100000:0.");
            }

            rules.Add(new PayoutRailRule(rail, minimum, maximum, charge));
        }

        return rules.AsReadOnly();
    }

    /// <summary>A network by its name, in any case. A number is not a name, even one that happens to be a network's value.</summary>
    private static bool TryReadRail(string text, out PayoutRail rail)
    {
        foreach (var candidate in Enum.GetValues<PayoutRail>())
        {
            if (string.Equals(candidate.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                rail = candidate;
                return true;
            }
        }

        rail = default;
        return false;
    }

    /// <summary>Two amounts with a dash between them: the smallest and the largest a network takes.</summary>
    private static bool TryReadLimits(string text, out decimal minimum, out decimal maximum)
    {
        minimum = maximum = 0m;
        var limits = text.Split('-', StringSplitOptions.TrimEntries);
        return limits.Length == 2 && TryReadAmount(limits[0], out minimum) && TryReadAmount(limits[1], out maximum);
    }

    /// <summary>A plain number in rupees: digits and at most one decimal point, with no sign, exponent or separators.</summary>
    private static bool TryReadAmount(string text, out decimal amount) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);
}

public sealed class RupeeSettlementOptionsValidator(AssetCatalog catalog) : IValidateOptions<RupeeSettlementOptions>
{
    /// <summary>No payout network takes more than this, so a typing mistake in a limit is caught.</summary>
    private const decimal LargestLimit = 1_000_000_000_000m;

    public ValidateOptionsResult Validate(string? name, RupeeSettlementOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.PayoutRetryMinutes is < 1 or > 1_440)
        {
            failures.Add("Gateway:RupeeSettlement:PayoutRetryMinutes must be between 1 and 1440.");
        }

        if (options.MaximumPayoutAttempts is < 1 or > 20)
        {
            failures.Add("Gateway:RupeeSettlement:MaximumPayoutAttempts must be between 1 and 20.");
        }

        try
        {
            var policy = options.ToPolicy();
            var scale = catalog.Get(AssetId.Fiat(RupeeSettlementOptions.Currency)).Scale;
            foreach (var rule in policy.Rails)
            {
                if (decimal.Round(rule.MinimumAmount, scale) != rule.MinimumAmount || decimal.Round(rule.MaximumAmount, scale) != rule.MaximumAmount ||
                    decimal.Round(rule.Fee, scale) != rule.Fee)
                {
                    failures.Add($"Gateway:RupeeSettlement:Rails: {rule.Rail} has an amount with more than {scale} decimal places.");
                }

                if (rule.MaximumAmount > LargestLimit)
                {
                    failures.Add($"Gateway:RupeeSettlement:Rails: the {rule.Rail} maximum is more than any network takes.");
                }
            }
        }
        catch (GatewayRuleException exception)
        {
            failures.Add($"Gateway:RupeeSettlement is invalid: {exception.Message}");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// What a payout network's own code for a failure becomes in a payment's history. A merchant sees the reason, so it is one of a
/// few that say what to do and nothing about the gateway's partners.
/// </summary>
public static class PayoutFailureReasons
{
    public const string DestinationRejected = "PAYOUT_DESTINATION_REJECTED";
    public const string NetworkUnavailable = "PAYOUT_NETWORK_UNAVAILABLE";
    public const string LimitExceeded = "PAYOUT_LIMIT_EXCEEDED";
    public const string Failed = "PAYOUT_FAILED";

    public static string For(string? networkCode) => networkCode switch
    {
        "BENEFICIARY_RETURNED" or "ACCOUNT_CLOSED" or "INVALID_BENEFICIARY" => DestinationRejected,
        "NETWORK_TIMEOUT" or "NETWORK_UNAVAILABLE" => NetworkUnavailable,
        "LIMIT_EXCEEDED" => LimitExceeded,
        _ => Failed,
    };

    /// <summary>
    /// Whether a payout that failed for <paramref name="reason"/> is worth sending again without a person: the network being down, or a
    /// failure it did not explain, can pass. An account that sent the payout back, or a limit, does not change by waiting, so a
    /// person decides; so does any reason this list does not know.
    /// </summary>
    public static bool IsWorthRetrying(string? reason) => reason is NetworkUnavailable or Failed;
}
