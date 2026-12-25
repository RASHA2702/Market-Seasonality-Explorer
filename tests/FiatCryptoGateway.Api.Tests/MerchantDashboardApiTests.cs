using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// What a merchant's person sees of its money once signed in. Whatever its own server can read too is the same answer, word for word; the
/// lists of payments and of refunds are the page's own.
/// </summary>
public sealed class MerchantDashboardApiTests(GatewayOfMerchants gateway) : IClassFixture<GatewayOfMerchants>
{
    private const string Account = SignedInMerchant.Account;

    private static readonly string[] Lists =
    [
        "/balance", "/statement", "/payments", "/refunds", "/disputes", "/settlement/wallets", "/payout-destinations",
    ];

    [Fact]
    public async Task WhatItsServerReads_TheSignedInMerchantReadsWordForWord()
    {
        using var merchant = await gateway.MerchantAsync();
        await ApiFlows.PostAsync<PayoutDestinationResponse>(
            merchant.Server, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var refunded = await merchant.PaidOrderAsync();
        await merchant.RefundAsync(refunded.OrderId, 2_500m);
        await merchant.DisputedAsync((await merchant.PaidOrderAsync()).OrderId);
        var today = gateway.Time.GetUtcNow().ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        foreach (var path in new[]
        {
            "/balance", "/statement", $"/statement?from={today}&to={today}&skip=1&limit=2", "/disputes", "/disputes?limit=1",
            "/settlement/wallets", "/payout-destinations",
        })
        {
            var answer = await merchant.Person.GetStringAsync($"{Account}{path}");
            Assert.Equal((path, await merchant.Server.GetStringAsync($"/v1{path}")), (path, answer));
            Assert.NotEqual((path, "[]"), (path, answer)); // two empty answers would prove nothing
        }

        var part = (await merchant.Person.GetFromJsonAsync<StatementResponse>($"{Account}/statement?skip=1&limit=2"))!;
        Assert.Equal((2, true), (part.Movements.Count, part.HasMore));
    }

    /// <summary>
    /// What the page says above the statement's totals: the merchant's share of a payment is what is left after our charges, and a wallet
    /// gets that share less the network fee. A bank account gets all of it, because what the payout costs was taken out before.
    /// </summary>
    [Fact]
    public async Task TheMerchantsShareOfAPayment_ReachesABankAccountWhole_AndAWalletLessTheNetworkFee()
    {
        using var merchant = await gateway.MerchantAsync();
        await ApiFlows.PostAsync<PayoutDestinationResponse>(
            merchant.Server,
            "/v1/payout-destinations",
            new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankMatching, ifsc = SandboxBeneficiaries.TestIfsc });
        var byCard = await merchant.PaidOrderAsync();
        var toItsWallet = await merchant.PaidInCryptoAsync();
        var toItsBank = await merchant.PaidInCryptoAsync(settleIn: "INR");
        gateway.Time.Advance(TimeSpan.FromMinutes(1));                                                               // the bank takes a moment
        await gateway.Host.Services.GetRequiredService<CryptoPaymentService>().ProcessPendingAsync(CancellationToken.None);

        var statement = (await merchant.Person.GetFromJsonAsync<StatementResponse>($"{Account}/statement"))!;

        Assert.Equal(("115.331843", "115.331843", "1.500000", "113.831843"), InTheStatement(byCard.OrderId, byCard.DestinationAmount));
        Assert.Equal(("115.911400", "115.911400", "1.500000", "114.411400"), InTheStatement(toItsWallet.PaymentId, toItsWallet.Settlement!.Amount));
        Assert.Equal(("9768.00", "9768.00", "5.00", "9768.00"), InTheStatement(toItsBank.PaymentId, toItsBank.Payout!.Amount));

        (string Share, string PaidOut, string NetworkFee, string Arrived) InTheStatement(Guid payment, string arrived)
        {
            var rows = statement.Movements.Where(movement => movement.OrderId == payment).ToDictionary(movement => movement.Type, movement => movement.Amount);
            return (rows["SettlementDue"], rows["SettlementSent"], rows["NetworkFee"], arrived);
        }
    }

