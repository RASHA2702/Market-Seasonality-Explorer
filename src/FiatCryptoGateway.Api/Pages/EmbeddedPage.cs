using System.Security.Cryptography;
using System.Text.Encodings.Web;
using FiatCryptoGateway.Api.Checkout;

namespace FiatCryptoGateway.Api.Pages;

/// <summary>
/// A page that is one file of the build. The style and the script that the gateway's pages share are put into it, so that all of them
/// make elements and hold a session in the same way. The page itself holds no data: everything comes from the API, for whoever signed in.
/// </summary>
internal sealed class EmbeddedPage(string file)
{
    private readonly Lazy<string> _template = new(() => Read(file)
        .Replace("/* __COMMON_STYLE__ */", Read("Common.css"), StringComparison.Ordinal)
        .Replace("/* __COMMON_SCRIPT__ */", Read("Common.js"), StringComparison.Ordinal));

    /// <summary>
    /// Shows the page with its placeholders filled in. Nothing runs but its own style and script, and no form of it ever submits by
    /// itself: the page sends everything through the API, so a password typed into a form can never end up in an address bar or a
    /// server's log.
    /// </summary>
    public IResult Show(HttpResponse response, params (string Placeholder, string Value)[] values)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(values);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        CheckoutPage.ApplySecurityHeaders(response, nonce, formAction: "'none'");
        var html = _template.Value.Replace("__NONCE__", nonce, StringComparison.Ordinal);
        foreach (var (placeholder, value) in values)
        {
            html = html.Replace(placeholder, HtmlEncoder.Default.Encode(value), StringComparison.Ordinal);
        }

        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static string Read(string file)
    {
        using var stream = typeof(EmbeddedPage).Assembly.GetManifestResourceStream(file)
            ?? throw new InvalidOperationException($"{file} is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
