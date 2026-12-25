using System.Net.Http.Headers;
using System.Security.Cryptography;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant the gateway keeps itself, and the key it uses the API with.</summary>
internal sealed record KeptMerchant(string Id, string Key, Guid KeyId)
{
    public const string Name = "Globex Tea";

    /// <summary>A wallet no other test merchant has.</summary>
    public string Wallet { get; } = "0x" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));

    public HttpClient Client(WebApplicationFactory<Program> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        return client;
    }
}

/// <summary>Opens merchants kept by the gateway, as staff would, and gives each a key, as the merchant would.</summary>
internal static class KeptMerchants
{
    public const string Why = "Agreement signed on 20 December.";
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>A new merchant with a key, still being set up.</summary>
    public static async Task<KeptMerchant> OpenAsync(
        WebApplicationFactory<Program> host, MerchantFeeTerms? fees = null, MerchantScheduleTerms? schedule = null)
    {
        var registry = Registry(host);
        var id = $"kept-{Guid.NewGuid():N}";
        await registry.OpenAsync(
            id, KeptMerchant.Name, fees ?? MerchantFeeTerms.None, schedule ?? MerchantScheduleTerms.None, TestReviewer.Username, Why, None);
        var (key, secret) = await registry.CreateKeyAsync(id, null, None);
        return new KeptMerchant(id, secret, key.KeyId);
    }

    /// <summary>A new merchant with a key and a verified business, which staff have yet to activate.</summary>
    public static async Task<KeptMerchant> VerifiedAsync(WebApplicationFactory<Program> host)
    {
        var merchant = await OpenAsync(host);
        await VerifyBusinessAsync(host, merchant);
        return merchant;
    }

    /// <summary>A new merchant with a key that may take payments.</summary>
    public static async Task<KeptMerchant> ActiveAsync(WebApplicationFactory<Program> host)
    {
        var merchant = await VerifiedAsync(host);
        await Registry(host).ActivateAsync(merchant.Id, TestReviewer.Username, Why, None);
        return merchant;
    }

    /// <summary>The merchant sends a business in its own name, with which nothing is wrong.</summary>
    public static Task VerifyBusinessAsync(WebApplicationFactory<Program> host, KeptMerchant merchant)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.GetRequiredService<BusinessVerification>().SendAsync(merchant.Id, SandboxBusinesses.Clean, None);
    }

    public static Task SuspendAsync(WebApplicationFactory<Program> host, KeptMerchant merchant) =>
        Registry(host).SuspendAsync(merchant.Id, TestReviewer.Username, "Complaints from customers.", None);

    public static Task ResumeAsync(WebApplicationFactory<Program> host, KeptMerchant merchant) =>
        Registry(host).ResumeAsync(merchant.Id, TestReviewer.Username, Why, None);

    public static MerchantRegistry Registry(WebApplicationFactory<Program> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.GetRequiredService<MerchantRegistry>();
    }
}

/// <summary>Gives merchants a sign-in, as they would set it up with the link staff make. All of them have the same password.</summary>
internal static class KeptMerchantSignIns
{
    public const string Password = "correct horse battery staple";
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>The link staff make, with which the merchant sets up its sign-in.</summary>
    public static async Task<Uri> InvitedAsync(WebApplicationFactory<Program> host, KeptMerchant merchant)
    {
        ArgumentNullException.ThrowIfNull(host);
        return (await host.Services.GetRequiredService<MerchantAccessService>().InviteAsync(merchant.Id, TestReviewer.Username, KeptMerchants.Why, None)).Link;
    }

    /// <summary>The secret part of the link, which a browser keeps to itself.</summary>
    public static string TokenIn(Uri link)
    {
        ArgumentNullException.ThrowIfNull(link);
        return link.Fragment["#invitation=".Length..];
    }

    /// <summary>Sets up the sign-in and returns the key the merchant's authenticator app holds, and the token it is signed in with now.</summary>
    public static async Task<(string AuthenticatorKey, string Token)> SetUpAsync(WebApplicationFactory<Program> host, KeptMerchant merchant)
    {
        ArgumentNullException.ThrowIfNull(host);
        var access = host.Services.GetRequiredService<MerchantAccessService>();
        var link = await InvitedAsync(host, merchant);
        var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        var code = Totp.Code(Base32.TryDecode(key), Totp.StepAt(host.Services.GetRequiredService<TimeProvider>().GetUtcNow()));
        return (key, (await access.AcceptInvitationAsync(TokenIn(link), Password, key, code, None)).Token);
    }

    /// <summary>The browser of a merchant that has just set up its sign-in.</summary>
    public static async Task<HttpClient> SignedInAsync(WebApplicationFactory<Program> host, KeptMerchant merchant) =>
        Browser(host, (await SetUpAsync(host, merchant)).Token);

    public static HttpClient Browser(WebApplicationFactory<Program> host, string token)
    {
        ArgumentNullException.ThrowIfNull(host);
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
