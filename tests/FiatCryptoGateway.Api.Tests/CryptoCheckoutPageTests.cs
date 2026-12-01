using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The hosted page a customer pays a payment in crypto on, driven over HTTP as a browser would.</summary>
public sealed class CryptoCheckoutPageTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly string[] ComplianceWords = ["hold", "review", "reject", "frozen", "compliance", "risk", "sanction", "report"];

    [Fact]
    public async Task Customer_SeesWhatToSendAndWhere_ThenPaysFromATestWallet()
    {
        using var host = Host(displayName: "Acme Books", returnUrl: "https://merchant.example/return?from=pay");
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        var path = payment.CheckoutUrl.AbsolutePath;
        var token = payment.CheckoutUrl.Segments[^1];

        var page = await browser.GetStringAsync(path);

        Assert.StartsWith("/pay/", path, StringComparison.Ordinal);
        Assert.Contains("Acme Books", page, StringComparison.Ordinal);
        Assert.Contains("₹10,000.00", page, StringComparison.Ordinal);
        Assert.Contains("Pay with USDC on Ethereum", page, StringComparison.Ordinal);
        Assert.Contains("118.000000 USDC", page, StringComparison.Ordinal);
        Assert.Contains(payment.DepositAddress, page, StringComparison.Ordinal);
        Assert.Contains("data-copy=\"118.000000\"", page, StringComparison.Ordinal);
        Assert.Contains($"data-copy=\"{payment.DepositAddress}\"", page, StringComparison.Ordinal);
        Assert.Contains("by 18:00 IST", page, StringComparison.Ordinal);                        // the 30-minute window, in India time
        Assert.Contains("data-seconds-left=\"1800\"", page, StringComparison.Ordinal);
        Assert.Contains("Send only USDC on Ethereum", page, StringComparison.Ordinal);
        Assert.Contains("less the network fee", page, StringComparison.Ordinal);
        Assert.Contains("Sandbox: no real money moves.", page, StringComparison.Ordinal);
        Assert.Contains($"action=\"{token}/sandbox-pay\"", page, StringComparison.Ordinal);
        Assert.Contains("data-status=\"AwaitingPayment\"", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"https://merchant.example/return?from=pay&amp;payment={payment.PaymentId}\"", page, StringComparison.Ordinal);
        Assert.Contains("Cancel and return to Acme Books", page, StringComparison.Ordinal);

        using var paid = await PayAsync(browser, payment);
        Assert.Equal(HttpStatusCode.SeeOther, paid.StatusCode);
        Assert.Equal(payment.CheckoutUrl, paid.Headers.Location);
        using var again = await PayAsync(browser, payment);                                      // a double submission pays once
        Assert.Equal(HttpStatusCode.SeeOther, again.StatusCode);
        var usdc = host.Services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.UsdcEthereum);
        Assert.Single(host.Services.GetRequiredService<SandboxChain>().TransfersTo(payment.DepositAddress, usdc));

        page = await browser.GetStringAsync(path);
        Assert.Contains("Payment received", page, StringComparison.Ordinal);
        Assert.Contains("Acme Books has been told about your payment", page, StringComparison.Ordinal);
        Assert.Contains("Back to Acme Books", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", page, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.DepositAddress, page, StringComparison.Ordinal);          // nothing more to send, so no address
        var seen = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!;
        Assert.Equal("SettlementSent", seen.Status);
        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>($"/v1/crypto-payments/{payment.PaymentId}/ledger"))!;
        Assert.Single(ledger, entry => entry.Kind == "CRYPTO_RECEIVED");
    }

    [Fact]
    public async Task ATransferWaitingForTheNetwork_ShowsItsConfirmations_ThenCompletes()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        var path = payment.CheckoutUrl.AbsolutePath;
        var token = payment.CheckoutUrl.Segments[^1];

        using var sent = await PayAsync(browser, payment, "unconfirmed");
        var page = await browser.GetStringAsync(path);
        var status = await browser.GetFromJsonAsync<CheckoutStatusResponse>(path + "/status");

        Assert.Equal(HttpStatusCode.SeeOther, sent.StatusCode);
        Assert.Contains("Waiting for the network", page, StringComparison.Ordinal);
        Assert.Contains("0 of 12 so far", page, StringComparison.Ordinal);
        Assert.Contains("data-status=\"Confirming\"", page, StringComparison.Ordinal);
        Assert.Contains("data-attempt=\"0/12\"", page, StringComparison.Ordinal);
        Assert.Contains($"action=\"{token}/sandbox-confirm\"", page, StringComparison.Ordinal);
        Assert.Contains("This page updates by itself.", page, StringComparison.Ordinal);
        Assert.Contains("status === 'Confirming'", page, StringComparison.Ordinal);               // the page's script keeps watching while confirming
        Assert.DoesNotContain("Pay with USDC", page, StringComparison.Ordinal);                  // nothing more to send
        Assert.DoesNotContain(payment.DepositAddress, page, StringComparison.Ordinal);
        Assert.Equal(("Confirming", 0L, "0/12"), (status!.Status, status.SecondsRemaining, status.Attempt));
        Assert.Equal("Confirming", (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!.Status);

        using var confirmed = await browser.PostAsync(new Uri($"{path}/sandbox-confirm", UriKind.Relative), new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.SeeOther, confirmed.StatusCode);
        Assert.Equal(payment.CheckoutUrl, confirmed.Headers.Location);
        Assert.Contains("Payment received", await browser.GetStringAsync(path), StringComparison.Ordinal);
        Assert.Equal("SettlementSent", (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!.Status);
    }

    [Fact]
    public async Task ConfirmingATransferThatWasNeverSent_DoesNothing()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        using var confirmed = await browser.PostAsync(new Uri($"{payment.CheckoutUrl.AbsolutePath}/sandbox-confirm", UriKind.Relative), new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.SeeOther, confirmed.StatusCode);
        Assert.Equal("AwaitingDeposit", (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!.Status);
        Assert.Contains("Pay with USDC on Ethereum", await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmingOnePayment_AddsNoBlocksToAnotherPaymentsTransfer()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var waiting = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        var neverSent = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        await PayAsync(browser, waiting, "unconfirmed");

        using var confirmed = await browser.PostAsync(new Uri($"{neverSent.CheckoutUrl.AbsolutePath}/sandbox-confirm", UriKind.Relative), new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.SeeOther, confirmed.StatusCode);
        var usdc = host.Services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.UsdcEthereum);
        var transfer = Assert.Single(host.Services.GetRequiredService<SandboxChain>().TransfersTo(waiting.DepositAddress, usdc));
        Assert.Equal(0, transfer.Confirmations);                                                 // the chain is shared, so mining for nobody would show here
    }

    [Fact]
    public async Task TooLittle_IsSentBack_AndTheCustomerIsToldWhatHappenedAndWhatWasKept()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        await PayAsync(browser, payment, "short");                                               // half of 118 USDC

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);
        Assert.Contains("Payment refunded", page, StringComparison.Ordinal);
        Assert.Contains("You sent a different amount from the one this payment asked for", page, StringComparison.Ordinal);
        Assert.Contains("We sent back 57.500000 USDC.", page, StringComparison.Ordinal);         // 59 sent, less the 1.5 USDC network fee
        Assert.Contains("The network fee of 1.500000 USDC was kept.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", page, StringComparison.Ordinal);
        var seen = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!;
        Assert.Equal(("Refunded", "57.500000"), (seen.Status, seen.Refund!.Amount));
    }

    [Fact]
    public async Task ARefundNotYetSent_IsShownAsStarted()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        // 1 USDC is less than the 1.5 USDC network fee, so there is nothing to send back until a person decides.
        var dust = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { amount = 1 });

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);
        Assert.Equal("RefundPending", dust.Status);
        Assert.Contains("Refund started", page, StringComparison.Ordinal);
        Assert.Contains("You sent a different amount from the one this payment asked for", page, StringComparison.Ordinal);
        Assert.Contains("is being returned to the wallet it came from, less the network fee", page, StringComparison.Ordinal);
        Assert.Contains("data-status=\"RefundStarted\"", page, StringComparison.Ordinal);
        Assert.Contains("This page updates by itself.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("We sent back", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALateTransfer_IsSentBack_AndTheCustomerIsToldItWasTooLate()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock: clock);
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        clock.Advance(TimeSpan.FromMinutes(31));                                                 // past the 30-minute window

        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { });

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);
        Assert.Contains("Payment refunded", page, StringComparison.Ordinal);
        Assert.Contains("Your transfer reached the network after the time to pay ran out", page, StringComparison.Ordinal);
        Assert.Contains("We sent back 116.500000 USDC.", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefundThatKeptNoFee_DoesNotMentionOne()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { amount = 1 });
        var stored = (await host.Services.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, CancellationToken.None))!;
        var deposit = stored.Deposit!;
        var ether = host.Services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.Ether);

        // The custody partner returned the whole deposit and kept nothing (a case the sandbox's own partner never produces).
        stored.RecordRefund(
            new CryptoRefund("sandbox-custody", "0xrefund", stored.PaymentId, deposit.Amount, Money.Zero(deposit.Amount.Asset), deposit.FromAddress, new Money(0.0004m, ether), factory.Time.GetUtcNow()),
            factory.Time.GetUtcNow());

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);
        Assert.Contains("Payment refunded", page, StringComparison.Ordinal);
        Assert.Contains("We sent back 1.000000 USDC.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("network fee", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnswersThatAreNotPages_AreNeverCached()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        using var status = await browser.GetAsync(new Uri(payment.CheckoutUrl.AbsolutePath + "/status", UriKind.Relative));
        using var redirect = await PayAsync(browser, payment);
        using var confirm = await browser.PostAsync(new Uri(payment.CheckoutUrl.AbsolutePath + "/sandbox-confirm", UriKind.Relative), new FormUrlEncodedContent([]));

        foreach (var response in new[] { status, redirect, confirm })
        {
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        }
    }

    [Fact]
    public async Task HeldPayment_LooksLikeAnyOtherPaymentToTheCustomer()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        var held = await ApiFlows.PostAsync<CryptoPaymentResponse>(
            merchant, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { from = SandboxWalletScreening.HighRiskAddress });

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);
        var status = await browser.GetFromJsonAsync<CheckoutStatusResponse>(payment.CheckoutUrl.AbsolutePath + "/status");
        Assert.Equal("OnHold", held.Status);
        Assert.Contains("Payment received", page, StringComparison.Ordinal);
        Assert.Equal("PaymentReceived", status!.Status);
        foreach (var word in ComplianceWords)
        {
            Assert.DoesNotContain(word, page, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ExpiredPayment_TakesNoTransfer_AndShowsNoAddress()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock: clock);
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        clock.Advance(TimeSpan.FromMinutes(31));

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);
        using var paid = await PayAsync(browser, payment);

        Assert.Contains("This payment has expired", page, StringComparison.Ordinal);
        Assert.Contains("data-seconds-left=\"0\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", page, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.DepositAddress, page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.SeeOther, paid.StatusCode);
        var usdc = host.Services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.UsdcEthereum);
        Assert.Empty(host.Services.GetRequiredService<SandboxChain>().TransfersTo(payment.DepositAddress, usdc));
        Assert.Empty((await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>($"/v1/crypto-payments/{payment.PaymentId}/ledger"))!);
    }

    [Fact]
    public async Task UnknownAndAlteredLinks_GetTheSameNotFoundPage_AndALinkOfAnotherKindOpensNothing()
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);                                  // also registers the merchant's wallet
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        var token = payment.CheckoutUrl.Segments[^1];
        var altered = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');
        var unknown = $"{Guid.NewGuid():N}{token[32..]}";
        var orderToken = order.CheckoutUrl!.Segments[^1];

        using var alteredPage = await browser.GetAsync(new Uri($"/pay/{altered}", UriKind.Relative));
        using var unknownPage = await browser.GetAsync(new Uri($"/pay/{unknown}", UriKind.Relative));
        using var alteredStatus = await browser.GetAsync(new Uri($"/pay/{altered}/status", UriKind.Relative));
        using var alteredPay = await browser.PostAsync(new Uri($"/pay/{altered}/sandbox-pay", UriKind.Relative), new FormUrlEncodedContent([]));
        using var alteredConfirm = await browser.PostAsync(new Uri($"/pay/{altered}/sandbox-confirm", UriKind.Relative), new FormUrlEncodedContent([]));
        using var orderLinkOnThePaymentPage = await browser.GetAsync(new Uri($"/pay/{orderToken}", UriKind.Relative));
        using var paymentLinkOnTheOrderPage = await browser.GetAsync(new Uri($"/checkout/{token}", UriKind.Relative));

        Assert.All(
            [alteredPage, unknownPage, alteredStatus, alteredPay, alteredConfirm, orderLinkOnThePaymentPage, paymentLinkOnTheOrderPage],
            response => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode));
        var alteredBody = CheckoutHosts.WithoutNonce(await alteredPage.Content.ReadAsStringAsync());
        Assert.Equal(alteredBody, CheckoutHosts.WithoutNonce(await unknownPage.Content.ReadAsStringAsync()));
        Assert.Equal(alteredBody, CheckoutHosts.WithoutNonce(await orderLinkOnThePaymentPage.Content.ReadAsStringAsync()));
        Assert.Contains("Payment link not found", alteredBody, StringComparison.Ordinal);
        Assert.DoesNotContain("10,000", alteredBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_IsLockedDown_AndLoadsNothingFromOtherSites()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        using var response = await browser.GetAsync(new Uri(payment.CheckoutUrl.AbsolutePath, UriKind.Relative));
        var page = await response.Content.ReadAsStringAsync();

        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = CheckoutHosts.NonceInPolicy(policy);
        Assert.NotEmpty(nonce);
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Contains($"<style nonce=\"{nonce}\">", page, StringComparison.Ordinal);
        Assert.Contains($"<script nonce=\"{nonce}\">", page, StringComparison.Ordinal);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("noindex", response.Headers.GetValues("X-Robots-Tag").Single(), StringComparison.Ordinal);
        Assert.DoesNotMatch("(src|href)=\"(https?:)?//", page);                                  // no third-party resources (no return link is set here)
    }

    [Fact]
    public async Task StatusEndpoint_ReportsWhatTheCustomerMaySee()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        var statusPath = payment.CheckoutUrl.AbsolutePath + "/status";

        var before = await browser.GetFromJsonAsync<CheckoutStatusResponse>(statusPath);
        await PayAsync(browser, payment);
        var after = await browser.GetFromJsonAsync<CheckoutStatusResponse>(statusPath);

        Assert.Equal(("AwaitingPayment", 1800L, (string?)null), (before!.Status, before.SecondsRemaining, before.Attempt));
        Assert.Equal(("PaymentReceived", 0L, (string?)null), (after!.Status, after.SecondsRemaining, after.Attempt));
    }

    [Fact]
    public async Task MerchantName_IsShownAsTextNeverAsMarkup()
    {
        using var host = Host(displayName: "<img src=x onerror=alert(1)>");
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);

        var page = await browser.GetStringAsync(payment.CheckoutUrl.AbsolutePath);

        Assert.DoesNotContain("<img src=x", page, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMerchantsAnswer_CarriesTheLinkToThePage_EveryTimeItIsAsked()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);

        var created = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        var read = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        var deposited = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });

        Assert.Equal(created.CheckoutUrl, read.CheckoutUrl);
        Assert.Equal(created.CheckoutUrl, deposited.CheckoutUrl);
        using var browser = CheckoutHosts.Browser(host);
        using var page = await browser.GetAsync(new Uri(created.CheckoutUrl.AbsolutePath, UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    private WebApplicationFactory<Program> Host(string? displayName = null, string? returnUrl = null, ManualTimeProvider? clock = null) =>
        CheckoutHosts.Create(factory, displayName, returnUrl, clock);

    private static Task<HttpResponseMessage> PayAsync(HttpClient browser, CryptoPaymentResponse payment, string? scenario = null) =>
        browser.PostAsync(
            new Uri(payment.CheckoutUrl.AbsolutePath + "/sandbox-pay", UriKind.Relative),
            new FormUrlEncodedContent(scenario is null ? [] : [new KeyValuePair<string, string>("scenario", scenario)]));
}
