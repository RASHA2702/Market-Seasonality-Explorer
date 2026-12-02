using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The compliance console page and the reviewer endpoints added for it.</summary>
public sealed partial class ReviewConsoleTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public async Task ConsolePage_IsLockedDownAndHoldsNoData()
    {
        using var browser = factory.CreateClient();

        using var response = await browser.GetAsync(new Uri("/review", UriKind.Relative));
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = NonceInPolicy().Match(policy).Groups[1].Value;
        Assert.NotEmpty(nonce);
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("form-action 'none'", policy, StringComparison.Ordinal); // no form can send a password anywhere by itself
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Contains($"<script nonce=\"{nonce}\">", page, StringComparison.Ordinal);
        Assert.Contains($"<style nonce=\"{nonce}\">", page, StringComparison.Ordinal);
        Assert.DoesNotContain("__NONCE__", page, StringComparison.Ordinal);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Contains("data-time-zone=\"Asia/Kolkata\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"username\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"current-password\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"one-time-code\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Reviewer key", page, StringComparison.Ordinal);
        Assert.Contains("[hidden] { display: none !important; }", page, StringComparison.Ordinal); // signed-out controls stay hidden
        foreach (var id in new[] { "count-open", "backup-state", "open-list", "backup-list", "email-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal); // the backups and alerts view
        }
        Assert.DoesNotMatch("(src|href)=\"(https?:)?//", page); // nothing loaded from other sites
    }

    [Fact]
    public async Task ConsolePage_ListsPaymentsInCrypto_AmongTheHeldAndFrozenOnes_AndDecidesThemThroughTheirOwnRoutes()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        // Both kinds are asked for, listed together, and told apart; each is decided through its own routes.
        Assert.Contains("api('/v1/review/queue'), api('/v1/review/frozen')", page, StringComparison.Ordinal);
        Assert.Contains("api('/v1/review/crypto-payments/queue'), api('/v1/review/crypto-payments/frozen')", page, StringComparison.Ordinal);
        Assert.Contains("renderHeld(held, cryptoHeld);", page, StringComparison.Ordinal);
        Assert.Contains("renderFrozen(frozen, cryptoFrozen);", page, StringComparison.Ordinal);
        Assert.Contains("base: '/v1/review/orders/' + item.orderId", page, StringComparison.Ordinal);
        Assert.Contains("base: '/v1/review/crypto-payments/' + item.paymentId", page, StringComparison.Ordinal);
        foreach (var decision in new[] { "decision('Approve', item.base + '/approve')", "decision('Reject', item.base + '/reject'", "decision('Freeze and report', item.base + '/freeze'", "decision('Release for refund', item.base + '/release')" })
        {
            Assert.Contains(decision, page, StringComparison.Ordinal);
        }

        Assert.Contains("text: 'In crypto'", page, StringComparison.Ordinal);
        Assert.Contains("'Paying wallet'", page, StringComparison.Ordinal);
        Assert.DoesNotContain("'/v1/review/orders/' + item.orderId + '/approve'", page, StringComparison.Ordinal);   // no decision is tied to orders alone any more
        Assert.Contains("'Order or payment'", page, StringComparison.Ordinal);                                        // a difference may be about either
    }

    [Fact]
    public async Task ConsolePage_OffersARefund_OnlyForACardOrUpiPaymentHeldByTheRiskRulesAlone()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        Assert.Contains("const heldForRiskAlone = (item) => item.kind === 'order' && item.reasons.length > 0 && item.reasons.every((reason) => reason.startsWith('RISK_'));", page, StringComparison.Ordinal);
        Assert.Contains("heldForRiskAlone(item) ? decision('Refund the customer', item.base + '/refund', { danger: true }) : null", page, StringComparison.Ordinal);
        Assert.Contains("can instead be refunded to the customer at once", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ListsPayoutsWaitingForAPerson_AndOffersOnlyTheDecisionsThatCanBeTaken()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        foreach (var id in new[] { "payouts", "count-payouts", "hint-payouts", "payout-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("class=\"tile\" href=\"#payouts\"", page, StringComparison.Ordinal);
        Assert.Contains("Payouts waiting</span>", page, StringComparison.Ordinal);
        Assert.Contains("byId('count-payouts').textContent = payouts.length;", page, StringComparison.Ordinal);
        Assert.Contains("const base = '/v1/review/crypto-payments/' + item.paymentId;", page, StringComparison.Ordinal);
        Assert.Contains("item.canRetry ? decision('Send again', base + '/retry-payout') : null", page, StringComparison.Ordinal);          // only what the API allows
        Assert.Contains("item.canRedirect ? decision('Send to the account in use', base + '/redirect-payout') : null", page, StringComparison.Ordinal);
        Assert.Contains("DESTINATION_WITHDRAWN: 'Account withdrawn', RETRIES_STOPPED: 'Not sent again by itself'", page, StringComparison.Ordinal);
        Assert.Contains("PAYOUT_DESTINATION_REJECTED: 'The bank sent it back'", page, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: item.destination })", page, StringComparison.Ordinal);                                      // masked, as the API gives it
        Assert.Contains("h('code', { text: item.merchantsCurrentDestination })", page, StringComparison.Ordinal);
        Assert.Contains("'none: the merchant has to add one'", page, StringComparison.Ordinal);
        Assert.Contains("history({ kind: 'crypto', base })", page, StringComparison.Ordinal);                                           // the full record, with the sale and payouts
        Assert.Contains("...(item.kind === 'crypto' ? saleAndPayouts(record) : [])", page, StringComparison.Ordinal);              // nodes, spread: never "null" or an array as text
        Assert.Contains("if (!record.sale && !record.payouts?.length) { return []; }", page, StringComparison.Ordinal);
        Assert.Contains("h('h3', { text: 'Sale of the crypto' })", page, StringComparison.Ordinal);
        Assert.Contains("p.completedAt ? when(p.completedAt) : 'not confirmed'", page, StringComparison.Ordinal);
        Assert.Contains("'No payouts are waiting for you.'", page, StringComparison.Ordinal);
        Assert.Contains("'destination-list', 'payout-list',", page, StringComparison.Ordinal);                                          // forgotten at sign-out like the rest
    }

    [Fact]
    public async Task ConsolePage_ListsPayoutAccountsToReview_WithTheTwoNamesToCompare_AndDecidesThemThroughTheirOwnRoutes()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        foreach (var id in new[] { "destinations", "count-destinations", "destination-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("api('/v1/review/payout-destinations')", page, StringComparison.Ordinal);
        Assert.Contains("renderDestinations(destinations);", page, StringComparison.Ordinal);
        Assert.Contains("['Name on the account', destination.holderName]", page, StringComparison.Ordinal);     // the bank's name, beside the merchant's own
        Assert.Contains("destination.merchantName", page, StringComparison.Ordinal);
        Assert.Contains("decision('Approve', '/v1/review/payout-destinations/' + destination.destinationId + '/approve')", page, StringComparison.Ordinal);
        Assert.Contains("decision('Reject', '/v1/review/payout-destinations/' + destination.destinationId + '/reject', { danger: true })", page, StringComparison.Ordinal);
        Assert.Contains("destination.screening === 'Blocked' ? null : decision('Approve'", page, StringComparison.Ordinal);   // a sanctioned holder can only be rejected
        Assert.Contains("'wallet-list', 'destination-list',", page, StringComparison.Ordinal);                               // forgotten at sign-out like the rest
        Assert.Contains("byId('count-destinations').textContent = destinations.length;", page, StringComparison.Ordinal);
        Assert.Contains("'No payout accounts are waiting for review.'", page, StringComparison.Ordinal);
        Assert.Contains("text: 'Name: ' + destination.nameMatch.toLowerCase()", page, StringComparison.Ordinal);
        Assert.Contains("(destination.nameMatch === 'Matched' ? '' : ' warn')", page, StringComparison.Ordinal);                // anything but a match is flagged
        Assert.Contains("text: 'Screening: ' + destination.screening", page, StringComparison.Ordinal);
        Assert.Contains("(destination.screening === 'Low' ? '' : ' warn')", page, StringComparison.Ordinal);
        Assert.Contains("destination.kind === 'UpiAddress' ? 'UPI address' : 'Bank account'", page, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: destination.display })", page, StringComparison.Ordinal);                             // the masked form, in code type like an address
        Assert.Contains("wallets, destinations, payouts, runs", page, StringComparison.Ordinal);                                  // asked for, and taken, in the same order
        Assert.Contains("api('/v1/review/settlement-wallets'),\n      api('/v1/review/payout-destinations'), api('/v1/review/crypto-payments/payouts'),\n      api('/v1/review/reconciliation/runs?limit=60')", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("renderWallets(wallets);\n    renderDestinations(destinations);\n    renderPayouts(payouts);\n    renderReconciliation(runs);", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("class=\"tile\" href=\"#destinations\"", page, StringComparison.Ordinal);
        Assert.Contains("Payout accounts to review</span>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedNotifications_SayWhatEachOneIsAbout_WhateverItIsAbout()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        Assert.Contains("payment_order: 'Order', crypto_payment: 'Payment', settlement_wallet: 'Wallet', payout_destination: 'Payout account'", page, StringComparison.Ordinal);
        Assert.Contains("(aboutNames[delivery.about] ?? 'Item')", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGivenUpNotificationAboutAPayoutAccount_IsListedForReviewers_AndCanBeSentAgain()
    {
        var sender = new SwitchableSender();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Webhooks:MaxAttempts", "1");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", "test-only-merchant-webhook-secret-0123456789");
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        var (merchantA, _, reviewer) = await ClientsAsync(host);
        using var registered = await merchantA.PostAsJsonAsync(
            new Uri("/v1/payout-destinations", UriKind.Relative), new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var destination = (await registered.Content.ReadFromJsonAsync<PayoutDestinationResponse>())!;
        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var failed = await reviewer.GetFromJsonAsync<List<FailedDeliveryResponse>>("/v1/review/webhooks/failed");

        var failure = Assert.Single(failed!, delivery => delivery.About == "payout_destination");
        Assert.Equal((destination.DestinationId, "client-a", "payout_destination.status_changed", "HTTP_500"), (failure.AboutId, failure.Merchant, failure.EventType, failure.LastError));
        sender.Fail = false;
        using var retried = await reviewer.PostAsync(new Uri($"/v1/review/webhooks/{failure.EventId}/retry", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var deliveries = await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/payout-destinations/{destination.DestinationId}/webhooks");
        Assert.Equal("Delivered", Assert.Single(deliveries!).Status);
    }

    [Fact]
    public async Task ConsolePage_CanBeTurnedOff()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Review:ConsoleEnabled", "false"));
        using var browser = host.CreateClient();

        using var response = await browser.GetAsync(new Uri("/review", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task FailedNotifications_AreListedForReviewers_AndCanBeSentAgain()
    {
        var sender = new SwitchableSender();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Webhooks:MaxAttempts", "1");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", "test-only-merchant-webhook-secret-0123456789");
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        var (merchantA, merchantB, reviewer) = await ClientsAsync(host);
        var withWebhook = await ApiFlows.CreateOrderAsync(merchantA);
        var withoutWebhook = await ApiFlows.CreateOrderAsync(merchantB); // client-b has no webhook: not a failure
        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var failed = await reviewer.GetFromJsonAsync<List<FailedDeliveryResponse>>("/v1/review/webhooks/failed");
        var orderFailure = Assert.Single(failed!, delivery => delivery.About == "payment_order");
        Assert.Equal((withWebhook.OrderId, "client-a", "HTTP_500", 1), (orderFailure.AboutId, orderFailure.Merchant, orderFailure.LastError, orderFailure.Attempts));
        Assert.DoesNotContain(failed!, delivery => delivery.AboutId == withoutWebhook.OrderId);
        using var merchantLooks = await merchantA.GetAsync(new Uri("/v1/review/webhooks/failed", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Forbidden, merchantLooks.StatusCode);

        sender.Fail = false; // the merchant fixed its endpoint
        using var retried = await reviewer.PostAsync(new Uri($"/v1/review/webhooks/{orderFailure.EventId}/retry", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        Assert.DoesNotContain((await reviewer.GetFromJsonAsync<List<FailedDeliveryResponse>>("/v1/review/webhooks/failed"))!, d => d.EventId == orderFailure.EventId);
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var deliveries = await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/orders/{withWebhook.OrderId}/webhooks");
        Assert.Equal("Delivered", Assert.Single(deliveries!).Status);

        using var again = await reviewer.PostAsync(new Uri($"/v1/review/webhooks/{orderFailure.EventId}/retry", UriKind.Relative), null);
        Assert.Equal("DELIVERY_NOT_FAILED", (await again.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task FrozenPayments_AreListedUntilReleased()
    {
        using var host = factory.WithWebHostBuilder(_ => { });
        var (merchant, _, reviewer) = await ClientsAsync(host);
        var order = await ApiFlows.CreateOrderAsync(merchant, reviewer, SandboxWalletScreening.HighRiskAddress);
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/pay", new { });
        await ApiFlows.PostAsync<ReviewOrderResponse>(reviewer, $"/v1/review/orders/{order.OrderId}/reject", new { reason = "Linked to fraud." });
        await ApiFlows.PostAsync<ReviewOrderResponse>(reviewer, $"/v1/review/orders/{order.OrderId}/freeze", new { reason = "Reported.", reportReference = "STR-31" });

        var frozen = await reviewer.GetFromJsonAsync<List<ReviewQueueItemResponse>>("/v1/review/frozen");
        var item = Assert.Single(frozen!, entry => entry.OrderId == order.OrderId);
        Assert.Equal(("Frozen", "STR-31", false), (item.Status, item.ReportReference, item.Overdue));

        await ApiFlows.PostAsync<ReviewOrderResponse>(reviewer, $"/v1/review/orders/{order.OrderId}/release", new { reason = "Release instructed." });
        Assert.DoesNotContain((await reviewer.GetFromJsonAsync<List<ReviewQueueItemResponse>>("/v1/review/frozen"))!, entry => entry.OrderId == order.OrderId);
    }

    private static async Task<(HttpClient MerchantA, HttpClient MerchantB, HttpClient Reviewer)> ClientsAsync(WebApplicationFactory<Program> host)
    {
        static HttpClient With(WebApplicationFactory<Program> host, string key)
        {
            var client = host.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            return client;
        }

        return (With(host, GatewayApiFactory.ClientAKey), With(host, GatewayApiFactory.ClientBKey), await host.SignInReviewerAsync());
    }

    [GeneratedRegex("'nonce-([^']+)'")]
    private static partial Regex NonceInPolicy();

    private sealed class SwitchableSender : IWebhookSender
    {
        public bool Fail { get; set; } = true;

        public Task<WebhookDeliveryResult> SendAsync(Uri url, Guid eventId, string body, string signature, CancellationToken cancellationToken) =>
            Task.FromResult(Fail ? WebhookDeliveryResult.Failed("HTTP_500") : WebhookDeliveryResult.Success);
    }
}