    [Fact]
    public async Task ThePayments_AreListedNewestFirst_EachAsThePageNeedsIt()
    {
        using var merchant = await gateway.MerchantAsync();
        var paid = await merchant.PaidOrderAsync();
        await merchant.RefundAsync(paid.OrderId, 2_500m);
        await merchant.DisputedAsync(paid.OrderId, 1_000m);
        gateway.Time.Advance(TimeSpan.FromSeconds(1));
        var inCrypto = await ApiFlows.CreateCryptoPaymentAsync(merchant.Server);

        using var page = JsonDocument.Parse(await merchant.Person.GetStringAsync($"{Account}/payments"));

        Assert.False(page.RootElement.GetProperty("hasMore").GetBoolean());
        var rows = page.RootElement.GetProperty("payments");
        Assert.Equal(2, rows.GetArrayLength());
        AssertJson(
            $$"""
            {"paymentId":"{{inCrypto.PaymentId}}","kind":"CryptoPayment","status":"AwaitingDeposit","createdAt":{{Json(inCrypto.Events[0].OccurredAt)}},
             "customerId":"cust_verified","price":{"asset":"INR","amount":"10000.00"},"customerPays":{"asset":"USDC@ethereum","amount":"{{inCrypto.PayAmount}}"},
             "merchantGets":{"asset":"USDC@ethereum","amount":"{{inCrypto.Terms.SettlementAmount}}"},"refunded":null,"dispute":null}
            """,
            rows[0]);
        AssertJson(
            $$"""
            {"paymentId":"{{paid.OrderId}}","kind":"Order","status":"Completed","createdAt":{{Json(paid.Events[0].OccurredAt)}},
             "customerId":"cust_verified","price":{"asset":"INR","amount":"10000.00"},"customerPays":{"asset":"INR","amount":"10000.00"},
             "merchantGets":{"asset":"USDC@ethereum","amount":"{{paid.DestinationAmount}}"},"refunded":{"asset":"INR","amount":"2500.00"},"dispute":"Open"}
            """,
            rows[1]);
    }

    [Fact]
    public async Task ThePayments_AreReadAPageAtATime_AndSearched()
    {
        using var merchant = await gateway.MerchantAsync();
        var made = new List<Guid>();
        for (var count = 0; count < 3; count++)
        {
            made.Add((await merchant.OrderAsync()).OrderId);
            gateway.Time.Advance(TimeSpan.FromSeconds(1));
        }

        var first = await merchant.PaymentsAsync("?limit=2");
        var second = await merchant.PaymentsAsync($"?limit=2&before={first.Payments[^1].PaymentId}");
        var found = await merchant.PaymentsAsync($"?find=%20{made[1]}%20");
        var ofCustomer = await merchant.PaymentsAsync("?find=cust_verified&limit=1");
        var ofNobody = await merchant.PaymentsAsync("?find=cust_other");

        Assert.Equal([made[2], made[1]], first.Payments.Select(payment => payment.PaymentId));
        Assert.Equal([made[0]], second.Payments.Select(payment => payment.PaymentId));
        Assert.Equal((true, false), (first.HasMore, second.HasMore));
        Assert.Equal([made[1]], found.Payments.Select(payment => payment.PaymentId));
        Assert.Equal((made[2], true), (Assert.Single(ofCustomer.Payments).PaymentId, ofCustomer.HasMore));
        Assert.Equal((0, false), (ofNobody.Payments.Count, ofNobody.HasMore));
        Assert.Equal(
            (HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST"), await merchant.RefusalAsync($"/payments?before={Guid.NewGuid()}"));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST"), await merchant.RefusalAsync($"/payments?find={new string('x', 129)}"));
    }

