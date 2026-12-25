using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// What a merchant's person does with its money once signed in: refund a customer, answer or accept a dispute, say where the merchant is
/// paid. It is held to the same rules as the merchant's server and changes the same things.
/// </summary>
public sealed class MerchantDashboardActionTests(GatewayOfMerchants gateway) : IClassFixture<GatewayOfMerchants>
{
    private const string Account = SignedInMerchant.Account;
    private const string AnotherWallet = "0x3333333333333333333333333333333333333333";
    private const string Answer = "The books were delivered on 2 December and signed for.";

    [Fact]
    public async Task ARefundMadeOnThePage_IsARefundLikeAnyOther()
    {
        using var merchant = await gateway.MerchantAsync();
        var order = await merchant.PaidOrderAsync();

        using var response = await RefundAsync(merchant.Person, order.OrderId, 2_500m);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var refund = (await response.Content.ReadFromJsonAsync<RefundResponse>())!;
        Assert.Equal(
            (order.OrderId, "Succeeded", "2500.00", "INR", "Item returned by the customer."),
            (refund.OrderId, refund.Status, refund.Amount, refund.Currency, refund.Reason));
        Assert.Equal(refund, Assert.Single((await merchant.Server.GetFromJsonAsync<RefundResponse[]>($"/v1/orders/{order.OrderId}/refunds"))!));
        var ledger = (await merchant.Server.GetFromJsonAsync<LedgerEntryResponse[]>($"/v1/orders/{order.OrderId}/ledger"))!;
        Assert.Single(ledger, entry => entry.Kind == "FIAT_REFUNDED");
        var balance = (await merchant.Person.GetFromJsonAsync<MerchantBalanceResponse>($"{Account}/balance"))!;
        Assert.Equal([new AmountResponse("INR", "2500.00")], balance.OwedToGateway);
    }

