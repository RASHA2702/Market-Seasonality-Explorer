using System.Net;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The merchants' own page, and what it shares with the reviewers' console.</summary>
public sealed partial class MerchantPageTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task APage_OpensForAnyone_AndRunsNothingButItsOwnStyleAndScript(string path)
    {
        using var browser = factory.CreateClient();

        using var response = await browser.GetAsync(new Uri(path, UriKind.Relative));
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal((HttpStatusCode.OK, "text/html; charset=utf-8"), (response.StatusCode, response.Content.Headers.ContentType!.ToString()));
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = CheckoutHosts.NonceInPolicy(policy);
        Assert.NotEmpty(nonce);
        Assert.All(["default-src 'none'", "form-action 'none'", "frame-ancestors 'none'", "connect-src 'self'"], rule => Assert.Contains(rule, policy, StringComparison.Ordinal));
        Assert.Single(Regex.Matches(page, $"<script nonce=\"{Regex.Escape(nonce)}\">"));
        Assert.Single(Regex.Matches(page, $"<style nonce=\"{Regex.Escape(nonce)}\">"));
        Assert.Equal((1, 1), (Regex.Count(page, "<script"), Regex.Count(page, "<style")));
        Assert.DoesNotMatch("\\s(style|on[a-z]+)=\"", page);            // the policy above would block it without a word
        Assert.DoesNotMatch("(src|href|action)=\"(https?:)?//", page);  // nothing from, or sent to, another site
        Assert.DoesNotMatch("__[A-Z_]+__", page);                       // every placeholder is filled in
        Assert.Contains("const Page = (() => {", page, StringComparison.Ordinal);
        Assert.Contains("[hidden] { display: none !important; }", page, StringComparison.Ordinal);

        using var again = await browser.GetAsync(new Uri(path, UriKind.Relative));
        Assert.NotEqual(nonce, CheckoutHosts.NonceInPolicy(again.Headers.GetValues("Content-Security-Policy").Single()));
    }

    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task APage_KeepsItsSessionInMemory_AndNeverReadsTextAsHtml(string path)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));

        foreach (var never in new[] { "localStorage", "sessionStorage", "indexedDB", "document.cookie", "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(" })
        {
            Assert.DoesNotContain(never, page, StringComparison.Ordinal);
        }

        Assert.Equal(2, Regex.Count(page, "\\bfetch\\("));              // asking the API, and signing out
        Assert.Equal(2, Regex.Count(page, "credentials: 'omit'"));
        Assert.Equal(2, Regex.Count(page, "redirect: 'error'"));
        Assert.Equal(2, Regex.Count(page, "cache: 'no-store'"));
    }

    [Theory]
    [InlineData("/merchant", "/v1/account", 13)]
    [InlineData("/review", "", 28)]
    public async Task APage_AsksOnlyForWhatTheApiHas(string path, string prefix, int atLeast)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(route => route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(method => $"{method} {RouteParameter().Replace(route.RoutePattern.RawText!.TrimEnd('/'), "{}")}") ?? [])
            .ToHashSet(StringComparer.Ordinal);

        var calls = Call().Matches(page)
            .Select(call =>
            {
                var address = call.Groups["start"].Value + (call.Groups["end"].Success ? "{}" + call.Groups["end"].Value : string.Empty);
                var whole = (call.Groups["how"].Value == "api" ? prefix : string.Empty) + address.Split('?')[0];
                var method = call.Groups["how"].Value.EndsWith("Session", StringComparison.Ordinal) ? "POST" : call.Groups["method"].Success ? call.Groups["method"].Value : "GET";
                return $"{method} {whole}";
            })
            .Concat(Decision().Matches(page).Select(decision => $"POST {decision.Groups["start"].Value}{{}}{decision.Groups["end"].Value}"))
            .ToList();

        Assert.True(calls.Count >= atLeast, $"The test found only {calls.Count} calls in {path}: {string.Join(", ", calls)}");
        Assert.All(calls, call => Assert.Contains(call, routes));
    }

    [Fact]
    public async Task ThePage_HoldsNothingOfAnyMerchant_AndTellsAPasswordManagerWhatEachFieldIs()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.DoesNotContain(kept.Id, page, StringComparison.Ordinal);
        Assert.DoesNotContain(KeptMerchant.Name, page, StringComparison.Ordinal);
        Assert.Contains("id=\"set-up-id\" type=\"text\" autocomplete=\"username\" readonly", page, StringComparison.Ordinal);
        Assert.Contains("id=\"new-password\" type=\"password\" autocomplete=\"new-password\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"repeat-password\" type=\"password\" autocomplete=\"new-password\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"client-id\" type=\"text\" autocomplete=\"username\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"password\" type=\"password\" autocomplete=\"current-password\"", page, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(page, "inputmode=\"numeric\" autocomplete=\"one-time-code\""));
    }

    [Fact]
    public async Task ThePage_SaysTheSameLimitsAsTheApi()
    {
        using var host = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Gateway:MerchantSignIn:SessionIdleMinutes", "17")
            .UseSetting("Gateway:Reconciliation:TimeZone", "Asia/Dubai"));
        using var browser = host.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains("data-time-zone=\"Asia/Dubai\"", page, StringComparison.Ordinal);
        Assert.Contains("data-sandbox=\"true\"", page, StringComparison.Ordinal);
        Assert.Contains("17 minutes without activity ends the session", page, StringComparison.Ordinal);
        Assert.Contains($"minlength=\"{PasswordHashing.MinimumPasswordLength}\" maxlength=\"{PasswordHashing.MaximumPasswordLength}\"", page, StringComparison.Ordinal);
        Assert.Contains($"At least {PasswordHashing.MinimumPasswordLength} characters", page, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Count(page, $"type=\"password\" [^>]*maxlength=\"{PasswordHashing.MaximumPasswordLength}\""));
        Assert.Contains($"You can have {Merchant.MaxActiveKeys} in use at once", page, StringComparison.Ordinal);
        Assert.Contains($"id=\"key-label\" type=\"text\" autocomplete=\"off\" maxlength=\"{Merchant.MaxLabelLength}\"", page, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(page, $"type=\"url\" autocomplete=\"off\" maxlength=\"{MerchantUrls.MaxLength}\""));
    }

    [Fact]
    public async Task ALinkThatStaffMade_OpensThePage_WhichForgetsItOnceItIsUsed()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        var (_, link) = await factory.Services.GetRequiredService<MerchantAccessService>().InviteAsync(kept.Id, TestReviewer.Username, KeptMerchants.Why, CancellationToken.None);
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri(link.PathAndQuery, UriKind.Relative));

        Assert.StartsWith("#invitation=", link.Fragment, StringComparison.Ordinal);                       // a browser does not send this part
        Assert.Contains("new URLSearchParams(location.hash.slice(1)).get('invitation')", page, StringComparison.Ordinal);
        var forgetting = page[page.IndexOf("function forgetLink() {", StringComparison.Ordinal)..];
        Assert.Contains("history.replaceState(null, '', location.pathname);", forgetting[..forgetting.IndexOf("\n  }", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    // How the pages ask: api('/keys/' + key.keyId + '/revoke', 'POST'), request('/v1/account/sign-in', 'POST', body), new Session('…').
    [GeneratedRegex(@"(?<![\w.])(?<how>api|request|new Session)\('(?<start>[^']*)'(?: \+ [\w.]+ \+ '(?<end>[^']*)')?(?:, '(?<method>[A-Z]+)')?")]
    private static partial Regex Call();

    // decision('Reject', '/v1/review/settlement-wallets/' + wallet.walletId + '/reject')
    [GeneratedRegex(@"\bdecision\('[^']*', '(?<start>[^']*)' \+ [\w.]+ \+ '(?<end>[^']*)'")]
    private static partial Regex Decision();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteParameter();
}