    [Fact]
    public async Task OneOrder_IsWhatItsServerReads_WithHowItWasPaid_AndWhatCanStillGoBack()
    {
        using var merchant = await gateway.MerchantAsync();
        var order = await merchant.PaidOrderAsync();
        await merchant.RefundAsync(order.OrderId, 2_500m);

        using var shown = JsonDocument.Parse(await merchant.Person.GetStringAsync($"{Account}/payments/{order.OrderId}"));

        var payment = shown.RootElement;
        Assert.Equal(
            ["kind", "order", "quote", "cryptoPayment", "paidWith", "refunds", "disputes", "refundable"],
            payment.EnumerateObject().Select(property => property.Name));
        Assert.Equal("Order", payment.GetProperty("kind").GetString());
        AssertJson(await merchant.Server.GetStringAsync($"/v1/orders/{order.OrderId}"), payment.GetProperty("order"));
        AssertJson(await merchant.Server.GetStringAsync($"/v1/orders/{order.OrderId}/refunds"), payment.GetProperty("refunds"));
        var quote = payment.GetProperty("quote").Deserialize<QuoteResponse>(JsonSerializerOptions.Web)!; // the merchant's price for it
        Assert.Equal((order.QuoteId, "10000.00", "150.00", "27.00"), (quote.QuoteId, quote.SourceAmount, quote.ServiceFee, quote.Gst));
        Assert.Equal((order.DestinationAsset, order.DestinationAmount), (quote.DestinationAsset, quote.DestinationAmount));
        AssertJson("null", payment.GetProperty("cryptoPayment"));
        AssertJson("[]", payment.GetProperty("disputes"));
        AssertJson("""{"method":"Card","label":"Visa ····1111"}""", payment.GetProperty("paidWith"));
        var until = Json(order.Events[1].OccurredAt.AddDays(180));
        AssertJson(
            $$"""{"left":{"asset":"INR","amount":"7500.00"},"most":{"asset":"INR","amount":"7500.00"},"until":{{until}},"refusal":null}""",
            payment.GetProperty("refundable"));

        await merchant.DisputedAsync(order.OrderId);
        using var disputed = JsonDocument.Parse(await merchant.Person.GetStringAsync($"{Account}/payments/{order.OrderId}"));
        AssertJson(await merchant.Server.GetStringAsync($"/v1/orders/{order.OrderId}/disputes"), disputed.RootElement.GetProperty("disputes"));
        Assert.Equal(1, disputed.RootElement.GetProperty("disputes").GetArrayLength());
        var refusal = disputed.RootElement.GetProperty("refundable");
        Assert.Equal(
            (JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, "PAYMENT_DISPUTED"),
            (refusal.GetProperty("left").ValueKind, refusal.GetProperty("most").ValueKind, refusal.GetProperty("until").ValueKind,
                refusal.GetProperty("refusal").GetProperty("code").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(refusal.GetProperty("refusal").GetProperty("message").GetString()));
    }

    [Fact]
    public async Task WhatCanGoBackNow_IsLessThanWhatIsLeft_WhenTheMerchantOwesMuchAlready()
    {
        using var merchant = await gateway.MerchantAsync();
        var orders = new List<OrderResponse>();
        for (var count = 0; count < 3; count++)
        {
            orders.Add(await merchant.PaidOrderAsync("19000.00"));
        }

        await merchant.RefundAsync(orders[0].OrderId, 19_000m);
        await merchant.RefundAsync(orders[1].OrderId, 19_000m);
        using var shown = JsonDocument.Parse(await merchant.Person.GetStringAsync($"{Account}/payments/{orders[2].OrderId}"));

        var refundable = shown.RootElement.GetProperty("refundable");
        AssertJson("""{"asset":"INR","amount":"19000.00"}""", refundable.GetProperty("left"));
        AssertJson("""{"asset":"INR","amount":"12000.00"}""", refundable.GetProperty("most")); // what is free of the 50,000 it may owe
    }

    [Fact]
    public async Task OnePaymentInCrypto_IsWhatItsServerReads_AndNothingOfItCanBeRefundedHere()
    {
        using var merchant = await gateway.MerchantAsync();
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant.Server);

        using var shown = JsonDocument.Parse(await merchant.Person.GetStringAsync($"{Account}/payments/{payment.PaymentId}"));

        AssertJson(await merchant.Server.GetStringAsync($"/v1/crypto-payments/{payment.PaymentId}"), shown.RootElement.GetProperty("cryptoPayment"));
        AssertJson(
            """{"kind":"CryptoPayment","order":null,"quote":null,"paidWith":null,"refunds":[],"disputes":[],"refundable":null}""",
            Without(shown.RootElement, "cryptoPayment"));
    }

    [Fact]
    public async Task TheRefunds_OfAllPayments_AreListedNewestFirst_AsItsServerReadsThem()
    {
        using var merchant = await gateway.MerchantAsync();
        var first = await merchant.PaidOrderAsync();
        var second = await merchant.PaidOrderAsync();
        var made = new List<RefundResponse>();
        foreach (var order in new[] { first, second, first })
        {
            made.Add(await merchant.RefundAsync(order.OrderId, 100m));
            gateway.Time.Advance(TimeSpan.FromSeconds(1));
        }

        var page = (await merchant.Person.GetFromJsonAsync<MerchantRefundPageResponse>($"{Account}/refunds?limit=2"))!;
        var rest = (await merchant.Person.GetFromJsonAsync<MerchantRefundPageResponse>($"{Account}/refunds?limit=2&before={page.Refunds[^1].RefundId}"))!;

        Assert.Equal([made[2], made[1]], page.Refunds);
        Assert.Equal([made[0]], rest.Refunds);
        Assert.Equal((true, false), (page.HasMore, rest.HasMore));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST"), await merchant.RefusalAsync($"/refunds?before={first.OrderId}"));
    }

