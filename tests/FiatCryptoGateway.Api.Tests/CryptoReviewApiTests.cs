using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A reviewer's queue and decisions on payments in crypto, over HTTP, next to what the merchant sees of the same payments.</summary>
public sealed class CryptoReviewApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly string[] SecretWords = ["Reject", "REJECT", "Frozen", "FROZEN", "Review", "REVIEW", "Compliance", "COMPLIANCE", "STR-", "scam", "WALLET_"];

    [Fact]
    public async Task TheQueue_ShowsAHeldPayment_WithWhatMerchantsNeverSee()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var payment = await HeldAsync(merchant);

        var queue = (await reviewer.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/queue"))!;

        var item = queue.Single(entry => entry.PaymentId == payment.PaymentId);
        Assert.Equal(("client-a", "cust_verified", "ComplianceReview"), (item.Merchant, item.CustomerId, item.Status));
        Assert.Equal(("INR", "10000.00", "USDC@ethereum", "118.000000"), (item.PriceCurrency, item.PriceAmount, item.PayAsset, item.PayAmount));
        Assert.Equal(SandboxWalletScreening.HighRiskAddress, item.PayingWallet);
        Assert.Equal(["WALLET_HIGH_RISK"], item.Reasons);
        Assert.False(item.Overdue);
        Assert.Equal(0d, item.WaitingHours);
        Assert.Null(item.ReportReference);

        // The merchant sees the same payment as one that is on hold, and nothing else.
        var merchantView = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!;
        Assert.Equal("OnHold", merchantView.Status);
        Assert.Empty(await reviewer.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/frozen") ?? []);
    }

    [Fact]
    public async Task TheQueue_SaysHowLongAPaymentHasWaited_AndWhenItIsOverdue()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock: clock);
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await HeldAsync(merchant);

        clock.Advance(TimeSpan.FromMinutes(100));
        using var later = await host.SignInReviewerAsync();                                     // a session does not last this long
        var soon = (await later.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/queue"))!.Single(item => item.PaymentId == payment.PaymentId);
        clock.Advance(TimeSpan.FromHours(24));
        using var nextDay = await host.SignInReviewerAsync();
        var late = (await nextDay.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/queue"))!.Single(item => item.PaymentId == payment.PaymentId);

        Assert.Equal((1.7, false), (soon.WaitingHours, soon.Overdue));                         // 100 minutes, to one decimal place; the limit is 24 hours
        Assert.Equal((25.7, true), (late.WaitingHours, late.Overdue));
    }

    [Fact]
    public async Task TheConsolesOpenProblems_IncludeAHeldPaymentInCrypto_OnceItHasWaitedLong()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock: clock);
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await HeldAsync(merchant);
        clock.Advance(TimeSpan.FromHours(19));
        using var reviewer = await host.SignInReviewerAsync();

        var status = (await reviewer.GetFromJsonAsync<SystemStatusResponse>("/v1/review/system"))!;

        var problem = Assert.Single(status.Alerts.Open, entry => entry.Text.Contains("in crypto", StringComparison.Ordinal));
        Assert.Equal(
            ("Warning", $"Held payment in crypto {payment.PaymentId.ToString("N")[..8].ToUpperInvariant()} for client-a has waited 19 hours; the limit is 24 hours."),
            (problem.Severity, problem.Text));
    }

    [Fact]
    public async Task Reconciliation_MatchesThePaymentsInCrypto_AndFlagsATransferNoPaymentAccepted()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));   // 17:30 IST
        using var host = Host(clock: clock);
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { });   // paid in full: a deposit and a payout
        var usdc = host.Services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.UsdcEthereum);
        var stray = host.Services.GetRequiredService<SandboxChain>().Send(
            SandboxCryptoPaymentProvider.TestPayerAddress("ethereum"), payment.DepositAddress, new Money(5m, usdc));                       // a second transfer nobody accepted
        clock.Advance(TimeSpan.FromHours(13));                                                  // 06:30 IST the next day
        using var reviewer = await host.SignInReviewerAsync();

        var runs = await ApiFlows.PostAsync<List<ReconciliationRunResponse>>(reviewer, "/v1/review/reconciliation/runs", new { day = "2026-11-24" });

        var custody = Assert.Single(runs, run => run.Provider == "sandbox-custody");
        Assert.Equal((3, 2, 2, false), (custody.ReportLines, custody.LedgerEntries, custody.Matched, custody.Clean));
        var difference = Assert.Single(custody.Discrepancies);
        Assert.Equal(
            ("MISSING_IN_LEDGER", "CRYPTO_RECEIVED", stray.Hash, (Guid?)payment.PaymentId, "5.000000", "USDC@ethereum", (string?)null),
            (difference.Type, difference.Kind, difference.Reference, difference.OrderId, difference.ReportAmount, difference.ReportAsset, difference.LedgerAmount));
    }

    [Fact]
    public async Task TheDetail_ShowsTheRealStatusEveryStepAndEveryDecision()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var payment = await HeldAsync(merchant);

        var detail = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{payment.PaymentId}"))!;

        Assert.Equal(("ComplianceReview", "client-a", SandboxWalletScreening.HighRiskAddress), (detail.Payment.Status, detail.Merchant, detail.PayingWallet));
        Assert.Equal(["AwaitingDeposit", "Confirming", "Received", "ComplianceReview"], detail.Payment.Events.Select(step => step.To));
        Assert.Equal([1, 2, 3, 4], detail.Payment.Events.Select(step => step.Sequence));
        Assert.Equal(payment.CheckoutUrl, detail.Payment.CheckoutUrl);
        var decision = detail.ComplianceHistory[^1];
        Assert.Equal("ManualReview", decision.Outcome);
        Assert.Equal(["WALLET_HIGH_RISK"], decision.Reasons);
        Assert.Empty(detail.ReviewActions);
        Assert.Null(detail.ReportReference);
    }

    [Fact]
    public async Task Approving_PaysTheMerchant_AndTheMerchantNeverLearnsItWasHeld()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var payment = await HeldAsync(merchant);

        var decided = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{payment.PaymentId}/approve", new { reason = "Checked the wallet's history." });

        Assert.Equal("SettlementSent", decided.Payment.Status);
        var action = Assert.Single(decided.ReviewActions);
        Assert.Equal((1, "Approve", "compliance-officer", "Checked the wallet's history."), (action.Sequence, action.Action, action.Reviewer, action.Reason));
        Assert.Equal("REVIEWER_APPROVED", decided.ComplianceHistory[^1].Reasons.Single());
        var merchantView = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!;
        Assert.Equal("SettlementSent", merchantView.Status);
        Assert.Equal(["AwaitingDeposit", "Confirming", "Received", "OnHold", "ReadyToSettle", "SettlementSent"], merchantView.Events.Select(step => step.To));
        Assert.Equal([1, 2, 3, 4, 5, 6], merchantView.Events.Select(step => step.Sequence));
        Assert.Empty(await reviewer.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/queue") ?? []);
    }

    [Fact]
    public async Task RejectingFreezingAndReleasing_SendsTheCryptoBack_AndTheMerchantSeesOnlyAHoldThenARefund()
    {
        var sender = new RecordingWebhookSender();
        using var host = Host(builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", WebhookSecret);
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var payment = await HeldAsync(merchant);

        var rejected = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{payment.PaymentId}/reject", new { reason = "Linked to a scam." });
        var frozen = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{payment.PaymentId}/freeze", new { reason = "Reported.", reportReference = "STR-2026-017" });
        var frozenList = (await reviewer.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/frozen"))!;
        var released = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{payment.PaymentId}/release", new { reason = "Release instructed in writing." });

        Assert.Equal("ComplianceRejected", rejected.Payment.Status);
        Assert.Equal(("Frozen", "STR-2026-017"), (frozen.Payment.Status, frozen.ReportReference));
        var onTheFrozenList = Assert.Single(frozenList);
        Assert.Equal((payment.PaymentId, "Frozen", "STR-2026-017"), (onTheFrozenList.PaymentId, onTheFrozenList.Status, onTheFrozenList.ReportReference));
        Assert.Equal("Refunded", released.Payment.Status);
        Assert.Equal("116.500000", released.Payment.Refund!.Amount);
        Assert.Equal(["Reject", "FreezeAndReport", "ReleaseForRefund"], released.ReviewActions.Select(entry => entry.Action));

        // The merchant's view and its notifications: a hold, then a refund. Nothing says why, and nothing says it was reported.
        var merchantView = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!;
        Assert.Equal(["AwaitingDeposit", "Confirming", "Received", "OnHold", "RefundPending", "Refunded"], merchantView.Events.Select(step => step.To));
        Assert.Equal(["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "ON_HOLD", "REFUND_STARTED", "CRYPTO_REFUNDED"], merchantView.Events.Select(step => step.Reason));
        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var deliveries = sender.Sent
            .Where(delivery => JsonDocument.Parse(delivery.Body).RootElement.GetProperty("type").GetString() == "crypto_payment.status_changed")
            .ToList();
        var data = deliveries.Select(delivery => JsonDocument.Parse(delivery.Body).RootElement.GetProperty("data")).ToList();
        Assert.Equal(["AwaitingDeposit", "Confirming", "Received", "OnHold", "RefundPending", "Refunded"], data.Select(item => item.GetProperty("status").GetString()));
        Assert.Equal([1, 2, 3, 4, 5, 6], data.Select(item => item.GetProperty("sequence").GetInt32()));
        var everythingTheMerchantGot = JsonSerializer.Serialize(merchantView) + string.Concat(deliveries.Select(delivery => delivery.Body));
        foreach (var word in SecretWords)
        {
            Assert.DoesNotContain(word, everythingTheMerchantGot, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("freeze")]
    [InlineData("release")]
    public async Task EveryDecisionNeedsAReason(string action)
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var payment = await HeldAsync(merchant);

        using var withoutReason = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{payment.PaymentId}/{action}", UriKind.Relative), new { });
        using var blankReason = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{payment.PaymentId}/{action}", UriKind.Relative), new { reason = "  " });
        using var noBody = await reviewer.PostAsync(new Uri($"/v1/review/crypto-payments/{payment.PaymentId}/{action}", UriKind.Relative), content: null);

        foreach (var response in new[] { withoutReason, blankReason, noBody })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal("REASON_REQUIRED", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }

        Assert.Equal("OnHold", (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{payment.PaymentId}"))!.Status);
    }

    [Fact]
    public async Task FreezingNeedsTheReportReference_AndADecisionThatDoesNotFitIsRefused()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var payment = await HeldAsync(merchant);
        await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(reviewer, $"/v1/review/crypto-payments/{payment.PaymentId}/reject", new { reason = "No." });

        using var noReference = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{payment.PaymentId}/freeze", UriKind.Relative), new { reason = "Reported." });
        using var tooEarlyToRelease = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{payment.PaymentId}/release", UriKind.Relative), new { reason = "Release." });
        using var approveARejectedOne = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{payment.PaymentId}/approve", UriKind.Relative), new { reason = "Changed my mind." });

        Assert.Equal("REPORT_REFERENCE_REQUIRED", (await noReference.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        foreach (var response in new[] { tooEarlyToRelease, approveARejectedOne })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal("PAYMENT_STATE_CONFLICT", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }

        var detail = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{payment.PaymentId}"))!;
        Assert.Equal("ComplianceRejected", detail.Payment.Status);
        Assert.Equal("Reject", Assert.Single(detail.ReviewActions).Action);                       // the refused ones left no trace
    }

    [Fact]
    public async Task AnUnknownPayment_IsNotFound()
    {
        using var host = Host();
        using var reviewer = await host.SignInReviewerAsync();
        var missing = Guid.NewGuid();

        using var detail = await reviewer.GetAsync(new Uri($"/v1/review/crypto-payments/{missing}", UriKind.Relative));
        using var decision = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{missing}/approve", UriKind.Relative), new { reason = "Checked." });

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (detail.StatusCode, decision.StatusCode));
        Assert.Equal("PAYMENT_NOT_FOUND", (await detail.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        Assert.Equal("PAYMENT_NOT_FOUND", (await decision.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Theory]
    [InlineData("GET", "queue")]
    [InlineData("GET", "frozen")]
    [InlineData("GET", "11111111-1111-1111-1111-111111111111")]
    [InlineData("POST", "11111111-1111-1111-1111-111111111111/approve")]
    [InlineData("POST", "11111111-1111-1111-1111-111111111111/reject")]
    [InlineData("POST", "11111111-1111-1111-1111-111111111111/freeze")]
    [InlineData("POST", "11111111-1111-1111-1111-111111111111/release")]
    [InlineData("GET", "payouts")]
    [InlineData("POST", "11111111-1111-1111-1111-111111111111/retry-payout")]
    [InlineData("POST", "11111111-1111-1111-1111-111111111111/redirect-payout")]
    public async Task OnlyAReviewerMayUseThem(string method, string path)
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        using var anonymous = host.CreateClient();
        var uri = new Uri($"/v1/review/crypto-payments/{path}", UriKind.Relative);

        using var asMerchant = await merchant.SendAsync(new HttpRequestMessage(new HttpMethod(method), uri) { Content = JsonContent.Create(new { reason = "Checked." }) });
        using var asAnonymous = await anonymous.SendAsync(new HttpRequestMessage(new HttpMethod(method), uri) { Content = JsonContent.Create(new { reason = "Checked." }) });

        Assert.Equal(HttpStatusCode.Forbidden, asMerchant.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, asAnonymous.StatusCode);
    }

    private WebApplicationFactory<Program> Host(Action<Microsoft.AspNetCore.Hosting.IWebHostBuilder>? configure = null, ManualTimeProvider? clock = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            if (clock is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
            }

            configure?.Invoke(builder);
        });

    /// <summary>A payment whose customer sent the exact amount from a risky wallet, confirmed: held for a person.</summary>
    private static async Task<CryptoPaymentResponse> HeldAsync(HttpClient merchant)
    {
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        var held = await ApiFlows.PostAsync<CryptoPaymentResponse>(
            merchant, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { from = SandboxWalletScreening.HighRiskAddress });
        Assert.Equal("OnHold", held.Status);
        return payment;
    }
}
