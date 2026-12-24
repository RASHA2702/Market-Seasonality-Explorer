using FiatCryptoGateway.Domain;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>Reads one of an enumeration's names from a request.</summary>
internal static class EnumNames
{
    /// <summary>One of the enumeration's names, in any case and with or without spaces around it, and nothing else.</summary>
    public static T Parse<T>(string field, string text)
        where T : struct, Enum
    {
        // By name only: Enum.TryParse would also take numbers and lists of names.
        var named = Enum.GetValues<T>().Where(value => string.Equals(value.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count == 1
            ? named[0]
            : throw new GatewayRuleException(
                "INVALID_REQUEST", $"{field} must be one of {string.Join(", ", Enum.GetNames<T>().Select(name => $"\"{name}\""))}.");
    }
}