    [Fact]
    public async Task APaymentLookedInto_IsOnHoldEverywhere_AndNothingSaysMore()
    {
        using var merchant = await gateway.MerchantAsync();
        var held = await merchant.OrderAsync("20000.00");
        await merchant.PayAsync(held);

        var listed = await merchant.Person.GetStringAsync($"{Account}/payments");
        var shown = await merchant.Person.GetStringAsync($"{Account}/payments/{held.OrderId}");

        Assert.Equal("OnHold", Assert.Single((await merchant.PaymentsAsync()).Payments).Status);
        foreach (var text in new[] { listed, shown })
        {
            Assert.Contains("\"OnHold\"", text, StringComparison.Ordinal);
            foreach (var word in new[] { "review", "compliance", "risk", "frozen", "screen" })
            {
                Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task AnotherMerchantsMoney_IsNeitherShownNorAdmittedToExist()
    {
        using var merchant = await gateway.MerchantAsync();
        using var another = await gateway.MerchantAsync();
        var theirs = await another.PaidOrderAsync();
        await another.RefundAsync(theirs.OrderId, 100m);
        await another.DisputedAsync(theirs.OrderId, 100m);
        var theirsInCrypto = await ApiFlows.CreateCryptoPaymentAsync(another.Server);

        foreach (var id in new[] { theirs.OrderId, theirsInCrypto.PaymentId, Guid.NewGuid() })
        {
            Assert.Equal((HttpStatusCode.NotFound, "PAYMENT_NOT_FOUND"), await merchant.RefusalAsync($"/payments/{id}"));
        }

        Assert.Empty((await merchant.PaymentsAsync()).Payments);
        Assert.Empty((await merchant.PaymentsAsync($"?find={theirs.OrderId}")).Payments);
        Assert.Empty((await merchant.Person.GetFromJsonAsync<MerchantRefundPageResponse>($"{Account}/refunds"))!.Refunds);
        Assert.Equal("[]", await merchant.Person.GetStringAsync($"{Account}/disputes"));
        Assert.Empty((await merchant.Person.GetFromJsonAsync<StatementResponse>($"{Account}/statement"))!.Movements);
    }

    [Fact]
    public async Task ASuspendedMerchant_StillSeesEverything()
    {
        using var merchant = await gateway.MerchantAsync();
        var order = await merchant.PaidOrderAsync();
        await KeptMerchants.SuspendAsync(gateway.Host, merchant.Kept);

        foreach (var path in Lists.Append($"/payments/{order.OrderId}"))
        {
            using var response = await merchant.Person.GetAsync(new Uri($"{Account}{path}", UriKind.Relative));
            Assert.Equal((path, HttpStatusCode.OK), (path, response.StatusCode));
        }

        Assert.Equal([order.OrderId], (await merchant.PaymentsAsync()).Payments.Select(payment => payment.PaymentId));
    }

    [Fact]
    public async Task OnlyWhoeverSignedInForTheMerchant_SeesThis_AndNothingOfItIsKeptByABrowser()
    {
        using var merchant = await gateway.MerchantAsync();
        var order = await merchant.OrderAsync();
        using var reviewer = await gateway.Host.SignInReviewerAsync();
        using var stranger = gateway.Host.CreateClient();

        foreach (var path in Lists.Append($"/payments/{order.OrderId}"))
        {
            var uri = new Uri($"{Account}{path}", UriKind.Relative);
            using var shown = await merchant.Person.GetAsync(uri);
            using var system = await merchant.Server.GetAsync(uri);
            using var asReviewer = await reviewer.GetAsync(uri);
            using var asStranger = await stranger.GetAsync(uri);

            Assert.Equal(
                (path, HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized),
                (path, shown.StatusCode, system.StatusCode, asReviewer.StatusCode, asStranger.StatusCode));
            Assert.Equal((path, "no-store"), (path, shown.Headers.CacheControl?.ToString()));
        }

        // Nor does being signed in open what is for the merchant's server.
        foreach (var path in new[] { "/v1/balance", "/v1/statement", "/v1/disputes", $"/v1/orders/{order.OrderId}", "/v1/settlement/wallets", "/v1/payout-destinations" })
        {
            using var response = await merchant.Person.GetAsync(new Uri(path, UriKind.Relative));
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, response.StatusCode));
        }
    }

    // ---- helpers ----

    private static string Json(DateTimeOffset time) => JsonSerializer.Serialize(time);

    /// <summary>Compares the whole of two pieces of JSON, names, order and all; only the spacing may differ.</summary>
    private static void AssertJson(string expected, JsonElement actual)
    {
        using var parsed = JsonDocument.Parse(expected);
        Assert.Equal(JsonSerializer.Serialize(parsed.RootElement), JsonSerializer.Serialize(actual));
    }

    private static JsonElement Without(JsonElement element, string name) =>
        JsonSerializer.SerializeToElement(element.EnumerateObject().Where(property => property.Name != name).ToDictionary(property => property.Name, property => property.Value));
}
