using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant reads the payout schedule it is paid on: its own terms laid over the gateway's default.</summary>
public sealed class SettlementScheduleApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public async Task WithNothingSet_AMerchantIsPaidAtOnce_AsItAlwaysWas()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        var schedule = await ReadAsync(merchant);

        Assert.Equal(new SettlementScheduleResponse("Immediate", null, null, false), schedule);
    }

    [Fact]
    public async Task TheGatewaysDefaultSchedule_IsWhatEveryMerchantWithNoneOfItsOwnSees()
    {
        using var host = WithDefaultSchedule();
        using var a = ClientFor(host, GatewayApiFactory.ClientAKey);
        using var b = ClientFor(host, GatewayApiFactory.ClientBKey);

        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 1, false), await ReadAsync(a));
        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 1, false), await ReadAsync(b));
    }

    [Fact]
    public async Task AMerchantsOwnSchedule_IsLaidOverTheDefault_AndAnotherMerchantStaysOnTheDefault()
    {
        using var host = WithDefaultSchedule(builder => builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:DelayDays", "3"));
        using var withOwn = ClientFor(host, GatewayApiFactory.ClientAKey);
        using var without = ClientFor(host, GatewayApiFactory.ClientBKey);

        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 3, true), await ReadAsync(withOwn));
        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 1, false), await ReadAsync(without));
    }

    [Fact]
    public async Task AMerchantCanBeOnADailyScheduleWhileTheGatewayPaysAtOnce()
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:1:SettlementSchedule:Mode", "Daily");
            builder.UseSetting("Gateway:ApiKeys:Clients:1:SettlementSchedule:CutOff", "06:00");
        });
        using var a = ClientFor(host, GatewayApiFactory.ClientAKey);
        using var b = ClientFor(host, GatewayApiFactory.ClientBKey);

        Assert.Equal(new SettlementScheduleResponse("Immediate", null, null, false), await ReadAsync(a));
        Assert.Equal(new SettlementScheduleResponse("Daily", "06:00", 0, true), await ReadAsync(b));
    }

    [Fact]
    public async Task AMerchantCanBePaidAtOnceWhileTheGatewayPaysDaily_AndItsOwnCutOffIsHidden()
    {
        using var host = WithDefaultSchedule(builder => builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:Mode", "Immediate"));
        using var a = ClientFor(host, GatewayApiFactory.ClientAKey);

        Assert.Equal(new SettlementScheduleResponse("Immediate", null, null, true), await ReadAsync(a));
    }

    [Fact]
    public async Task ASettingLeftOut_StaysTheGatewaysRule()
    {
        using var host = WithDefaultSchedule(builder => builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:CutOff", "00:05"));
        using var a = ClientFor(host, GatewayApiFactory.ClientAKey);

        Assert.Equal(new SettlementScheduleResponse("Daily", "00:05", 1, true), await ReadAsync(a));
    }

    [Fact]
    public async Task ADelayOfZero_IsATermToo_ItRemovesTheGatewaysDelay()
    {
        using var host = WithDefaultSchedule(builder => builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:DelayDays", "0"));
        using var a = ClientFor(host, GatewayApiFactory.ClientAKey);

        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 0, true), await ReadAsync(a));
    }

    [Fact]
    public async Task WithoutAKey_TheScheduleIsRefused()
    {
        using var anonymous = factory.CreateClient();

        using var response = await anonymous.GetAsync(new Uri("/v1/settlement/schedule", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TheScheduleIsRead_NotChanged()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        using var response = await merchant.PutAsJsonAsync(
            new Uri("/v1/settlement/schedule", UriKind.Relative), new { mode = "Daily", cutOffUtc = "00:00", delayDays = 0 });

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal("Immediate", (await ReadAsync(merchant)).Mode);
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private WebApplicationFactory<Program> WithDefaultSchedule(Action<Microsoft.AspNetCore.Hosting.IWebHostBuilder>? more = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Settlement:Schedule:Mode", "Daily");
            builder.UseSetting("Gateway:Settlement:Schedule:CutOff", "12:30");
            builder.UseSetting("Gateway:Settlement:Schedule:DelayDays", "1");
            more?.Invoke(builder);
        });

    private static async Task<SettlementScheduleResponse> ReadAsync(HttpClient merchant) =>
        (await merchant.GetFromJsonAsync<SettlementScheduleResponse>(new Uri("/v1/settlement/schedule", UriKind.Relative)))!;
}
