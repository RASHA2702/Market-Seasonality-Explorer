using System.Globalization;
using System.Text;

namespace FiatCryptoGateway.Domain.Payouts;

/// <summary>
/// Compares the name a bank holds on an account, or a business is registered under, with the merchant's own name, to tell what is
/// the merchant's from what may be someone else's. It is a screening aid, not an identity check: with a
/// <see cref="NameMatch.Matched"/> name an account is paid into after the cooling-off period and a business needs no decision about
/// its name; with any other, both wait for a person.
/// <para>
/// Both names are put in capitals, stripped of accents and punctuation and split into words; words such as "Private",
/// "Limited" and "and" are ignored. Order does not matter ("Kumar Raj" is "Raj Kumar") and an initial matches a word that
/// starts with it ("R Kumar" is "Raj Kumar"). If every word of the shorter name is in the longer one, the names are the same
/// when they are the same length and similar otherwise; if at least half the words of the shorter name are, they are similar;
/// otherwise they are different.
/// </para>
/// </summary>
public static class NameMatcher
{
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
    {
        "AND", "THE", "PVT", "PRIVATE", "LTD", "LIMITED", "LLP", "INC", "CO", "COMPANY", "CORP", "CORPORATION",
    };

    public static NameMatch Compare(string merchantName, string otherName)
    {
        var merchant = Words(merchantName);
        var other = Words(otherName);
        if (merchant.Count == 0 || other.Count == 0)
        {
            return NameMatch.Different;
        }

        var (shorter, longer) = merchant.Count <= other.Count ? (merchant, other) : (other, merchant);
        var matched = CountMatches(shorter, longer);
        if (matched == shorter.Count)
        {
            return shorter.Count == longer.Count ? NameMatch.Matched : NameMatch.Similar;
        }

        return matched * 2 >= shorter.Count ? NameMatch.Similar : NameMatch.Different;
    }

    /// <summary>The words of a name that count: capitals, no accents or punctuation, none of the ignored words.</summary>
    private static List<string> Words(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return [];
        }

        var builder = new StringBuilder(name.Length);
        foreach (var character in name.Replace("M/S", " ", StringComparison.OrdinalIgnoreCase).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(character) ? char.ToUpperInvariant(character) : ' ');
        }

        return [.. builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => !Ignored.Contains(word))];
    }

    /// <summary>How many words of <paramref name="shorter"/> are matched, one to one, by a word of <paramref name="longer"/>: the same word first, then an initial.</summary>
    private static int CountMatches(List<string> shorter, List<string> longer)
    {
        var used = new bool[longer.Count];
        var matched = 0;
        var unmatched = new List<string>();
        foreach (var word in shorter)
        {
            var index = Unused(longer, used, candidate => candidate == word);
            if (index >= 0)
            {
                used[index] = true;
                matched++;
            }
            else
            {
                unmatched.Add(word);
            }
        }

        foreach (var word in unmatched)
        {
            var index = Unused(longer, used, candidate => IsInitialOf(word, candidate) || IsInitialOf(candidate, word));
            if (index >= 0)
            {
                used[index] = true;
                matched++;
            }
        }

        return matched;
    }

    private static int Unused(List<string> words, bool[] used, Func<string, bool> matches)
    {
        for (var index = 0; index < words.Count; index++)
        {
            if (!used[index] && matches(words[index]))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsInitialOf(string initial, string word) => initial.Length == 1 && word.Length > 1 && word[0] == initial[0];
}
