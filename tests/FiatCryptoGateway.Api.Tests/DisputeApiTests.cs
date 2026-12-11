using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// Card disputes over HTTP: the sandbox card network disputes a payment a customer made on the hosted page, and the merchant
/// sees the dispute, what it took and what it owes.
/// </summary>
public sealed class DisputeApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public async Task TheNetworkDisputesACardPayment_AndTheMerchantSeesItListedFetchedAndBooked()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);
        factory.Time.Advance(TimeSpan.FromMinutes(5));
        var now = factory.Time.GetUtcNow();

        using var response = await DisputeAsync(merchant, order.OrderId, """{ "amount": "4000.00", "reason": "notReceived" }""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dispute = (await response.Content.ReadFromJsonAsync<DisputeResponse>())!;
        Assert.Equal(
            (order.OrderId, "Open", "4000.00", "INR", "NotReceived", now, now.AddDays(7), now),
            (dispute.OrderId, dispute.Status, dispute.Amount, dispute.Currency, dispute.Reason, dispute.OpenedAt, dispute.RespondBy, dispute.CreatedAt));
        Assert.StartsWith("sbx_cbk_", dispute.NetworkCaseId, StringComparison.Ordinal);

        var fetched = (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!;
        Assert.Equal(dispute, fetched);
        Assert.Equal([dispute], (await ListForOrderAsync(merchant, order.OrderId))!);
        Assert.Equal([dispute], (await ListAsync(merchant))!);
        var ledger = await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/orders/{order.OrderId}/ledger", UriKind.Relative));
        Assert.Single(ledger!, entry => entry.Kind == "CHARGEBACK");

        using var again = await DisputeAsync(merchant, order.OrderId, """{ "amount": "1.00" }"""); // the network tells of the same dispute again
        Assert.Equal((HttpStatusCode.OK, dispute), (again.StatusCode, (await again.Content.ReadFromJsonAsync<DisputeResponse>())!));
        Assert.Single((await ListAsync(merchant))!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ }")]
    public async Task UnlessToldOtherwise_TheNetworkDisputesAllOfThePayment_AsFraud(string? body)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);

        using var response = await DisputeAsync(merchant, order.OrderId, body);

        var dispute = (await response.Content.ReadFromJsonAsync<DisputeResponse>())!;
        Assert.Equal((HttpStatusCode.OK, "10000.00", "Fraud"), (response.StatusCode, dispute.Amount, dispute.Reason));
    }

    [Theory]
    [InlineData(" notReceived ", "NotReceived")]
    [InlineData("NOTRECEIVED", "NotReceived")]
    [InlineData("\tfraud\n", "Fraud")]
    public async Task AReasonIsReadWhateverItsCase_AndWithoutTheSpacesAroundIt(string reason, string expected)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);

        using var response = await DisputeAsync(merchant, order.OrderId, JsonSerializer.Serialize(new { reason }));

        Assert.Equal((HttpStatusCode.OK, expected), (response.StatusCode, (await response.Content.ReadFromJsonAsync<DisputeResponse>())!.Reason));
    }

    [Theory]
    [InlineData("""{ "amount": "10000.01" }""", "DISPUTE_EXCEEDS_PAYMENT")]
    [InlineData("""{ "amount": "0" }""", "DISPUTE_EXCEEDS_PAYMENT")]
    [InlineData("""{ "amount": "-5" }""", "DISPUTE_EXCEEDS_PAYMENT")]
    [InlineData("""{ "reason": "Chargeback" }""", "INVALID_REQUEST")]
    [InlineData("""{ "reason": "1" }""", "INVALID_REQUEST")]
    [InlineData("""{ "reason": "Fraud, Other" }""", "INVALID_REQUEST")]
    [InlineData("""{ "reason": "" }""", "INVALID_REQUEST")]
    public async Task ADisputeOutsideTheRules_IsRefusedWithItsReason_AndNothingIsRecorded(string body, string code)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);

        using var response = await DisputeAsync(merchant, order.OrderId, body);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await CodeAsync(response)));
        Assert.Empty((await ListForOrderAsync(merchant, order.OrderId))!);
    }

    [Fact]
    public async Task OnlyACardPayment_OfAnOrderTheMerchantWasPaidFor_IsDisputed()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var byUpi = await ApiFlows.CreateOrderAsync(merchant);
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{byUpi.OrderId}/pay", new { }); // the test UPI address
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{byUpi.OrderId}/confirm", new { });
        var notConfirmed = await CardPaidOrderAsync(host, merchant, confirm: false);
        var unpaid = await ApiFlows.CreateOrderAsync(merchant);

        foreach (var order in new[] { byUpi, notConfirmed, unpaid })
        {
            using var response = await DisputeAsync(merchant, order.OrderId, null);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_NOT_SUPPORTED"), (response.StatusCode, await CodeAsync(response)));
        }

        Assert.Empty((await ListAsync(merchant))!);
    }

    [Fact]
    public async Task ADisputedPayment_IsNotAlsoRefundedByTheMerchant()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);
        using (var disputed = await DisputeAsync(merchant, order.OrderId, """{ "amount": "4000.00" }"""))
        {
            Assert.Equal(HttpStatusCode.OK, disputed.StatusCode);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/orders/{order.OrderId}/refunds", UriKind.Relative))
        {
            Content = new StringContent("""{ "amount": "100.00", "currency": "INR", "reason": "Item returned." }""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var refund = await merchant.SendAsync(request);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PAYMENT_DISPUTED"), (refund.StatusCode, await CodeAsync(refund)));
    }

    [Fact]
    public async Task AnotherMerchantsOrderOrDispute_OrNone_IsNotFound()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var otherMerchant = Client(host, GatewayApiFactory.ClientBKey);
        var order = await CardPaidOrderAsync(host, merchant);
        using var opened = await DisputeAsync(merchant, order.OrderId, null);
        var dispute = (await opened.Content.ReadFromJsonAsync<DisputeResponse>())!;

        using var theirOrder = await DisputeAsync(otherMerchant, order.OrderId, null);
        using var theirList = await otherMerchant.GetAsync(new Uri($"/v1/orders/{order.OrderId}/disputes", UriKind.Relative));
        using var theirDispute = await otherMerchant.GetAsync(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative));
        using var noOrder = await DisputeAsync(merchant, Guid.NewGuid(), null);
        using var noDispute = await merchant.GetAsync(new Uri($"/v1/disputes/{Guid.NewGuid()}", UriKind.Relative));

        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (theirOrder.StatusCode, await CodeAsync(theirOrder)));
        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (theirList.StatusCode, await CodeAsync(theirList)));
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (theirDispute.StatusCode, await CodeAsync(theirDispute)));
        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (noOrder.StatusCode, await CodeAsync(noOrder)));
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (noDispute.StatusCode, await CodeAsync(noDispute)));
        Assert.Empty((await ListAsync(otherMerchant))!);
        Assert.Single((await ListAsync(merchant))!);
    }

    [Fact]
    public async Task TheMerchantsDisputes_AreListedNewestFirst_UpToTheLimitAsked()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var first = await CardPaidOrderAsync(host, merchant);
        var second = await CardPaidOrderAsync(host, merchant);
        using var older = await DisputeAsync(merchant, first.OrderId, null);
        factory.Time.Advance(TimeSpan.FromSeconds(1)); // the test clock stands still unless moved
        using var newer = await DisputeAsync(merchant, second.OrderId, null);

        Assert.Equal([second.OrderId, first.OrderId], (await ListAsync(merchant))!.Select(dispute => dispute.OrderId));
        Assert.Equal([second.OrderId], (await ListAsync(merchant, "?limit=1"))!.Select(dispute => dispute.OrderId));
        Assert.Equal([second.OrderId], (await ListAsync(merchant, "?limit=0"))!.Select(dispute => dispute.OrderId)); // at least one
        Assert.Equal(2, (await ListAsync(merchant, "?limit=100000"))!.Count);
    }

    [Fact]
    public async Task AListAsksForAtMost200Disputes_50UnlessToldOtherwise_AndAtLeastOne()
    {
        var store = new LimitNotingDisputeStore();
        using var host = Host().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<ICardDisputeStore>(store)));
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);

        foreach (var query in new[] { "", "?limit=7", "?limit=200", "?limit=201", "?limit=100000", "?limit=0", "?limit=-3" })
        {
            Assert.Empty((await ListAsync(merchant, query))!);
        }

        Assert.Equal([50, 7, 200, 200, 200, 1, 1], store.Limits);
    }

    [Fact]
    public async Task Disputes_NeedTheMerchantsKey()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var anonymous = host.CreateClient();
        var order = await CardPaidOrderAsync(host, merchant);

        using var dispute = await DisputeAsync(anonymous, order.OrderId, null);
        using var list = await anonymous.GetAsync(new Uri("/v1/disputes", UriKind.Relative));
        using var forOrder = await anonymous.GetAsync(new Uri($"/v1/orders/{order.OrderId}/disputes", UriKind.Relative));

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),
            (dispute.StatusCode, list.StatusCode, forOrder.StatusCode));
        Assert.Empty((await ListAsync(merchant))!);
    }

    private WebApplicationFactory<Program> Host() =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Fiat:Provider", "Processor"));

    private static HttpClient Client(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    /// <summary>A 10,000 INR order the customer paid by card on the hosted page, with its crypto confirmed unless asked not to.</summary>
    private static async Task<OrderResponse> CardPaidOrderAsync(WebApplicationFactory<Program> host, HttpClient merchant, bool confirm = true)
    {
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using (var browser = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        using (var card = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["method"] = "card", ["card_number"] = "4111 1111 1111 1111", ["card_expiry"] = "12/28", ["card_code"] = "737", ["card_name"] = "Asha Verma",
        }))
        using (var paid = await browser.PostAsync(new Uri($"{order.CheckoutUrl!.AbsolutePath}/pay", UriKind.Relative), card))
        {
            Assert.Equal((HttpStatusCode.SeeOther, order.CheckoutUrl), (paid.StatusCode, paid.Headers.Location));
        }

        if (!confirm)
        {
            return order;
        }

        var completed = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal("Completed", completed.Status);
        return completed;
    }

    private static Task<HttpResponseMessage> DisputeAsync(HttpClient client, Guid orderId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/sandbox/orders/{orderId}/dispute", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    private static Task<List<DisputeResponse>?> ListAsync(HttpClient merchant, string query = "") =>
        merchant.GetFromJsonAsync<List<DisputeResponse>>(new Uri($"/v1/disputes{query}", UriKind.Relative));

    private static Task<List<DisputeResponse>?> ListForOrderAsync(HttpClient merchant, Guid orderId) =>
        merchant.GetFromJsonAsync<List<DisputeResponse>>(new Uri($"/v1/orders/{orderId}/disputes", UriKind.Relative));

    private static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code;

    /// <summary>A store without disputes that notes how many disputes each list of a merchant's asked for.</summary>
    private sealed class LimitNotingDisputeStore : ICardDisputeStore
    {
        private readonly ConcurrentQueue<int> _limits = new();

        public IReadOnlyList<int> Limits => [.. _limits];

        private static Task<IReadOnlyList<CardDispute>> NoDisputes => Task.FromResult<IReadOnlyList<CardDispute>>([]);

        public Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store only lists.");

        public Task SaveAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store only lists.");

        public Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken) => Task.FromResult<CardDispute?>(null);

        public Task<CardDispute?> FindByNetworkCaseAsync(string networkCaseId, CancellationToken cancellationToken) => Task.FromResult<CardDispute?>(null);

        public Task<IReadOnlyList<CardDispute>> ListOpenPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) => NoDisputes;

        public Task<IReadOnlyList<CardDispute>> ListDecidedBetweenAsync(
            DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) => NoDisputes;

        public Task<CardDispute?> FindForAttemptAsync(Guid attemptId, CancellationToken cancellationToken) => Task.FromResult<CardDispute?>(null);

        public Task<IReadOnlyList<CardDispute>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) => NoDisputes;

        public Task<IReadOnlyList<CardDispute>> ListForMerchantAsync(string clientId, int limit, CancellationToken cancellationToken)
        {
            _limits.Enqueue(limit);
            return NoDisputes;
        }

        public Task<IReadOnlyList<CardDispute>> ListOpenedBetweenAsync(
            DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) => NoDisputes;
    }
}
