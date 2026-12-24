using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// The sandbox's "the customer's bank sends the money" endpoint, and what a merchant and a reviewer can do with a payment that
/// came in that way: refunds go back through the same network, and it cannot be disputed.
/// </summary>
public sealed class BankTransferApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task OneCall_SendsTheOrdersAmount_AndPaysIt()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        var sent = await SendAsync(merchant, order.OrderId);

        Assert.Equal(("Paid", "10000.00", "Imps", (string?)null), (sent.Status, sent.Amount, sent.Network, sent.ReturnReason));
        Assert.Matches("^9200[0-9]{12}$", sent.AccountNumber);
        Assert.Equal("CryptoSent", sent.Order.Status);
        var attempt = Assert.Single(await AttemptsOf(host, order.OrderId));
        Assert.Equal((PaymentMethod.BankTransfer, PaymentAttemptStatus.Captured, sent.AccountNumber), (attempt.Method, attempt.Status, attempt.RailReference));
        Assert.Equal(10_000m, attempt.Amount.Amount);
    }

    [Fact]
    public async Task ASecondTransfer_GoesToTheSameAccount_AndIsSentBack()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var first = await SendAsync(merchant, order.OrderId);

        var second = await SendAsync(merchant, order.OrderId);

        Assert.Equal((first.AccountNumber, "Returned", BankCreditReturnReasons.AlreadyPaid), (second.AccountNumber, second.Status, second.ReturnReason));
        Assert.Single(await AttemptsOf(host, order.OrderId));
    }

    [Fact]
    public async Task AWrongAmount_IsSentBack_AndTheExactOneThenPaysTheSameAccount()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        var wrong = await SendAsync(merchant, order.OrderId, """{ "amount": 9999.50 }""");
        var exact = await SendAsync(merchant, order.OrderId);

        Assert.Equal(("9999.50", "Returned", BankCreditReturnReasons.WrongAmount), (wrong.Amount, wrong.Status, wrong.ReturnReason));
        Assert.Equal("AwaitingFiatPayment", wrong.Order.Status);
        Assert.Equal((wrong.AccountNumber, "Paid", "CryptoSent"), (exact.AccountNumber, exact.Status, exact.Order.Status));
        Assert.Single(await AttemptsOf(host, order.OrderId));
    }

    [Fact]
    public async Task AnAmountTooLargeForImps_GoesByRtgsUnlessANetworkIsNamed()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        var large = await SendAsync(merchant, order.OrderId, """{ "amount": 600000 }""");
        var named = await SendAsync(merchant, order.OrderId, """{ "amount": 600000, "network": " neft " }""");

        Assert.Equal(("Rtgs", "Returned", BankCreditReturnReasons.WrongAmount), (large.Network, large.Status, large.ReturnReason));
        Assert.Equal("Neft", named.Network);
    }

    [Fact]
    public async Task ANeftTransfer_IsCreditedAtTheNextBatch_AndTakenByTheSweepThen()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 20, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        var sent = await SendAsync(merchant, order.OrderId, """{ "network": "NEFT" }""");

        Assert.Equal(("OnItsWay", "Neft", new DateTimeOffset(2026, 11, 25, 6, 30, 0, TimeSpan.Zero)), (sent.Status, sent.Network, sent.CreditedAt));
        Assert.Equal("AwaitingFiatPayment", sent.Order.Status);

        clock.Advance(TimeSpan.FromMinutes(10));
        await host.Services.GetRequiredService<PaymentProcessor>().TakeBankCreditsAsync(None);

        Assert.Equal("CryptoSent", (await merchant.GetFromJsonAsync<OrderResponse>($"/v1/orders/{order.OrderId}"))!.Status);
    }

    [Theory]
    [InlineData("""{ "network": "swift" }""", "INVALID_REQUEST")]
    [InlineData("""{ "network": "1" }""", "INVALID_REQUEST")]
    [InlineData("""{ "network": "Imps, Neft" }""", "INVALID_REQUEST")]
    [InlineData("""{ "network": "rtgs" }""", "TRANSFER_NETWORK_LIMIT")]
    [InlineData("""{ "amount": 600000, "network": "Imps" }""", "TRANSFER_NETWORK_LIMIT")]
    [InlineData("""{ "amount": 0 }""", "TRANSFER_AMOUNT_INVALID")]
    [InlineData("""{ "amount": -5 }""", "TRANSFER_AMOUNT_INVALID")]
    [InlineData("""{ "amount": 1.001 }""", "AMOUNT_PRECISION")]
    public async Task ATransferTheSandboxBankCannotMake_IsRefused_AndSendsNothing(string body, string code)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        using var response = await PostAsync(merchant, order.OrderId, body);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await CodeAsync(response)));
        var bank = host.Services.GetRequiredService<SandboxBankTransferRail>();
        Assert.Empty(await bank.PollCreditsAsync(10, None));
        var credits = host.Services.GetRequiredService<IBankCreditStore>();
        foreach (var status in Enum.GetValues<BankCreditStatus>())
        {
            Assert.Empty(await credits.ListByStatusAsync(status, 10, None));
        }
    }

    [Fact]
    public async Task OnlyTheOrdersOwnMerchant_CanSendMoneyForIt()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var other = Client(host, GatewayApiFactory.ClientBKey);
        using var anonymous = host.CreateClient();
        var order = await ApiFlows.CreateOrderAsync(merchant);

        using var theirs = await PostAsync(other, order.OrderId, null);
        using var none = await PostAsync(merchant, Guid.NewGuid(), null);
        using var unauthenticated = await PostAsync(anonymous, order.OrderId, null);

        Assert.Equal(
            (HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.Unauthorized),
            (theirs.StatusCode, none.StatusCode, unauthenticated.StatusCode));
        Assert.Empty(await AttemptsOf(host, order.OrderId));
    }

    [Fact]
    public async Task WithTheSimulatedPartner_ThereIsNoBankTransfer()
    {
        using var host = Host(provider: "SandboxPartner");
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        using var response = await PostAsync(merchant, order.OrderId, null);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PAYMENT_METHOD_UNAVAILABLE"), (response.StatusCode, await CodeAsync(response)));
    }

    [Fact]
    public async Task AnOrderThatCanNoLongerBePaid_GetsNoAccount()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        clock.Advance(TimeSpan.FromMinutes(16));

        using var response = await PostAsync(merchant, order.OrderId, null);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "ORDER_NOT_PAYABLE"), (response.StatusCode, await CodeAsync(response)));
        Assert.Empty(await AttemptsOf(host, order.OrderId));
    }

    [Fact]
    public async Task APaymentTheRiskRulesRefuse_HasNoAccountToSendTo()
    {
        using var host = Host(settings: new() { ["Gateway:Risk:MaxPaymentAmount"] = "5000", ["Gateway:Risk:HoldPaymentsFromAmount"] = "5000" });
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);

        using var response = await PostAsync(merchant, order.OrderId, null);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PAYMENT_DECLINED"), (response.StatusCode, await CodeAsync(response)));
        var attempt = Assert.Single(await AttemptsOf(host, order.OrderId));
        Assert.Equal((PaymentAttemptStatus.Declined, (string?)null), (attempt.Status, attempt.RailReference));
    }

    [Fact]
    public async Task APaymentByTransfer_IsRefundedByTheMerchant_AndCannotBeDisputed()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        Assert.Equal("Paid", (await SendAsync(merchant, order.OrderId)).Status);
        var completed = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal("Completed", completed.Status);

        using var refund = await RefundAsync(merchant, order.OrderId, "2500.00");
        using var tooMuch = await RefundAsync(merchant, order.OrderId, "7500.01");
        using var dispute = await DisputeFlows.DisputeAsync(merchant, order.OrderId, null);

        Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        var refunded = (await refund.Content.ReadFromJsonAsync<RefundResponse>())!;
        Assert.Equal(("Succeeded", "2500.00"), (refunded.Status, refunded.Amount));
        Assert.Equal("REFUND_EXCEEDS_PAYMENT", await CodeAsync(tooMuch));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_NOT_SUPPORTED"), (dispute.StatusCode, await CodeAsync(dispute)));
        var ledger = await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/orders/{order.OrderId}/ledger", UriKind.Relative));
        Assert.Single(ledger!, entry => entry.Kind == "FIAT_REFUNDED");
    }

    [Fact]
    public async Task ATransferHeldForRisk_IsRefundedByAReviewer_ThroughTheTransferNetwork()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var reviewer = await host.SignInReviewerAsync();
        var order = await ApiFlows.CreateOrderAsync(merchant, amount: "20000.00");
        var sent = await SendAsync(merchant, order.OrderId);
        Assert.Equal(("Paid", "OnHold"), (sent.Status, sent.Order.Status)); // the money was taken, and the order waits for a person

        var refunded = await ApiFlows.PostAsync<ReviewOrderResponse>(
            reviewer, $"/v1/review/orders/{order.OrderId}/refund", new { reason = "The customer asked for the money back." });

        Assert.Equal("Refunded", refunded.Order.Status);
        var attempt = Assert.Single(await AttemptsOf(host, order.OrderId));
        Assert.Equal((PaymentMethod.BankTransfer, PaymentAttemptStatus.Refunded), (attempt.Method, attempt.Status));
    }

    [Fact]
    public async Task TheMoneyGoesToTheLatestTransfer_NotToAnEarlierOne_OrAnotherWayOfPaying()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var processor = host.Services.GetRequiredService<PaymentProcessor>();
        await processor.StartAsync(order.OrderId, new BankTransferInput(), None);
        clock.Advance(TimeSpan.FromSeconds(1));
        await processor.StartAsync(order.OrderId, new UpiInput(SandboxTestInstruments.SuccessfulUpiAddress), None); // ends the first

        var toTheEndedOne = await SendAsync(merchant, order.OrderId);

        var first = (await AttemptsOf(host, order.OrderId))[0];
        Assert.Equal(("Returned", BankCreditReturnReasons.LateOrClosed, first.RailReference), (toTheEndedOne.Status, toTheEndedOne.ReturnReason, toTheEndedOne.AccountNumber));

        clock.Advance(TimeSpan.FromSeconds(1));
        await processor.StartAsync(order.OrderId, new BankTransferInput(), None);
        var toTheNewOne = await SendAsync(merchant, order.OrderId);

        var latest = (await AttemptsOf(host, order.OrderId))[^1];
        Assert.Equal(("Paid", latest.RailReference), (toTheNewOne.Status, toTheNewOne.AccountNumber));
        Assert.NotEqual(first.RailReference, latest.RailReference);
    }

    [Fact]
    public async Task MoneyNotYetRecordedAsSentBack_IsAnsweredAsBeingReturned()
    {
        using var host = Host(services: services => services.Intercept<IBankCreditStore>());
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        FaultyStores.ControlOf(host.Services.GetRequiredService<IBankCreditStore>())
            .FailWhen("SaveAsync", arguments => ((BankCredit)arguments[0]!).Status == BankCreditStatus.Returned);

        var wrong = await SendAsync(merchant, order.OrderId, """{ "amount": 9999 }""");

        Assert.Equal(("BeingReturned", BankCreditReturnReasons.WrongAmount), (wrong.Status, wrong.ReturnReason));
    }

    [Fact]
    public async Task MoneyWhosePaymentCannotBeCompletedYet_IsAnsweredAsArrived()
    {
        using var host = Host(services: services => services.Intercept<IPaymentAttemptStore>());
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        await host.Services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, new BankTransferInput(), None);
        FaultyStores.ControlOf(host.Services.GetRequiredService<IPaymentAttemptStore>()).Fail("SaveAsync");

        var sent = await SendAsync(merchant, order.OrderId);

        Assert.Equal(("Arrived", (string?)null, "AwaitingFiatPayment"), (sent.Status, sent.ReturnReason, sent.Order.Status));
    }

    private WebApplicationFactory<Program> Host(
        ManualTimeProvider? clock = null,
        string provider = "Processor",
        Dictionary<string, string>? settings = null,
        Action<IServiceCollection>? services = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", provider);
            foreach (var (key, value) in settings ?? [])
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(collection =>
            {
                if (clock is not null)
                {
                    collection.AddSingleton<TimeProvider>(clock);
                }

                services?.Invoke(collection);
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static Task<IReadOnlyList<PaymentAttempt>> AttemptsOf(WebApplicationFactory<Program> host, Guid orderId) =>
        host.Services.GetRequiredService<IPaymentAttemptStore>().ListForOrderAsync(orderId, None);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid orderId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/sandbox/orders/{orderId}/bank-transfer", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<SandboxBankTransferResponse> SendAsync(HttpClient merchant, Guid orderId, string? body = null)
    {
        using var response = await PostAsync(merchant, orderId, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SandboxBankTransferResponse>())!;
    }

    private static async Task<HttpResponseMessage> RefundAsync(HttpClient merchant, Guid orderId, string amount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/orders/{orderId}/refunds", UriKind.Relative))
        {
            Content = JsonContent.Create(new { amount, currency = "INR", reason = "Item returned by the customer." }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await merchant.SendAsync(request);
    }

    private static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code;
}
