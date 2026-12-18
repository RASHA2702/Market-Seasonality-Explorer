using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.OnRamp;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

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
    public async Task AnOrderOnADailySchedule_ShowsWhenItIsDue_WaitsUntilThen_AndIsSentWhenItFallsDue()
    {
        using var own = new GatewayApiFactory();    // its own clock, so the dates below are known: 12:00 on 24 November 2026
        using var host = own.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Settlement:Schedule:Mode", "Daily");
            builder.UseSetting("Gateway:Settlement:Schedule:CutOff", "12:30");
            builder.UseSetting("Gateway:Settlement:Schedule:DelayDays", "1");
        });
        using var merchant = ClientFor(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var due = new DateTimeOffset(2026, 11, 25, 12, 30, 0, TimeSpan.Zero);   // bought before the 12:30 cut-off: that day's, plus a day

        Assert.Null(order.SettlementDueAt);
        var paid = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/pay", new { });

        Assert.Equal(("CryptoPurchased", due), (paid.Status, paid.SettlementDueAt));
        Assert.Null(paid.TransactionHash);
        Assert.Equal(due, (await ReadOrderAsync(merchant, order.OrderId)).SettlementDueAt);
        Assert.Equal(due, (await ReadBalanceAsync(merchant)).NextSettlementAt);              // the balance says when the merchant is next paid
        using var other = ClientFor(host, GatewayApiFactory.ClientBKey);
        Assert.Null((await ReadBalanceAsync(other)).NextSettlementAt);                       // and another merchant's says nothing of it

        // Nothing is sent, and the merchant's own sandbox confirmation finds no transfer yet, until the moment it falls due.
        own.Time.Advance(due - own.Time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await host.Services.GetRequiredService<OnRampService>().ProcessPendingOrdersAsync(CancellationToken.None);
        var waiting = await ReadOrderAsync(merchant, order.OrderId);
        Assert.Equal(("CryptoPurchased", due), (waiting.Status, waiting.SettlementDueAt));
        Assert.Null(waiting.TransactionHash);
        using (var early = await merchant.PostAsJsonAsync(new Uri($"/v1/sandbox/orders/{order.OrderId}/confirm", UriKind.Relative), new { }))
        {
            Assert.Equal("ORDER_STATE_CONFLICT", await DisputeFlows.CodeAsync(early));
        }

        own.Time.Advance(TimeSpan.FromSeconds(1));
        await host.Services.GetRequiredService<OnRampService>().ProcessPendingOrdersAsync(CancellationToken.None);

        var sent = await ReadOrderAsync(merchant, order.OrderId);
        Assert.Equal(("CryptoSent", due), (sent.Status, sent.SettlementDueAt));
        Assert.NotNull(sent.TransactionHash);
        Assert.Null((await ReadBalanceAsync(merchant)).NextSettlementAt);                    // nothing waits any more
        var completed = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal(("Completed", due), (completed.Status, completed.SettlementDueAt));
    }

    [Fact]
    public async Task OnTheStandardSchedule_AnOrdersDueTimeIsWhenItsCryptoWasBought_AndItIsSentAtOnce()
    {
        using var own = new GatewayApiFactory();
        using var merchant = ClientFor(own, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        var paid = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/pay", new { });

        Assert.Equal("CryptoSent", paid.Status);
        Assert.Equal(paid.Events.Single(e => e.To == "CryptoPurchased").OccurredAt, paid.SettlementDueAt);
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

    private static async Task<OrderResponse> ReadOrderAsync(HttpClient merchant, Guid orderId) =>
        (await merchant.GetFromJsonAsync<OrderResponse>(new Uri($"/v1/orders/{orderId}", UriKind.Relative)))!;

    private static async Task<MerchantBalanceResponse> ReadBalanceAsync(HttpClient merchant) =>
        (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(new Uri("/v1/balance", UriKind.Relative)))!;

    private static async Task<SettlementScheduleResponse> ReadAsync(HttpClient merchant) =>
        (await merchant.GetFromJsonAsync<SettlementScheduleResponse>(new Uri("/v1/settlement/schedule", UriKind.Relative)))!;
}
