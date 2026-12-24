namespace FiatCryptoGateway.Domain.Merchants;

/// <summary>The web addresses a merchant sets itself: where its notifications go, and where the checkout sends its customers back to.</summary>
public static class MerchantUrls
{
    public const int MaxLength = 1_000;

    /// <summary>
    /// The address in the one form it is kept, compared and shown in: plain ASCII, so that a name that only looks like another one is
    /// seen for what it is. Refused with <c>INVALID_URL</c> unless it is an https address with the name of a site. With
    /// <paramref name="local"/>, for a gateway someone runs on their own machine, http and any host will do.
    /// </summary>
    public static string Check(string? url, bool local)
    {
        // Every rule is about the form that is kept. Digits of another script are plain ones there, so what was given as a name can turn
        // out to be the number of a machine.
        var kept = InPlainAscii(url?.Trim());
        if (kept is null || !(kept.Scheme == Uri.UriSchemeHttps || (local && kept.Scheme == Uri.UriSchemeHttp)))
        {
            throw Refused(local ? "Give the whole web address, starting with https:// or http://." : "Give the whole web address, starting with https://.");
        }

        if (kept.UserInfo.Length > 0)
        {
            throw Refused("Leave the user name and the password out of the web address.");
        }

        if (!local && !(kept.HostNameType == UriHostNameType.Dns && kept.Host.TrimEnd('.').Contains('.', StringComparison.Ordinal)))
        {
            throw Refused("The web address needs the name of a site on the internet, such as shop.example.com.");
        }

        return kept.AbsoluteUri.Length <= MaxLength ? kept.AbsoluteUri : throw Refused($"A web address has at most {MaxLength} characters.");
    }

    /// <summary>
    /// The site a web address is on, without the rest, for whoever may not see all of it: what comes after can be a password in all but
    /// name.
    /// </summary>
    public static string SiteOf(string url) => new Uri(url).GetLeftPart(UriPartial.Authority);

    /// <summary>Null when it is no whole address, or has a name that no site can have.</summary>
    private static Uri? InPlainAscii(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            !Uri.TryCreate(text, UriKind.Absolute, out var given))
        {
            return null;
        }

        try
        {
            return new UriBuilder(given) { Host = given.IdnHost }.Uri;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static GatewayRuleException Refused(string why) => new("INVALID_URL", why);
}
