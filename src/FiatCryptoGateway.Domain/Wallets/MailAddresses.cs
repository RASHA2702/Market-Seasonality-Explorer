using System.Text;
using System.Text.RegularExpressions;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>
/// The e-mail addresses people sign in with. One way of writing each: without spaces around it and in small letters, so that nobody has two
/// wallets because their phone began the address with a capital.
/// </summary>
public static partial class MailAddresses
{
    public const int MaxLength = 254;

    /// <summary>The address as the gateway keeps and compares it. Refuses what cannot be one.</summary>
    public static string Parse(string? text) =>
        TryParse(text) ?? throw new GatewayRuleException("INVALID_EMAIL", "Enter an email address, for example maya@example.com.");

    /// <summary>The address as the gateway keeps and compares it; null when this cannot be one.</summary>
    public static string? TryParse(string? text)
    {
        // Some letters that are not plain ones have a plain one as their small letter, such as the sign for kelvin: those are refused first.
        if (text?.Trim() is not { Length: <= MaxLength } typed || !Ascii.IsValid(typed))
        {
            return null;
        }

        var address = typed.ToLowerInvariant();
        return Address().IsMatch(address) ? address : null;
    }

    /// <summary>What comes after the @.</summary>
    public static string DomainOf(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address[(address.LastIndexOf('@') + 1)..];
    }

    // Deliberately simple: whether an address exists is found out by sending a code to it.
    [GeneratedRegex(@"\A[a-z0-9!#$%&'*+/=?^_`{|}~.-]{1,64}@(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
