using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant reads the fee terms its payments are quoted with, and its quotes use them.</summary>
public sealed class PricingApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public async Task AMerchantWithNoTermsOfItsOwn_SeesTheGatewaysRules()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        var pricing = await merchant.GetFromJsonAsync<PricingResponse>(new Uri("/v1/pricing", UriKind.Relative));

        Assert.Equal(
            new PricingResponse("sandbox-2", false, "INR", 150, "1.50", "0.00", "0.00", 1_800, "18.00", 50),
            pricing);
    }

    [Fact]
    public async Task AMerchantWithTermsOfItsOwn_SeesThem_AndAnotherMerchantStaysOnTheGatewaysRules()
    {
        using var host = WithTerms();
        using var withTerms = ClientFor(host, GatewayApiFactory.ClientAKey);
        using var without = ClientFor(host, GatewayApiFactory.ClientBKey);

        var own = await withTerms.GetFromJsonAsync<PricingResponse>(new Uri("/v1/pricing", UriKind.Relative));
        var other = await without.GetFromJsonAsync<PricingResponse>(new Uri("/v1/pricing", UriKind.Relative));

        Assert.Equal(new PricingResponse("sandbox-2/client-a", true, "INR", 120, "1.20", "2.00", "5.00", 1_800, "18.00", 50), own);
        Assert.Equal(new PricingResponse("sandbox-2", false, "INR", 150, "1.50", "0.00", "0.00", 1_800, "18.00", 50), other);
    }

    [Fact]
    public async Task ATermsSettingLeftOut_StaysTheGatewaysRule()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "3"));
        using var merchant = ClientFor(host, GatewayApiFactory.ClientAKey);

        var pricing = await merchant.GetFromJsonAsync<PricingResponse>(new Uri("/v1/pricing", UriKind.Relative));

        Assert.Equal((true, 150, "3.00", "0.00"), (pricing!.CustomTerms, pricing.ServiceFeeBasisPoints, pricing.FixedFee, pricing.MinimumFee));
    }

    [Fact]
    public async Task AQuote_ChargesTheFeeTheMerchantsTermsSay_AndAnotherMerchantsQuoteDoesNot()
    {
        using var host = WithTerms();
        using var withTerms = ClientFor(host, GatewayApiFactory.ClientAKey);
        using var without = ClientFor(host, GatewayApiFactory.ClientBKey);

        var own = await QuoteAsync(withTerms);
        var other = await QuoteAsync(without);

        Assert.Equal(("122.00", "21.96"), (own.ServiceFee, own.Gst));   // 1.2% of 10,000 and 2 more; GST on the whole 122
        Assert.Equal(("150.00", "27.00"), (other.ServiceFee, other.Gst));
    }

    [Fact]
    public async Task WithoutAKey_ThePricingIsRefused()
    {
        using var anonymous = factory.CreateClient();

        using var response = await anonymous.GetAsync(new Uri("/v1/pricing", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private WebApplicationFactory<Program> WithTerms() => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Gateway:ApiKeys:Clients:0:Fees:ServiceFeeBasisPoints", "120");
        builder.UseSetting("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "2");
        builder.UseSetting("Gateway:ApiKeys:Clients:0:Fees:MinimumFee", "5");
    });

    private static async Task<QuoteResponse> QuoteAsync(HttpClient merchant)
    {
        using var response = await merchant.PostAsJsonAsync(
            new Uri("/v1/quotes", UriKind.Relative), new { sourceCurrency = "INR", sourceAmount = "10000.00", destinationAsset = "USDC@ethereum" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<QuoteResponse>())!;
    }
}
