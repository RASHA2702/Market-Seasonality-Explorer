using System.Net.Http.Headers;
using System.Security.Cryptography;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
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

    /// <summary>A new merchant with a key that may take payments.</summary>
    public static async Task<KeptMerchant> ActiveAsync(WebApplicationFactory<Program> host)
    {
        var merchant = await OpenAsync(host);
        await Registry(host).ActivateAsync(merchant.Id, TestReviewer.Username, Why, None);
        return merchant;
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
