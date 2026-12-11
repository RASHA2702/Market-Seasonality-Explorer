using System.Text.RegularExpressions;

namespace FiatCryptoGateway.Domain.Payments;

/// <summary>
/// What the merchant's own words, kept as evidence (a refund's reason, the answer to a dispute), may hold: plain text, and never
/// a card number. The database refuses a card number in them too.
/// </summary>
internal static partial class MerchantText
{
    /// <summary>
    /// Whether <paramref name="text"/> is plain text (line breaks and tabs allowed, other control characters not) with no card
    /// number in it: a run of 13 or more digits, with or without single spaces or hyphens between them, is taken for one.
    /// </summary>
    public static bool IsPlainWithoutCardNumber(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return !text.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')) && !CardNumberPattern().IsMatch(text);
    }

    [GeneratedRegex("[0-9]([ -]?[0-9]){12}", RegexOptions.CultureInvariant)]
    private static partial Regex CardNumberPattern();
}