    [Fact]
    public async Task ARefundSentAgainBecauseTheAnswerWasLost_IsNotMadeTwice()
    {
        using var merchant = await gateway.MerchantAsync();
        var order = await merchant.PaidOrderAsync();
        var another = await merchant.PaidOrderAsync();
        var key = Guid.NewGuid().ToString();

        using var first = await RefundAsync(merchant.Person, order.OrderId, 1_000m, key);
        using var again = await RefundAsync(merchant.Person, order.OrderId, 1_000m, key);
        using var changed = await RefundAsync(merchant.Person, order.OrderId, 2_000m, key);
        using var elsewhere = await RefundAsync(merchant.Person, another.OrderId, 1_000m, key);
        using var fromItsServer = await RefundAsync(merchant.Server, order.OrderId, 1_000m, key, "/v1/orders");
        using var keyless = await merchant.Person.PostAsJsonAsync(new Uri($"{Account}/payments/{order.OrderId}/refunds", UriKind.Relative), ABody(1_000m));

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first.StatusCode, again.StatusCode));
        Assert.Equal(await first.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync());
        Assert.Equal("true", again.Headers.GetValues("Idempotent-Replayed").Single());
        foreach (var other in new[] { changed, elsewhere, fromItsServer })
        {
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED"), (other.StatusCode, await DisputeFlows.CodeAsync(other)));
        }

        Assert.Equal((HttpStatusCode.BadRequest, "IDEMPOTENCY_KEY_REQUIRED"), (keyless.StatusCode, await DisputeFlows.CodeAsync(keyless)));
        Assert.Single((await merchant.Person.GetFromJsonAsync<MerchantRefundPageResponse>($"{Account}/refunds"))!.Refunds);
    }

    [Fact]
    public async Task ARefundOnThePage_IsHeldToTheSameRules()
    {
        using var merchant = await gateway.MerchantAsync();
        var order = await merchant.PaidOrderAsync();
        var unpaid = await merchant.OrderAsync();
        var inCrypto = await ApiFlows.CreateCryptoPaymentAsync(merchant.Server);

        foreach (var (paymentId, amount, status, code) in new[]
        {
            (order.OrderId, 10_000.01m, HttpStatusCode.UnprocessableEntity, "REFUND_EXCEEDS_PAYMENT"),
            (order.OrderId, 0m, HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST"),
            (unpaid.OrderId, 1m, HttpStatusCode.UnprocessableEntity, "REFUND_NOT_ALLOWED"),
            (inCrypto.PaymentId, 1m, HttpStatusCode.NotFound, "ORDER_NOT_FOUND"),
        })
        {
            using var response = await RefundAsync(merchant.Person, paymentId, amount);
            Assert.Equal((amount, status, code), (amount, response.StatusCode, await DisputeFlows.CodeAsync(response)));
        }

        Assert.Empty((await merchant.Person.GetFromJsonAsync<MerchantRefundPageResponse>($"{Account}/refunds"))!.Refunds);
    }

    [Fact]
    public async Task ADispute_IsAnsweredOrAcceptedOnThePage_OnceAndForAll()
    {
        using var merchant = await gateway.MerchantAsync();
        var contested = await merchant.DisputedAsync((await merchant.PaidOrderAsync()).OrderId, 4_000m);
        var accepted = await merchant.DisputedAsync((await merchant.PaidOrderAsync()).OrderId, 3_000m);

        var answered = await ApiFlows.PostAsync<DisputeResponse>(merchant.Person, $"{Account}/disputes/{contested.DisputeId}/evidence", new { text = Answer });
        var lost = await ApiFlows.PostAsync<DisputeResponse>(merchant.Person, $"{Account}/disputes/{accepted.DisputeId}/accept", new { });

        Assert.Equal(("UnderReview", Answer), (answered.Status, answered.Evidence!.Text));
        Assert.Equal(("Lost", "DISPUTE_ACCEPTED"), (lost.Status, lost.Cause));
        Assert.Equal(answered, await merchant.Server.GetFromJsonAsync<DisputeResponse>($"/v1/disputes/{contested.DisputeId}"));
        Assert.Equal(lost, await merchant.Server.GetFromJsonAsync<DisputeResponse>($"/v1/disputes/{accepted.DisputeId}"));

        // The same answer again is the same answer; another one is too late.
        Assert.Equal(answered, await ApiFlows.PostAsync<DisputeResponse>(merchant.Person, $"{Account}/disputes/{contested.DisputeId}/evidence", new { text = Answer }));
        var (status, code) = await merchant.PostAsync($"/disputes/{contested.DisputeId}/evidence", new { text = "Something else." });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, false), (status, string.IsNullOrEmpty(code)));
    }

    [Fact]
    public async Task WhereTheMerchantIsPaid_IsAddedAndWithdrawnOnThePage()
    {
        using var merchant = await gateway.MerchantAsync();
        var used = Assert.Single((await merchant.Person.GetFromJsonAsync<SettlementWalletResponse[]>($"{Account}/settlement/wallets"))!);

        var (added, wallet) = await merchant.PostAsync<SettlementWalletResponse>("/settlement/wallets", new { network = "ethereum", address = AnotherWallet, label = "Cold wallet" });
        var (known, same) = await merchant.PostAsync<SettlementWalletResponse>("/settlement/wallets", new { network = "ethereum", address = AnotherWallet, label = "Cold wallet" });
        var (_, withdrawn) = await merchant.PostAsync<SettlementWalletResponse>($"/settlement/wallets/{wallet.WalletId}/disable", new { });
        var (registered, account) = await merchant.PostAsync<PayoutDestinationResponse>(
            "/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var (_, closed) = await merchant.PostAsync<PayoutDestinationResponse>($"/payout-destinations/{account.DestinationId}/disable", new { });

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.OK, wallet), (added, known, same));
        Assert.Equal((AnotherWallet, "Cold wallet", "Active"), (wallet.Address, wallet.Label, wallet.Status));
        Assert.Equal((wallet.WalletId, "Disabled"), (withdrawn.WalletId, withdrawn.Status));
        Assert.Equal((HttpStatusCode.Created, "Active", "Disabled"), (registered, account.Status, closed.Status));
        Assert.NotEqual(used.WalletId, wallet.WalletId);

        // Its server reads the same: what is done here is done.
        Assert.Contains(withdrawn, (await merchant.Server.GetFromJsonAsync<SettlementWalletResponse[]>("/v1/settlement/wallets"))!);
        Assert.Contains(closed, (await merchant.Server.GetFromJsonAsync<PayoutDestinationResponse[]>("/v1/payout-destinations"))!);
    }

    /// <summary>The page tells the merchant both before it withdraws one (see <see cref="MerchantPageTests"/>).</summary>
    [Fact]
    public async Task APaymentBegunBefore_IsStillSentToAWithdrawnWallet_ButNeverPaidIntoAWithdrawnAccount()
    {
        using var merchant = await gateway.MerchantAsync();
        var wallet = Assert.Single((await merchant.Person.GetFromJsonAsync<SettlementWalletResponse[]>($"{Account}/settlement/wallets"))!);
        var (_, account) = await merchant.PostAsync<PayoutDestinationResponse>(
            "/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var order = await merchant.OrderAsync();
        var forTheWallet = await merchant.AskedInCryptoAsync();
        var forTheAccount = await merchant.AskedInCryptoAsync(settleIn: "INR");

        await merchant.PostAsync<SettlementWalletResponse>($"/settlement/wallets/{wallet.WalletId}/disable", new { });
        await merchant.PostAsync<PayoutDestinationResponse>($"/payout-destinations/{account.DestinationId}/disable", new { });
        await merchant.PayAsync(order);
        var paid = await ApiFlows.PostAsync<OrderResponse>(merchant.Server, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        var sent = await merchant.DepositAsync(forTheWallet);
        var waiting = await merchant.DepositAsync(forTheAccount);

        Assert.Equal(("Completed", wallet.Address), (paid.Status, paid.DestinationAddress));
        Assert.Equal(wallet.Address, sent.Settlement!.DestinationAddress);
        Assert.Equal(("Sold", account.DestinationId), (waiting.Status, waiting.PayoutDestinationId)); // the merchant's rupees are there, and wait for staff
        Assert.Null(waiting.Payout);
    }

    [Fact]
    public async Task ASuspendedMerchant_LooksAfterItsCustomers_AndCannotChangeWhereItIsPaid_ExceptToStopIt()
    {
        using var merchant = await gateway.MerchantAsync();
        var refunded = await merchant.PaidOrderAsync();
        var contested = await merchant.DisputedAsync((await merchant.PaidOrderAsync()).OrderId, 1_000m);
        var accepted = await merchant.DisputedAsync((await merchant.PaidOrderAsync()).OrderId, 1_000m);
        var (_, account) = await merchant.PostAsync<PayoutDestinationResponse>(
            "/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var wallet = Assert.Single((await merchant.Person.GetFromJsonAsync<SettlementWalletResponse[]>($"{Account}/settlement/wallets"))!);
        await KeptMerchants.SuspendAsync(gateway.Host, merchant.Kept);

        using var refund = await RefundAsync(merchant.Person, refunded.OrderId, 100m);
        Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        foreach (var (path, body, status, code) in new (string Path, object Body, HttpStatusCode Status, string? Code)[]
        {
            ($"/disputes/{contested.DisputeId}/evidence", new { text = Answer }, HttpStatusCode.OK, null),
            ($"/disputes/{accepted.DisputeId}/accept", new { }, HttpStatusCode.OK, null),
            ("/settlement/wallets", new { network = "ethereum", address = AnotherWallet }, HttpStatusCode.UnprocessableEntity, "MERCHANT_SUSPENDED"),
            ("/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatchingOther }, HttpStatusCode.UnprocessableEntity, "MERCHANT_SUSPENDED"),
            ($"/settlement/wallets/{wallet.WalletId}/disable", new { }, HttpStatusCode.OK, null),
            ($"/payout-destinations/{account.DestinationId}/disable", new { }, HttpStatusCode.OK, null),
        })
        {
            Assert.Equal((path, status, code), (path, (await merchant.PostAsync(path, body)) is var answer ? answer.Status : default, answer.Code));
        }
    }

    [Fact]
    public async Task OnlyWhoeverSignedInForTheMerchant_DoesThis_AndOnlyToItsOwn()
    {
        using var merchant = await gateway.MerchantAsync();
        using var another = await gateway.MerchantAsync();
        var order = await merchant.PaidOrderAsync();
        var dispute = await merchant.DisputedAsync((await merchant.PaidOrderAsync()).OrderId, 1_000m);
        var (_, account) = await merchant.PostAsync<PayoutDestinationResponse>(
            "/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var wallet = Assert.Single((await merchant.Person.GetFromJsonAsync<SettlementWalletResponse[]>($"{Account}/settlement/wallets"))!);
        using var reviewer = await gateway.Host.SignInReviewerAsync();
        using var stranger = gateway.Host.CreateClient();
        var ownThings = new (string Path, object Body, string NotFound)[]
        {
            ($"/payments/{order.OrderId}/refunds", ABody(1m), "ORDER_NOT_FOUND"),
            ($"/disputes/{dispute.DisputeId}/evidence", new { text = Answer }, "DISPUTE_NOT_FOUND"),
            ($"/disputes/{dispute.DisputeId}/accept", new { }, "DISPUTE_NOT_FOUND"),
            ($"/settlement/wallets/{wallet.WalletId}/disable", new { }, "WALLET_NOT_FOUND"),
            ($"/payout-destinations/{account.DestinationId}/disable", new { }, "PAYOUT_DESTINATION_NOT_FOUND"),
        };
        var additions = new (string Path, object Body)[]
        {
            ("/settlement/wallets", new { network = "ethereum", address = AnotherWallet }),
            ("/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatchingOther }),
        };

        foreach (var (path, body) in ownThings.Select(thing => (thing.Path, thing.Body)).Concat(additions))
        {
            Assert.Equal(
                (path, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized),
                (path, await StatusAsync(merchant.Server, path, body), await StatusAsync(reviewer, path, body), await StatusAsync(stranger, path, body)));
        }

        foreach (var (path, body, notFound) in ownThings)
        {
            Assert.Equal((path, HttpStatusCode.NotFound, notFound), (path, (await another.PostAsync(path, body)) is var answer ? answer.Status : default, answer.Code));
        }

        // None of it changed anything.
        Assert.Empty((await merchant.Person.GetFromJsonAsync<MerchantRefundPageResponse>($"{Account}/refunds"))!.Refunds);
        Assert.Equal(dispute, Assert.Single((await merchant.Person.GetFromJsonAsync<DisputeResponse[]>($"{Account}/disputes"))!));
        Assert.Equal(wallet, Assert.Single((await merchant.Person.GetFromJsonAsync<SettlementWalletResponse[]>($"{Account}/settlement/wallets"))!));
        Assert.Equal(account, Assert.Single((await merchant.Person.GetFromJsonAsync<PayoutDestinationResponse[]>($"{Account}/payout-destinations"))!));
    }

    [Fact]
    public async Task BeingSignedIn_TakesNoPayments()
    {
        using var merchant = await gateway.MerchantAsync();

        foreach (var path in new[] { "/v1/quotes", "/v1/orders", "/v1/crypto-payments", "/v1/sandbox/orders/00000000-0000-0000-0000-000000000001/confirm" })
        {
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, await StatusAsync(merchant.Person, path, new { }, prefix: string.Empty)));
        }
    }

    // ---- helpers ----

    private static object ABody(decimal amount) => new { amount, currency = "INR", reason = "Item returned by the customer." };

    private static async Task<HttpResponseMessage> RefundAsync(
        HttpClient who, Guid paymentId, decimal amount, string? key = null, string payments = $"{Account}/payments")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{payments}/{paymentId}/refunds", UriKind.Relative)) { Content = JsonContent.Create(ABody(amount)) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await who.SendAsync(request);
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient who, string path, object body, string prefix = Account)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{prefix}{path}", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await who.SendAsync(request);
        return response.StatusCode;
    }
}
