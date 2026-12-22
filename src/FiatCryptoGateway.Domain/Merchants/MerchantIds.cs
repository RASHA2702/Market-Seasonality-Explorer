using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FiatCryptoGateway.Domain.Merchants;

/// <summary>What a merchant kept by the gateway can be called: its ID in the API and the books, and the name customers see.</summary>
public static partial class MerchantIds
{
    public const int MaxNameLength = 100;

    public const string IdRule =
        "3 to 64 characters: lowercase letters, digits and hyphens, starting with a letter and ending with a letter or a digit";

    public static bool IsValid(string? clientId) => clientId is not null && IdPattern().IsMatch(clientId);

    /// <summary>
    /// Names the gateway uses for itself or its simulated partners, so that nothing a merchant does can be taken in a log or a
    /// history for the gateway's own doing, and a word that already means something else in the reviewer's API.
    /// </summary>
    public static bool IsReserved(string clientId)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        return clientId is "gateway" or "system" or "owing" ||
            clientId.StartsWith("gateway-", StringComparison.Ordinal) ||
            clientId.StartsWith("sandbox-", StringComparison.Ordinal);
    }

    /// <summary>1 to 100 characters that a person can read (<see cref="IsReadable"/>).</summary>
    public static bool IsValidName(string? name) => IsReadable(name, MaxNameLength);

    /// <summary>
    /// Whether people see all of this text, as it is: 1 to <paramref name="maxLength"/> characters, with no space before or after.
    /// Characters that are invisible or turn the text around are refused, because they can make one thing look like another; the
    /// two joiners that some Indian scripts are written with are allowed.
    /// </summary>
    public static bool IsReadable(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > maxLength || text != text.Trim())
        {
            return false;
        }

        foreach (var character in text.EnumerateRunes())
        {
            // Half of a two-part character is read as the replacement character, which no real text contains either.
            var isBroken = character == Rune.ReplacementChar;
            var isJoiner = character.Value is 0x200C or 0x200D;
            var isUnseen = Rune.GetUnicodeCategory(character) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;
            if (isBroken || (isUnseen && !isJoiner))
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9-]{1,62}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
