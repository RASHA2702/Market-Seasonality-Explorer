using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Merchants refunding paid orders over HTTP, with the gateway's own processor collecting the money.</summary>
public sealed class RefundApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Body = """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned by the customer." }""";

    [Fact]
    public async Task AMerchant_RefundsPartOfAPaidOrder_AndSeesItListedAndBooked()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CompletedOrderAsync(merchant);

        using var response = await PostRefundAsync(merchant, order.OrderId, Body);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var refund = (await response.Content.ReadFromJsonAsync<RefundResponse>())!;
        Assert.Equal(
            (order.OrderId, "Succeeded", "2500.00", "INR", "Item returned by the customer."),
            (refund.OrderId, refund.Status, refund.Amount, refund.Currency, refund.Reason));
        Assert.NotNull(refund.RefundedAt);
        var listed = Assert.Single((await ListAsync(merchant, order.OrderId))!);
        Assert.Equal((refund.RefundId, "Succeeded"), (listed.RefundId, listed.Status));
        var ledger = await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/orders/{order.OrderId}/ledger", UriKind.Relative));
        Assert.Single(ledger!, entry => entry.Kind == "FIAT_REFUNDED");
    }

    [Fact]
    public async Task AskingAgainWithTheSameKey_ReplaysTheFirstRefund_AndRefundsOnce()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CompletedOrderAsync(merchant);
        var key = Guid.NewGuid().ToString();

        using var first = await PostRefundAsync(merchant, order.OrderId, Body, key);
        using var second = await PostRefundAsync(merchant, order.OrderId, Body, key);
        using var changed = await PostRefundAsync(merchant, order.OrderId, Body.Replace("2500.00", "100.00", StringComparison.Ordinal), key);

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first.StatusCode, second.StatusCode));
        Assert.Equal(
            (await first.Content.ReadFromJsonAsync<RefundResponse>())!.RefundId,
            (await second.Content.ReadFromJsonAsync<RefundResponse>())!.RefundId);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED"), (changed.StatusCode, await CodeAsync(changed)));
        Assert.Single((await ListAsync(merchant, order.OrderId))!);
    }

    [Fact]
    public async Task TheKeyOfOnePaymentsRefund_IsRefusedForAnotherPayment_NotAnsweredWithTheFirstOnesRefund()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CompletedOrderAsync(merchant);
        var another = await CompletedOrderAsync(merchant);
        var key = Guid.NewGuid().ToString();
        using var first = await PostRefundAsync(merchant, order.OrderId, Body, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // The same amount for the same reason, so the same body; only the address says that it is another payment.
        using var second = await PostRefundAsync(merchant, another.OrderId, Body, key);

        var answer = await second.Content.ReadAsStringAsync();
        Assert.DoesNotContain(order.OrderId.ToString(), answer, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED"), (second.StatusCode, await CodeAsync(second)));
        Assert.Empty((await ListAsync(merchant, another.OrderId))!);
        Assert.Single((await ListAsync(merchant, order.OrderId))!);
    }

    [Theory]
    [InlineData("""{ "amount": "20000.00", "currency": "INR", "reason": "Returned." }""", HttpStatusCode.UnprocessableEntity, "REFUND_EXCEEDS_PAYMENT")]
    [InlineData("""{ "amount": "1.001", "currency": "INR", "reason": "Returned." }""", HttpStatusCode.UnprocessableEntity, "AMOUNT_PRECISION")]
    [InlineData("""{ "amount": "0", "currency": "INR", "reason": "Returned." }""", HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST")]
    [InlineData("""{ "amount": "10.00", "currency": "USDC@ethereum", "reason": "Returned." }""", HttpStatusCode.UnprocessableEntity, "REFUND_CURRENCY_MISMATCH")]
    [InlineData("""{ "amount": "10.00", "currency": "INR", "reason": "Card 4111 1111 1111 1111" }""", HttpStatusCode.UnprocessableEntity, "INVALID_REASON")]
    [InlineData("""{ "amount": "10.00", "currency": "INR", "reason": "   " }""", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("""{ "currency": "INR", "reason": "Returned." }""", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("""{ "amount": "10.00", "reason": "Returned." }""", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("""{ "amount": "ten", "currency": "INR", "reason": "Returned." }""", HttpStatusCode.BadRequest, "INVALID_JSON")]
    [InlineData("""{ "amount": """, HttpStatusCode.BadRequest, "INVALID_JSON")]
    public async Task ARefundThatBreaksARule_IsRefusedWithItsReason_AndNothingIsRefunded(string body, HttpStatusCode status, string code)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CompletedOrderAsync(merchant);

        using var response = await PostRefundAsync(merchant, order.OrderId, body);

        Assert.Equal((status, code), (response.StatusCode, await CodeAsync(response)));
        Assert.Empty((await ListAsync(merchant, order.OrderId))!);
    }

    [Fact]
    public async Task AnOrderTheMerchantWasNotYetPaidFor_IsNotRefunded()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using (var paid = await merchant.PostAsJsonAsync(new Uri($"/v1/sandbox/orders/{order.OrderId}/pay", UriKind.Relative), new { }))
        {
            paid.EnsureSuccessStatusCode(); // the crypto is on its way, not yet confirmed
        }

        using var response = await PostRefundAsync(merchant, order.OrderId, Body);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "REFUND_NOT_ALLOWED"), (response.StatusCode, await CodeAsync(response)));
    }

    [Fact]
    public async Task AnotherMerchantsOrder_OrNoOrder_IsNotFound()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var otherMerchant = Client(host, GatewayApiFactory.ClientBKey);
        var order = await CompletedOrderAsync(merchant);

        using var refund = await PostRefundAsync(otherMerchant, order.OrderId, Body);
        using var list = await otherMerchant.GetAsync(new Uri($"/v1/orders/{order.OrderId}/refunds", UriKind.Relative));
        using var missing = await PostRefundAsync(merchant, Guid.NewGuid(), Body);

        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (refund.StatusCode, await CodeAsync(refund)));
        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (list.StatusCode, await CodeAsync(list)));
        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (missing.StatusCode, await CodeAsync(missing)));
        Assert.Empty((await ListAsync(merchant, order.OrderId))!);
    }

    [Fact]
    public async Task ARefund_NeedsTheMerchantsKey_AndAnIdempotencyKey()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var anonymous = host.CreateClient();
        var order = await CompletedOrderAsync(merchant);

        using var unauthenticated = await PostRefundAsync(anonymous, order.OrderId, Body);
        using var noKey = await merchant.PostAsync(
            new Uri($"/v1/orders/{order.OrderId}/refunds", UriKind.Relative), new StringContent(Body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal((HttpStatusCode.BadRequest, "IDEMPOTENCY_KEY_REQUIRED"), (noKey.StatusCode, await CodeAsync(noKey)));
        Assert.Empty((await ListAsync(merchant, order.OrderId))!);
    }

    [Fact]
    public async Task AnOrdersRefunds_AreListedOldestFirst()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CompletedOrderAsync(merchant);

        using var first = await PostRefundAsync(merchant, order.OrderId, Body);
        factory.Time.Advance(TimeSpan.FromSeconds(1)); // the test clock stands still unless moved
        using var second = await PostRefundAsync(merchant, order.OrderId, Body.Replace("2500.00", "7500.00", StringComparison.Ordinal));
        using var third = await PostRefundAsync(merchant, order.OrderId, Body.Replace("2500.00", "0.01", StringComparison.Ordinal));

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first.StatusCode, second.StatusCode));
        Assert.Equal("REFUND_EXCEEDS_PAYMENT", await CodeAsync(third)); // the whole payment is refunded
        Assert.Equal(["2500.00", "7500.00"], (await ListAsync(merchant, order.OrderId))!.Select(refund => refund.Amount));
    }

    private WebApplicationFactory<Program> Host() =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Fiat:Provider", "Processor"));

    private static HttpClient Client(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    /// <summary>A 10,000 INR order paid through the processor, with its crypto confirmed: the merchant has been paid for it.</summary>
    private static async Task<OrderResponse> CompletedOrderAsync(HttpClient merchant)
    {
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using (var paid = await merchant.PostAsJsonAsync(new Uri($"/v1/sandbox/orders/{order.OrderId}/pay", UriKind.Relative), new { }))
        {
            Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        }

        var completed = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal("Completed", completed.Status);
        return completed;
    }

    private static async Task<HttpResponseMessage> PostRefundAsync(HttpClient client, Guid orderId, string body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/orders/{orderId}/refunds", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static Task<List<RefundResponse>?> ListAsync(HttpClient merchant, Guid orderId) =>
        merchant.GetFromJsonAsync<List<RefundResponse>>(new Uri($"/v1/orders/{orderId}/refunds", UriKind.Relative));

    private static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code;
}
