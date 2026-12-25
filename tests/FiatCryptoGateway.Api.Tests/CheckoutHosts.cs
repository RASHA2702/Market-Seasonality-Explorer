using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Hosts and browsers for the tests of the pages customers pay on, shared by the card and UPI page and the crypto page.</summary>
internal static partial class CheckoutHosts
{
    /// <summary>The test host, optionally with another merchant name, return address or clock.</summary>
    public static WebApplicationFactory<Program> Create(
        GatewayApiFactory factory, string? displayName = null, string? returnUrl = null, ManualTimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return factory.WithWebHostBuilder(builder =>
        {
            if (displayName is not null)
            {
                builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", displayName);
            }

            if (returnUrl is not null)
            {
                builder.UseSetting("Gateway:ApiKeys:Clients:0:CheckoutReturnUrl", returnUrl);
            }

            if (clock is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
            }
        });
    }

    /// <summary>A client of merchant A, with its API key.</summary>
    public static HttpClient Merchant(WebApplicationFactory<Program> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var merchant = host.CreateClient();
        merchant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GatewayApiFactory.ClientAKey);
        return merchant;
    }

    /// <summary>A customer's browser: no API key, and redirects are seen rather than followed.</summary>
    public static HttpClient Browser(WebApplicationFactory<Program> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        // A gateway that is served on a port of its own is reached over the network, and the client the host makes for that follows redirects always.
        return host.ClientOptions.BaseAddress.IsDefaultPort
            ? host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = host.ClientOptions.BaseAddress };
    }

    /// <summary>A page with its one-time script and style marks blanked, so two pages can be compared.</summary>
    public static string WithoutNonce(string page) => NonceInPage().Replace(page, "nonce=\"\"");

    /// <summary>The one-time mark a page's content security policy allows.</summary>
    public static string NonceInPolicy(string policy) => NonceInPolicyPattern().Match(policy).Groups[1].Value;

    [GeneratedRegex("'nonce-([^']+)'")]
    private static partial Regex NonceInPolicyPattern();

    [GeneratedRegex("nonce=\"[^\"]*\"")]
    private static partial Regex NonceInPage();
}
