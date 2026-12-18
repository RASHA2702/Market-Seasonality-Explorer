using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Payments the customer makes in crypto, as a merchant uses them: over HTTP, with the simulated network standing in.</summary>
public sealed class CryptoPaymentApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ANewPayment_TellsTheMerchantWhatToAskTheCustomerFor()
    {
        using var merchant = await MerchantWithWalletAsync(factory);

        using var response = await SendCreateAsync(merchant, Body(), Guid.NewGuid().ToString());
        var payment = (await response.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(("AwaitingDeposit", "cust_verified", "INR", "10000.00"), (payment.Status, payment.CustomerId, payment.PriceCurrency, payment.PriceAmount));
        Assert.Equal(("USDC@ethereum", "118.000000", "ethereum"), (payment.PayAsset, payment.PayAmount, payment.Network));
        Assert.Matches("^0x[0-9a-f]{40}$", payment.DepositAddress);
        Assert.Equal(("1.770000", "0.318600", "1.500000", "114.411400", "USDC@ethereum"),
            (payment.Terms.ServiceFee, payment.Terms.Gst, payment.Terms.NetworkFee, payment.Terms.SettlementAmount, payment.Terms.SettlementAsset));
        Assert.Equal("0.0118", payment.Terms.MarketRate);
        Assert.Equal(factory.Time.GetUtcNow().AddMinutes(30), payment.PayBy);
        Assert.Null(payment.Deposit);
        Assert.Null(payment.Settlement);
        Assert.Null(payment.Refund);
        var step = Assert.Single(payment.Events);
        Assert.Equal((1, (string?)null, "AwaitingDeposit", "PAYMENT_CREATED"), (step.Sequence, step.From, step.To, step.Reason));
    }

    [Fact]
    public async Task ARetriedRequest_ReplaysTheFirstAnswer_AndAReusedKeyIsRefused()
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var key = Guid.NewGuid().ToString();

        using var first = await SendCreateAsync(merchant, Body(), key);
        using var again = await SendCreateAsync(merchant, Body(), key);
        using var different = await SendCreateAsync(merchant, Body(amount: 20_000m), key);
        using var noKey = await merchant.PostAsync(new Uri("/v1/crypto-payments", UriKind.Relative), JsonContent.Create(new { }));

        var created = (await first.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;
        var replayed = (await again.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;
        Assert.Equal(created.PaymentId, replayed.PaymentId);
        Assert.Equal("true", again.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, different.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await different.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await noKey.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Theory]
    [InlineData("{}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"customerId\":\"cust_verified\"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceCurrency\":\"INR\",\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_verified\"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_verified\"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceCurrency\":\" \",\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_verified\"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\" \",\"customerId\":\"cust_verified\"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\",\"customerId\":\" \"}", HttpStatusCode.BadRequest, "INVALID_REQUEST")]
    [InlineData("not json", HttpStatusCode.BadRequest, "INVALID_JSON")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\"BTC@bitcoin\",\"customerId\":\"cust_verified\"}", HttpStatusCode.UnprocessableEntity, "UNSUPPORTED_ASSET")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_unverified\"}", HttpStatusCode.UnprocessableEntity, "KYC_REQUIRED")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_sanctioned\"}", HttpStatusCode.UnprocessableEntity, "ORDER_NOT_PERMITTED")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_nobody\"}", HttpStatusCode.NotFound, "CUSTOMER_NOT_FOUND")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":100,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_verified\"}", HttpStatusCode.UnprocessableEntity, "BELOW_MINIMUM_AMOUNT")]
    [InlineData("{\"priceCurrency\":\"INR\",\"priceAmount\":10000.001,\"payAsset\":\"USDC@ethereum\",\"customerId\":\"cust_verified\"}", HttpStatusCode.UnprocessableEntity, "AMOUNT_PRECISION")]
    public async Task ARequestThatCannotBeServed_IsRefusedWithAStableCode(string body, HttpStatusCode status, string code)
    {
        using var merchant = await MerchantWithWalletAsync(factory);

        using var response = await SendCreateAsync(merchant, body, Guid.NewGuid().ToString());

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task AMerchantWithoutAWalletOnTheNetwork_CannotTakePaymentsThere()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientBKey);       // registered no wallet

        using var response = await SendCreateAsync(merchant, Body(), Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("NO_SETTLEMENT_WALLET", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task AcceptedAssets_AreListedForTheMerchant()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        var assets = await merchant.GetFromJsonAsync<List<AssetResponse>>("/v1/crypto-payments/assets");

        Assert.Equal(
            ["USDC@ethereum", "USDT@ethereum", "USDC@polygon", "USDT@polygon", "USDC@solana", "USDT@solana", "USDT@tron"],
            assets!.Select(asset => asset.Id));
    }

    [Fact]
    public async Task ThePaymentsAreNotOpenToStrangersOrToTheWrongMerchant()
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var payment = await CreateAsync(merchant);
        using var other = factory.CreateClientFor(GatewayApiFactory.ClientBKey);
        using var anonymous = factory.CreateClient();

        using var wrongMerchant = await other.GetAsync(new Uri($"/v1/crypto-payments/{payment.PaymentId}", UriKind.Relative));
        using var wrongLedger = await other.GetAsync(new Uri($"/v1/crypto-payments/{payment.PaymentId}/ledger", UriKind.Relative));
        using var wrongSimulation = await other.PostAsJsonAsync(new Uri($"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", UriKind.Relative), new { });
        using var unknown = await merchant.GetAsync(new Uri($"/v1/crypto-payments/{Guid.NewGuid()}", UriKind.Relative));
        using var noKey = await anonymous.GetAsync(new Uri($"/v1/crypto-payments/{payment.PaymentId}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, wrongMerchant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongLedger.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongSimulation.StatusCode);
        Assert.Equal("PAYMENT_NOT_FOUND", (await wrongMerchant.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);
    }

    [Fact]
    public async Task APaidPayment_IsSettledAndTheBooksBalance()
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);

        var confirming = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { confirmed = false });
        Assert.Equal("Confirming", confirming.Status);
        Assert.Equal(("118.000000", 0), (confirming.Deposit!.Amount, confirming.Deposit.Confirmations));

        var sent = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/confirm", new { });
        Assert.Equal("SettlementSent", sent.Status);
        Assert.Equal((12, "114.411400", "0x1111111111111111111111111111111111111111"),
            (sent.Deposit!.Confirmations, sent.Settlement!.Amount, sent.Settlement.DestinationAddress));
        Assert.Equal(0, sent.Settlement.Confirmations);
        Assert.Equal(sent.Events.Single(step => step.To == "ReadyToSettle").OccurredAt, sent.SettlementDueAt);      // on the standard schedule: the moment it was approved

        var done = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/confirm", new { blocks = 12 });
        Assert.Equal("Completed", done.Status);
        Assert.Equal(12, done.Settlement!.Confirmations);

        var read = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(
            [("AwaitingDeposit", 1), ("Confirming", 2), ("Received", 3), ("ReadyToSettle", 4), ("SettlementSent", 5), ("Completed", 6)],
            read.Events.Select(step => (step.To, step.Sequence)));
        Assert.Equal(done.Events, read.Events);

        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>($"/v1/crypto-payments/{created.PaymentId}/ledger"))!;
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], ledger.Select(entry => entry.Kind));
        var held = ledger.SelectMany(entry => entry.Lines)
            .Where(line => line.Account == "liabilities:funds_held_for_customers")
            .Sum(line => (line.Side == "Debit" ? 1 : -1) * decimal.Parse(line.Amount, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(0m, held);                                                  // nothing of the customer's is left held
    }

    [Fact]
    public async Task OnADailySchedule_AnApprovedPayment_ShowsWhenItFallsDue_AndTheMerchantIsSentThen()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        var due = new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);               // approved before the 18:00 cut-off, a day to wait
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Settlement:Schedule:Mode", "Daily");
            builder.UseSetting("Gateway:Settlement:Schedule:CutOff", "18:00");
            builder.UseSetting("Gateway:Settlement:Schedule:DelayDays", "1");
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        using var merchant = await MerchantWithWalletAsync(host);
        var created = await CreateAsync(merchant);
        Assert.Null(created.SettlementDueAt);                                                // not approved yet, so no day is fixed
        Assert.Null((await merchant.GetFromJsonAsync<MerchantBalanceResponse>("/v1/balance"))!.NextSettlementAt);

        var waiting = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });

        Assert.Equal(("ReadyToSettle", due), (waiting.Status, waiting.SettlementDueAt));
        Assert.Null(waiting.Settlement);
        var sweep = host.Services.GetRequiredService<CryptoPaymentService>();
        await sweep.ProcessPendingAsync(CancellationToken.None);
        var stillWaiting = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("ReadyToSettle", due), (stillWaiting.Status, stillWaiting.SettlementDueAt));
        var balance = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>("/v1/balance"))!;
        Assert.Equal(["115.911400 USDC@ethereum"], balance.WaitingToSettle.Select(money => $"{money.Amount} {money.Asset}"));
        Assert.Equal(due, balance.NextSettlementAt);                                         // the balance says when the merchant is next paid

        clock.Advance(due - clock.GetUtcNow());
        await sweep.ProcessPendingAsync(CancellationToken.None);

        var sent = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("SettlementSent", due, "114.411400"), (sent.Status, sent.SettlementDueAt, sent.Settlement!.Amount));
        Assert.Equal(due, sent.Events[^1].OccurredAt);
        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>($"/v1/crypto-payments/{created.PaymentId}/ledger"))!;
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], ledger.Select(entry => entry.Kind));
        var settled = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>("/v1/balance"))!;
        Assert.Empty(settled.WaitingToSettle);
        Assert.Null(settled.NextSettlementAt);
    }

    [Fact]
    public async Task TheBalanceSaysWhenTheMerchantIsNextPaid_WhetherTheEarliestPaymentWaitingIsACardOneOrAStablecoinOne()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        var cardDue = new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);             // bought at 12:00, before the 18:00 cut-off, a day to wait
        var coinDue = new DateTimeOffset(2026, 11, 26, 18, 0, 0, TimeSpan.Zero);             // approved at 19:00, after it: a day later
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Settlement:Schedule:Mode", "Daily");
            builder.UseSetting("Gateway:Settlement:Schedule:CutOff", "18:00");
            builder.UseSetting("Gateway:Settlement:Schedule:DelayDays", "1");
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        using var merchant = await MerchantWithWalletAsync(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var bought = await PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/pay", new { });
        clock.Advance(TimeSpan.FromHours(7));
        var created = await CreateAsync(merchant);
        var approved = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        var onRamp = host.Services.GetRequiredService<Application.OnRamp.OnRampService>();
        var payments = host.Services.GetRequiredService<CryptoPaymentService>();

        Assert.Equal(("CryptoPurchased", cardDue, "ReadyToSettle", coinDue), (bought.Status, bought.SettlementDueAt, approved.Status, approved.SettlementDueAt));
        Assert.Equal(cardDue, (await ReadBalanceAsync(merchant)).NextSettlementAt);          // the card payment falls due first

        clock.Advance(cardDue - clock.GetUtcNow());
        await onRamp.ProcessPendingOrdersAsync(CancellationToken.None);
        await payments.ProcessPendingAsync(CancellationToken.None);
        Assert.Equal(coinDue, (await ReadBalanceAsync(merchant)).NextSettlementAt);          // then the stablecoin payment

        clock.Advance(coinDue - clock.GetUtcNow());
        await onRamp.ProcessPendingOrdersAsync(CancellationToken.None);
        await payments.ProcessPendingAsync(CancellationToken.None);
        Assert.Null((await ReadBalanceAsync(merchant)).NextSettlementAt);
    }

    [Theory]
    [InlineData(100, "98.500000", "DEPOSIT_AMOUNT_MISMATCH")]
    [InlineData(150, "148.500000", "DEPOSIT_AMOUNT_MISMATCH")]
    public async Task AWrongAmount_IsRefundedToTheCustomer_AndTheMerchantIsToldWhy(int sent, string refunded, string reason)
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);

        var payment = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { amount = sent });

        Assert.Equal("Refunded", payment.Status);
        Assert.Equal((refunded, "1.500000"), (payment.Refund!.Amount, payment.Refund.FeeKept));
        Assert.Null(payment.Settlement);
        Assert.Contains(payment.Events, step => step.To == "RefundPending" && step.Reason == reason);
        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>($"/v1/crypto-payments/{created.PaymentId}/ledger"))!;
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_REFUNDED"], ledger.Select(entry => entry.Kind));
    }

    [Theory]
    [InlineData("0x7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e")]   // a risky wallet: held for a person
    [InlineData("0x5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a")]   // a blocked one: rejected
    [InlineData("0xfa11fa11fa11fa11fa11fa11fa11fa11fa11fa11")]   // the screening provider down
    public async Task ARiskyPayer_LooksTheSameToTheMerchantWhateverTheReason(string payer)
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);

        using var response = await merchant.PostAsJsonAsync(
            new Uri($"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", UriKind.Relative), new { from = payer });
        var text = await response.Content.ReadAsStringAsync();
        var payment = JsonSerializer.Deserialize<CryptoPaymentResponse>(text, WebJson)!;

        Assert.Equal("OnHold", payment.Status);
        Assert.Equal(("OnHold", "ON_HOLD"), (payment.Events[^1].To, payment.Events[^1].Reason));
        Assert.Null(payment.Settlement);
        Assert.Null(payment.Refund);
        foreach (var word in new[] { "Reject", "REJECT", "Frozen", "FROZEN", "Review", "REVIEW", "risk", "Risk", "BLOCKED", "SCREENING", "Compliance", payer })
        {
            Assert.DoesNotContain(word, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task APaymentNobodyPays_ExpiresAfterItsWindow()
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);
        factory.Time.Advance(TimeSpan.FromMinutes(31));

        var payment = await PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/confirm", new { blocks = 1 });

        Assert.Equal("Expired", payment.Status);
        Assert.Equal(("PAYMENT_WINDOW_ELAPSED", 2), (payment.Events[^1].Reason, payment.Events[^1].Sequence));
    }

    [Theory]
    [InlineData("{\"from\":\"not an address\"}", "INVALID_ADDRESS")]
    [InlineData("{\"from\":\"0x123\"}", "INVALID_ADDRESS")]
    public async Task ASimulatedTransferFromAnInvalidWallet_IsRefused(string body, string code)
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);

        using var response = await merchant.PostAsync(
            new Uri($"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", UriKind.Relative),
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1_001)]
    [InlineData(-5)]
    public async Task SimulatedBlocks_AreLimited(int blocks)
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);

        using var response = await merchant.PostAsJsonAsync(
            new Uri($"/v1/sandbox/crypto-payments/{created.PaymentId}/confirm", UriKind.Relative), new { blocks });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("INVALID_REQUEST", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task ThePaymentsOfTheSweep_AreMovedOnWithoutAnyoneAsking()
    {
        using var merchant = await MerchantWithWalletAsync(factory);
        var created = await CreateAsync(merchant);
        var chain = factory.Services.GetRequiredService<SandboxChain>();
        chain.Send(SandboxCryptoPaymentProvider.TestPayerAddress("ethereum"), created.DepositAddress, new FiatCryptoGateway.Domain.Assets.Money(
            118m, factory.Services.GetRequiredService<FiatCryptoGateway.Domain.Assets.AssetCatalog>().Get(SandboxAssets.UsdcEthereum)));
        chain.Mine(12);

        await factory.Services.GetRequiredService<CryptoPaymentService>().ProcessPendingAsync(CancellationToken.None);

        var payment = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal("SettlementSent", payment.Status);
    }

    [Fact]
    public async Task TheBackgroundWorker_MovesPaymentsOnByItself()
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Processing:Enabled", "true");
            builder.UseSetting("Gateway:Processing:IntervalSeconds", "1");
        });
        using var merchant = await MerchantWithWalletAsync(host);
        var created = await CreateAsync(merchant);
        var usdc = host.Services.GetRequiredService<FiatCryptoGateway.Domain.Assets.AssetCatalog>().Get(SandboxAssets.UsdcEthereum);
        var chain = host.Services.GetRequiredService<SandboxChain>();
        chain.Send(SandboxCryptoPaymentProvider.TestPayerAddress("ethereum"), created.DepositAddress, new FiatCryptoGateway.Domain.Assets.Money(118m, usdc));
        chain.Mine(12);

        // Nobody asks: the worker looks at every payment waiting on the network and pays the merchant.
        var status = "AwaitingDeposit";
        for (var waited = 0; waited < 100 && status != "SettlementSent"; waited++)
        {
            status = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!.Status;
            if (status != "SettlementSent")
            {
                await Task.Delay(100);
            }
        }

        Assert.Equal("SettlementSent", status);
    }

    [Fact]
    public async Task MerchantWebhooks_AreSignedOrderedAndRevealNoComplianceDetail()
    {
        var sender = new RecordingWebhookSender();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", WebhookSecret);
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        using var merchant = await MerchantWithWalletAsync(host);
        var created = await CreateAsync(merchant);
        await PostAsync<CryptoPaymentResponse>(
            merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { from = "0x7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e" });

        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var now = factory.Time.GetUtcNow();
        var deliveries = sender.Sent
            .Where(delivery => JsonDocument.Parse(delivery.Body).RootElement.GetProperty("type").GetString() == "crypto_payment.status_changed")
            .ToList();
        Assert.All(deliveries, delivery =>
        {
            Assert.Equal(new Uri("https://merchant.example/hooks"), delivery.Url);
            Assert.True(WebhookSignature.Verify(WebhookSecret, delivery.Signature, delivery.Body, now, TimeSpan.FromMinutes(5)));
            foreach (var word in new[] { "Reject", "REJECT", "Frozen", "FROZEN", "Review", "REVIEW", "risk", "Compliance" })
            {
                Assert.DoesNotContain(word, delivery.Body, StringComparison.Ordinal);
            }
        });
        var data = deliveries.Select(delivery => JsonDocument.Parse(delivery.Body).RootElement.GetProperty("data")).ToList();
        Assert.Equal(
            ["AwaitingDeposit", "Confirming", "Received", "OnHold"],
            data.Select(item => item.GetProperty("status").GetString()));
        Assert.Equal([1, 2, 3, 4], data.Select(item => item.GetProperty("sequence").GetInt32()));
        Assert.All(data, item => Assert.Equal(created.PaymentId, item.GetProperty("paymentId").GetGuid()));

        // The merchant's own view numbers the same events the same way.
        var view = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(view.Events.Select(step => (step.Sequence, step.To)), data.Select(item => (item.GetProperty("sequence").GetInt32(), item.GetProperty("status").GetString()!)));
    }

    // ---- helpers ----

    /// <summary>A client of merchant A whose active Ethereum settlement wallet is registered (a low-risk test address).</summary>
    private static async Task<HttpClient> MerchantWithWalletAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host)
    {
        var merchant = host.CreateClient();
        merchant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GatewayApiFactory.ClientAKey);
        using var registered = await merchant.PostAsJsonAsync(
            new Uri("/v1/settlement/wallets", UriKind.Relative), new { network = "ethereum", address = ApiFlows.Address });
        Assert.True(registered.IsSuccessStatusCode, await registered.Content.ReadAsStringAsync());
        return merchant;
    }

    private static string Body(decimal amount = 10_000m, string customer = "cust_verified") =>
        JsonSerializer.Serialize(new { priceCurrency = "INR", priceAmount = amount, payAsset = "USDC@ethereum", customerId = customer }, WebJson);

    private static async Task<HttpResponseMessage> SendCreateAsync(HttpClient merchant, string body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/crypto-payments", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key);
        return await merchant.SendAsync(request);
    }

    private static async Task<CryptoPaymentResponse> CreateAsync(HttpClient merchant)
    {
        using var response = await SendCreateAsync(merchant, Body(), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;
    }

    private static Task<T> PostAsync<T>(HttpClient client, string path, object body) => ApiFlows.PostAsync<T>(client, path, body);

    private static async Task<MerchantBalanceResponse> ReadBalanceAsync(HttpClient merchant) =>
        (await merchant.GetFromJsonAsync<MerchantBalanceResponse>("/v1/balance"))!;
}
