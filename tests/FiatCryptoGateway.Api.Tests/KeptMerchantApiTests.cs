using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant the gateway keeps itself uses the API with a key the gateway made for it, next to the ones in the settings.</summary>
public sealed class KeptMerchantApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task AKeyTheGatewayMade_SignsItsMerchantIn_OnItsOwnTerms()
    {
        var kept = await KeptMerchants.OpenAsync(
            factory, new MerchantFeeTerms(80, 3m), new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(12, 30), 2));
        using var merchant = kept.Client(factory);

        var pricing = await merchant.GetFromJsonAsync<PricingResponse>(new Uri("/v1/pricing", UriKind.Relative));
        var schedule = await merchant.GetFromJsonAsync<SettlementScheduleResponse>(new Uri("/v1/settlement/schedule", UriKind.Relative));

        Assert.Equal((80, "3.00", true), (pricing!.ServiceFeeBasisPoints, pricing.FixedFee, pricing.CustomTerms));
        Assert.Equal(("Daily", "12:30", 2, true), (schedule!.Mode, schedule.CutOffUtc, schedule.DelayDays, schedule.CustomTerms));
        Assert.Equal(factory.Time.GetUtcNow(), Assert.Single((await Registry.GetAsync(kept.Id, None)).Keys).LastUsedAt);
    }

    [Fact]
    public async Task AKeyThatIsRevoked_OrThatNobodyMade_OpensNothing()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = kept.Client(factory);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(merchant, "/v1/pricing"));

        await Registry.RevokeKeyAsync(kept.Id, kept.KeyId, None);

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(merchant, "/v1/pricing"));
        using var stranger = factory.CreateClientFor(MerchantApiKeys.New());
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(stranger, "/v1/pricing"));
        using var settings = factory.CreateClientFor(GatewayApiFactory.ClientAKey);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(settings, "/v1/pricing")); // the merchants in the settings are where they were
    }

    [Fact]
    public async Task AMerchantsKey_ReadsNothingOfAnotherMerchant_AndNothingOfTheReviewers()
    {
        using var merchant = (await KeptMerchants.OpenAsync(factory)).Client(factory);
        using var other = factory.CreateClientFor(GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(other);

        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(merchant, $"/v1/orders/{order.OrderId}"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(merchant, "/v1/review/queue"));
    }

    [Fact]
    public async Task TheGatewayDoesNotStart_WhenAReviewerHasTheNameOfAMerchantItKeeps()
    {
        await using var clash = await HostWithAsync(TestReviewer.Username);
        var refusal = Assert.Throws<InvalidOperationException>(clash.CreateClient);
        Assert.Contains($"'{TestReviewer.Username}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Gateway:Review:Reviewers", refusal.Message, StringComparison.Ordinal);

        await using var fine = await HostWithAsync("another-name");
        using var client = fine.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/health"));
    }

    private MerchantRegistry Registry => KeptMerchants.Registry(factory);

    private async Task<WebApplicationFactory<Program>> HostWithAsync(string merchant)
    {
        var store = new InMemoryMerchantStore();
        await store.AddAsync(
            Merchant.Open(merchant, "Kept", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", KeptMerchants.Why, factory.Time.GetUtcNow()), None);
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMerchantStore>(store)));
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));
        return response.StatusCode;
    }
}
