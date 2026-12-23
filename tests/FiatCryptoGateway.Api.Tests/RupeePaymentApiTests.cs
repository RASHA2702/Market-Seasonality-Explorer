using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// Payments in crypto whose merchant is paid in rupees, as a merchant uses them over HTTP, with the customer's page and the reviewer
/// beside them. Each test has a gateway of its own, with payout destinations usable at once.
/// </summary>
public sealed class RupeePaymentApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    // ---- asking for rupees ----

    [Fact]
    public async Task APaymentPaidOutInRupees_ShowsItsTerms_AndWhereTheMerchantIsPaid()
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        var bank = await RegisterBankAccountAsync(merchant);

        using var response = await SendCreateAsync(merchant, Body());
        var payment = (await response.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(("AwaitingDeposit", "INR", "10000.00", "USDC@ethereum", "118.000000"),
            (payment.Status, payment.PriceCurrency, payment.PriceAmount, payment.PayAsset, payment.PayAmount));
        var terms = payment.Terms;
        Assert.Equal(("50.00", "150.00", "27.00", "5.00", "9768.00", "INR", "IMPS"),
            (terms.Spread, terms.ServiceFee, terms.Gst, terms.PayoutFee, terms.SettlementAmount, terms.SettlementAsset, terms.PayoutNetwork));
        Assert.Null(terms.NetworkFee);
        Assert.Equal("0.0118", terms.MarketRate);
        Assert.Equal(bank, payment.PayoutDestinationId);
        Assert.Null(payment.Payout);
        Assert.Null(payment.Settlement);
        Assert.Matches("^0x[0-9a-f]{40}$", payment.DepositAddress);
    }

    [Fact]
    public async Task APaymentPaidInTheStablecoin_ShowsNoneOfTheRupeeFields()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);

        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);

        Assert.Equal(("1.500000", "USDC@ethereum"), (payment.Terms.NetworkFee, payment.Terms.SettlementAsset));
        Assert.Equal((null, null, null), (payment.Terms.Spread, payment.Terms.PayoutFee, payment.Terms.PayoutNetwork));
        Assert.Null(payment.PayoutDestinationId);
        Assert.Null(payment.Payout);
    }

    [Theory]
    [InlineData("INR", "INR", 10_000, "BankAccount", HttpStatusCode.Created, null)]
    [InlineData("inr", "INR", 10_000, "BankAccount", HttpStatusCode.Created, null)]
    [InlineData("EUR", "INR", 10_000, "BankAccount", HttpStatusCode.UnprocessableEntity, "UNSUPPORTED_SETTLEMENT")]
    [InlineData(" ", "INR", 10_000, "BankAccount", HttpStatusCode.UnprocessableEntity, "UNSUPPORTED_SETTLEMENT")]
    [InlineData("INR", "USD", 100, "BankAccount", HttpStatusCode.UnprocessableEntity, "PRICE_MUST_BE_IN_SETTLEMENT_CURRENCY")]
    [InlineData("INR", "INR", 10_000, null, HttpStatusCode.UnprocessableEntity, "NO_PAYOUT_DESTINATION")]
    [InlineData("INR", "INR", 200_000, "UpiAddress", HttpStatusCode.UnprocessableEntity, "PAYOUT_AMOUNT_NOT_SUPPORTED")]
    public async Task WhatCanBeAskedFor_AndWhatIsRefusedWithAStableCode(string settleIn, string currency, int amount, string? destination, HttpStatusCode status, string? code)
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        if (destination == "BankAccount")
        {
            await RegisterBankAccountAsync(merchant);
        }
        else if (destination == "UpiAddress")
        {
            await RegisterUpiAddressAsync(merchant);
        }

        using var response = await SendCreateAsync(merchant, Body(amount, currency, settleIn));

        Assert.Equal(status, response.StatusCode);
        if (code is not null)
        {
            Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }
    }

    [Fact]
    public async Task AMerchantPaidInRupees_NeedsNoWallet_ButAPaymentInTheStablecoinStillDoes()
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant);

        using var inRupees = await SendCreateAsync(merchant, Body());
        using var inTheCoin = await SendCreateAsync(merchant, Body(settleIn: null));

        Assert.Equal(HttpStatusCode.Created, inRupees.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, inTheCoin.StatusCode);
        Assert.Equal("NO_SETTLEMENT_WALLET", (await inTheCoin.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task HowTheMerchantIsPaid_IsPartOfTheRequestAnIdempotencyKeyStandsFor()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        await RegisterBankAccountAsync(merchant);
        var key = Guid.NewGuid().ToString();

        using var first = await SendCreateAsync(merchant, Body(settleIn: null), key);
        using var other = await SendCreateAsync(merchant, Body(), key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, other.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await other.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    // ---- being paid ----

    [Fact]
    public async Task OverUpi_TheMerchantIsPaidAtOnce_AndSeesThePayoutWithTheNetworksReference()
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterUpiAddressAsync(merchant);
        var created = await CreateAsync(merchant);

        var paid = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });

        Assert.Equal("Completed", paid.Status);
        var payout = paid.Payout!;
        Assert.Equal(("UPI", "9773.00", "t***@testbank", 1), (payout.Network, payout.Amount, payout.Destination, payout.Attempts));
        Assert.Matches("^UTR[0-9A-F]{12}$", payout.Reference);
        Assert.Equal(payout.SentAt, payout.CompletedAt);
        Assert.Equal(
            ["AwaitingDeposit", "Confirming", "Received", "ReadyToSettle", "Sold", "PayoutInitiated", "Completed"],
            paid.Events.Select(step => step.To));
        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "CRYPTO_SOLD", "PAYOUT_INITIATED", "PAYOUT_COMPLETED"],
            paid.Events.Select(step => step.Reason));
        Assert.Null(paid.Settlement);
        var read = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(paid.Payout, read.Payout);
        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>($"/v1/crypto-payments/{created.PaymentId}/ledger"))!;
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], ledger.Select(entry => entry.Kind));
    }

    [Fact]
    public async Task OverImps_ThePayoutIsShownOnItsWay_ThenConfirmedByTheSweep()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant);
        var created = await CreateAsync(merchant);

        var sent = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        Assert.Equal(("PayoutInitiated", "IMPS", "9768.00", "Test Bank XXXX0001", Start, (DateTimeOffset?)null),
            (sent.Status, sent.Payout!.Network, sent.Payout.Amount, sent.Payout.Destination, sent.Payout.SentAt, sent.Payout.CompletedAt));
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<CryptoPaymentService>().ProcessPendingAsync(CancellationToken.None);   // as the background worker does

        var done = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("Completed", Start.AddMinutes(1), sent.Payout.Reference), (done.Status, done.Payout!.CompletedAt, done.Payout.Reference));
    }

    [Fact]
    public async Task APayoutTheBankSendsBack_IsShownFailed_WithAReasonTheMerchantCanActOn()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant, SandboxBeneficiaries.BankPayoutReturned);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<CryptoPaymentService>().ProcessPendingAsync(CancellationToken.None);

        var failed = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;

        Assert.Equal(("PayoutFailed", "PAYOUT_DESTINATION_REJECTED"), (failed.Status, failed.Events[^1].Reason));
        Assert.Equal((1, (DateTimeOffset?)null, "Test Bank XXXX0008"), (failed.Payout!.Attempts, failed.Payout.CompletedAt, failed.Payout.Destination));
    }

    [Fact]
    public async Task ARetriedPayout_IsShownWithItsAttempts_AndTheReferenceAndTimesOfTheLatest()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant, SandboxBeneficiaries.BankPayoutFailsOnce);
        var created = await CreateAsync(merchant);
        var first = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        var sweep = host.Services.GetRequiredService<CryptoPaymentService>();
        clock.Advance(TimeSpan.FromMinutes(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);                         // the first payout times out
        clock.Advance(TimeSpan.FromMinutes(15));
        await sweep.ProcessPendingAsync(CancellationToken.None);                         // and is sent again

        var retried = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        clock.Advance(TimeSpan.FromMinutes(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);
        var done = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;

        Assert.Equal(("PayoutInitiated", 2, Start.AddMinutes(16), (DateTimeOffset?)null),
            (retried.Status, retried.Payout!.Attempts, retried.Payout.SentAt, retried.Payout.CompletedAt));
        Assert.NotEqual(first.Payout!.Reference, retried.Payout.Reference);
        Assert.Equal(["PayoutInitiated", "PayoutFailed", "PayoutInitiated"], retried.Events.Skip(5).Select(step => step.To));
        Assert.Equal(["PAYOUT_INITIATED", "PAYOUT_NETWORK_UNAVAILABLE", "PAYOUT_RETRIED"], retried.Events.Skip(5).Select(step => step.Reason));
        Assert.Equal(("Completed", 2, Start.AddMinutes(16), Start.AddMinutes(17), retried.Payout.Reference),
            (done.Status, done.Payout!.Attempts, done.Payout.SentAt, done.Payout.CompletedAt, done.Payout.Reference));
    }

    [Fact]
    public async Task WhatAMerchantSees_CarriesNothingOfTheBanksRecordsOrTheGatewaysPartners()
    {
        using var host = Host(displayName: "Acme Foods Private Limited");
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });

        var body = await merchant.GetStringAsync(new Uri($"/v1/crypto-payments/{created.PaymentId}", UriKind.Relative));

        foreach (var hidden in new[] { SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.TestIfsc, "Acme Foods", SandboxExchange.ProviderName, SandboxPayoutNetwork.ProviderName, "9990.00", "sale_" })
        {
            Assert.DoesNotContain(hidden, body, StringComparison.Ordinal);
        }
    }

    // ---- what is sent to the merchant, and what the customer and the reviewer see ----

    [Fact]
    public async Task MerchantWebhooks_FollowThePaymentToThePayout_AndCarryNothingOfTheBankOrThePartners()
    {
        var sender = new RecordingWebhookSender();
        using var host = Host(configure: builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", WebhookSecret);
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterUpiAddressAsync(merchant);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });

        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var deliveries = sender.Sent
            .Where(delivery => JsonDocument.Parse(delivery.Body).RootElement.GetProperty("type").GetString() == CryptoPaymentNotifications.StatusChanged)
            .ToList();
        var data = deliveries.Select(delivery => JsonDocument.Parse(delivery.Body).RootElement.GetProperty("data")).ToList();
        Assert.Equal(
            ["AwaitingDeposit", "Confirming", "Received", "ReadyToSettle", "Sold", "PayoutInitiated", "Completed"],
            data.Select(item => item.GetProperty("status").GetString()));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], data.Select(item => item.GetProperty("sequence").GetInt32()));
        Assert.Equal("PAYOUT_COMPLETED", data[^1].GetProperty("reason").GetString());
        Assert.All(deliveries, delivery =>
        {
            Assert.True(WebhookSignature.Verify(WebhookSecret, delivery.Signature, delivery.Body, factory.Time.GetUtcNow(), TimeSpan.FromMinutes(5)));
            foreach (var hidden in new[] { SandboxBeneficiaries.UpiMatching, SandboxExchange.ProviderName, SandboxPayoutNetwork.ProviderName, "UTR" })
            {
                Assert.DoesNotContain(hidden, delivery.Body, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public async Task TheCustomersPage_ShowsThePaymentReceived_AndNothingOfHowTheMerchantIsPaid()
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant);
        var created = await CreateAsync(merchant);
        using var browser = CheckoutHosts.Browser(host);
        var path = created.CheckoutUrl.AbsolutePath;

        var before = await browser.GetStringAsync(path);
        var sent = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        var after = await browser.GetStringAsync(path);
        var status = await browser.GetFromJsonAsync<JsonElement>($"{path}/status");

        Assert.Contains("₹10,000.00", before, StringComparison.Ordinal);
        Assert.Contains("118.000000 USDC", before, StringComparison.Ordinal);
        Assert.Equal("PayoutInitiated", sent.Status);
        Assert.Contains("Payment received", after, StringComparison.Ordinal);
        Assert.Equal("PaymentReceived", status.GetProperty("status").GetString());
        foreach (var page in new[] { before, after })
        {
            foreach (var hidden in new[] { "XXXX0001", "Test Bank", "IMPS", "9768", "payout", "Payout", sent.Payout!.Reference })
            {
                Assert.DoesNotContain(hidden, page, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task AReviewer_SeesAHeldRupeePayment_AndApprovingItPaysTheMerchant()
    {
        using var host = Host();
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterUpiAddressAsync(merchant);
        using var reviewer = await host.SignInReviewerAsync();
        var created = await CreateAsync(merchant);
        var held = await ApiFlows.PostAsync<CryptoPaymentResponse>(
            merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { from = SandboxWalletScreening.HighRiskAddress });
        Assert.Equal("OnHold", held.Status);

        var queue = (await reviewer.GetFromJsonAsync<List<CryptoReviewQueueItemResponse>>("/v1/review/crypto-payments/queue"))!;
        var full = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{created.PaymentId}"))!;
        var approved = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{created.PaymentId}/approve", new { reason = "The customer's wallet was checked by hand." });

        Assert.Contains(queue, item => item.PaymentId == created.PaymentId);
        Assert.Equal(("ComplianceReview", "INR", "UPI"), (full.Payment.Status, full.Payment.Terms.SettlementAsset, full.Payment.Terms.PayoutNetwork));
        Assert.Equal(("Completed", "UPI"), (approved.Payment.Status, approved.Payment.Payout!.Network));
        Assert.Equal("Completed", (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!.Status);
    }

    // ---- payouts waiting for a person ----

    [Fact]
    public async Task APayoutTheBankSentBack_WaitsForAReviewer_WhoSendsItToTheMerchantsNewAccount()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant, SandboxBeneficiaries.BankPayoutReturned);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        var sweep = host.Services.GetRequiredService<CryptoPaymentService>();
        clock.Advance(TimeSpan.FromMinutes(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);                         // the bank sends the payout back
        await RegisterBankAccountAsync(merchant, SandboxBeneficiaries.BankMatchingOther);
        clock.Advance(TimeSpan.FromHours(3));
        using var reviewer = await host.SignInReviewerAsync();                           // a reviewer's sign-in lapses when idle, so signs in now

        var item = Assert.Single((await reviewer.GetFromJsonAsync<List<CryptoPayoutQueueItemResponse>>("/v1/review/crypto-payments/payouts"))!);
        Assert.Equal((created.PaymentId, "client-a", "PayoutFailed", "RETRIES_STOPPED", "PAYOUT_DESTINATION_REJECTED", "9768.00", "IMPS", 1),
            (item.PaymentId, item.Merchant, item.Status, item.Problem, item.Reason, item.Amount, item.Network, item.Attempts));
        Assert.Equal(("Test Bank XXXX0008", "Replaced", "Test Bank XXXX0007", true, true, Start.AddMinutes(1), 3.0),
            (item.Destination, item.DestinationStatus, item.MerchantsCurrentDestination, item.CanRetry, item.CanRedirect, item.WaitingSince, item.WaitingHours));

        var redirected = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{created.PaymentId}/redirect-payout", new { reason = "The merchant's first account was closed." });

        Assert.Equal(("PayoutInitiated", 2, "Test Bank XXXX0007"), (redirected.Payment.Status, redirected.Payment.Payout!.Attempts, redirected.Payment.Payout.Destination));
        var action = Assert.Single(redirected.ReviewActions);
        Assert.Equal(("RedirectPayout", TestReviewer.Username, "The merchant's first account was closed.", Start.AddHours(3).AddMinutes(1)),
            (action.Action, action.Reviewer, action.Reason, action.OccurredAt));
        Assert.Equal([(1, "Test Bank XXXX0008", Start, (DateTimeOffset?)null), (2, "Test Bank XXXX0007", Start.AddHours(3).AddMinutes(1), null)],
            redirected.Payouts.Select(payout => (payout.Attempt, payout.Destination, payout.SentAt, payout.CompletedAt)));
        Assert.All(redirected.Payouts, payout => Assert.Equal((SandboxPayoutNetwork.ProviderName, "IMPS", "9768.00", "5.00"),
            (payout.Provider, payout.Network, payout.Amount, payout.NetworkFeePaid)));
        Assert.NotEqual(redirected.Payouts[0].Reference, redirected.Payouts[1].Reference);
        Assert.Equal((SandboxExchange.ProviderName, "118.000000", Start), (redirected.Sale!.Exchange, redirected.Sale.Sold, redirected.Sale.SoldAt));
        Assert.Empty((await reviewer.GetFromJsonAsync<List<CryptoPayoutQueueItemResponse>>("/v1/review/crypto-payments/payouts"))!);

        clock.Advance(TimeSpan.FromMinutes(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);
        var done = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("Completed", 2, "Test Bank XXXX0007", redirected.Payouts[1].Reference), (done.Status, done.Payout!.Attempts, done.Payout.Destination, done.Payout.Reference));
        var full = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal([null, Start.AddHours(3).AddMinutes(2)], full.Payouts.Select(payout => payout.CompletedAt));
    }

    [Fact]
    public async Task APayoutOutOfAttempts_IsSentAgainByAReviewer_ToTheSameAccount()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock, configure: builder => builder.UseSetting("Gateway:RupeeSettlement:MaximumPayoutAttempts", "1"));
        using var merchant = CheckoutHosts.Merchant(host);
        await RegisterBankAccountAsync(merchant, SandboxBeneficiaries.BankPayoutFailsOnce);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        var sweep = host.Services.GetRequiredService<CryptoPaymentService>();
        clock.Advance(TimeSpan.FromMinutes(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);                         // times out, and one attempt is all the settings allow
        clock.Advance(TimeSpan.FromHours(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);                         // so the gateway does not send it again by itself
        using var reviewer = await host.SignInReviewerAsync();

        var item = Assert.Single((await reviewer.GetFromJsonAsync<List<CryptoPayoutQueueItemResponse>>("/v1/review/crypto-payments/payouts"))!);
        Assert.Equal(("RETRIES_STOPPED", "PAYOUT_NETWORK_UNAVAILABLE", 1, "Active", true, false),
            (item.Problem, item.Reason, item.Attempts, item.DestinationStatus, item.CanRetry, item.CanRedirect));

        var retried = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{created.PaymentId}/retry-payout", new { reason = "The partner says the network is back." });
        clock.Advance(TimeSpan.FromMinutes(1));
        await sweep.ProcessPendingAsync(CancellationToken.None);

        Assert.Equal(("PayoutInitiated", "RetryPayout", "PAYOUT_RETRIED"), (retried.Payment.Status, Assert.Single(retried.ReviewActions).Action, retried.Payment.Events[^1].Reason));
        Assert.Equal(["Test Bank XXXX0009", "Test Bank XXXX0009"], retried.Payouts.Select(payout => payout.Destination));
        var done = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("Completed", 2), (done.Status, done.Payout!.Attempts));
    }

    [Fact]
    public async Task WhenThePayoutNetworkCannotBeReached_ADecisionIsRefusedAsTemporary_AndNothingIsRecorded()
    {
        var network = new SwitchablePayoutNetwork();
        using var host = Host(configure: builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(network);
            services.AddSingleton<IPayoutNetwork>(provider => network.Over(provider.GetRequiredService<SandboxPayoutNetwork>()));
        }));
        using var merchant = CheckoutHosts.Merchant(host);
        using var reviewer = await host.SignInReviewerAsync();
        await RegisterUpiAddressAsync(merchant, SandboxBeneficiaries.UpiPayoutReturned);
        var created = await CreateAsync(merchant);
        var failed = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        Assert.Equal(("PayoutFailed", "PAYOUT_DESTINATION_REJECTED"), (failed.Status, failed.Events[^1].Reason));
        var other = await RegisterUpiAddressAsync(merchant, SandboxBeneficiaries.UpiMatchingOther);
        network.Down = true;

        using var refused = await reviewer.PostAsJsonAsync(
            new Uri($"/v1/review/crypto-payments/{created.PaymentId}/redirect-payout", UriKind.Relative), new { reason = "The merchant changed its UPI address." });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("30", refused.Headers.RetryAfter!.ToString());
        Assert.Equal("PAYOUT_NETWORK_UNAVAILABLE", (await refused.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        var unchanged = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("PayoutFailed", 1, 0), (unchanged.Payment.Status, unchanged.Payouts.Count, unchanged.ReviewActions.Count));

        network.Down = false;
        var redirected = await ApiFlows.PostAsync<ReviewCryptoPaymentResponse>(
            reviewer, $"/v1/review/crypto-payments/{created.PaymentId}/redirect-payout", new { reason = "The merchant changed its UPI address." });
        Assert.Equal(("Completed", other, 2), (redirected.Payment.Status, redirected.Payment.PayoutDestinationId, redirected.Payouts.Count));
    }

    [Fact]
    public async Task ADecisionOnAPayoutTheNetworkHadAlreadyTaken_IsRefused_AndTheReviewerSeesWhereThatPayoutWent()
    {
        var network = new SwitchablePayoutNetwork();
        using var host = Host(configure: builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(network);
            services.AddSingleton<IPayoutNetwork>(provider => network.Over(provider.GetRequiredService<SandboxPayoutNetwork>()));
        }));
        using var merchant = CheckoutHosts.Merchant(host);
        using var reviewer = await host.SignInReviewerAsync();
        var first = await RegisterUpiAddressAsync(merchant, SandboxBeneficiaries.UpiPayoutReturned);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        var second = await RegisterUpiAddressAsync(merchant, SandboxBeneficiaries.UpiMatchingOther);
        network.LoseAnswers = true;
        using var lost = await reviewer.PostAsJsonAsync(
            new Uri($"/v1/review/crypto-payments/{created.PaymentId}/redirect-payout", UriKind.Relative), new { reason = "The merchant changed its UPI address." });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, lost.StatusCode);
        network.LoseAnswers = false;

        using var refused = await reviewer.PostAsJsonAsync(
            new Uri($"/v1/review/crypto-payments/{created.PaymentId}/retry-payout", UriKind.Relative), new { reason = "The merchant wants the first address after all." });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var error = (await refused.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        var payment = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("PAYOUT_ALREADY_SENT", 2, 0), (error.Code, payment.Payouts.Count, payment.ReviewActions.Count));
        Assert.Contains($"for {payment.Payouts[1].Destination}:", error.Message, StringComparison.Ordinal);
        Assert.NotEqual(payment.Payouts[0].Destination, payment.Payouts[1].Destination);
        Assert.Equal((first, second), (created.PayoutDestinationId, payment.Payment.PayoutDestinationId));

        await host.Services.GetRequiredService<CryptoPaymentService>().ProcessPendingAsync(CancellationToken.None);
        var done = (await merchant.GetFromJsonAsync<CryptoPaymentResponse>($"/v1/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("Completed", second, payment.Payouts[1].Destination), (done.Status, done.PayoutDestinationId, done.Payout!.Destination));
        Assert.Equal(2, host.Services.GetRequiredService<SandboxPayoutNetwork>().PayoutCount);
    }

    [Fact]
    public async Task ADecisionThatCannotBeTaken_IsRefusedWithAStableCode_AndSendsNothing()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = CheckoutHosts.Merchant(host);
        using var reviewer = await host.SignInReviewerAsync();
        await RegisterBankAccountAsync(merchant, SandboxBeneficiaries.BankPayoutReturned);
        var created = await CreateAsync(merchant);
        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { });
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<CryptoPaymentService>().ProcessPendingAsync(CancellationToken.None);

        var sameAccount = await RefusalAsync(reviewer, created.PaymentId, "redirect-payout", "Elsewhere.");
        var noReason = await RefusalAsync(reviewer, created.PaymentId, "retry-payout", null);
        var unknown = await RefusalAsync(reviewer, Guid.NewGuid(), "retry-payout", "Again.");

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "SAME_PAYOUT_DESTINATION"), sameAccount);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "REASON_REQUIRED"), noReason);
        Assert.Equal((HttpStatusCode.NotFound, "PAYMENT_NOT_FOUND"), unknown);

        // The merchant withdraws the account and has no other: nothing can be sent until it adds one.
        using (var disabled = await merchant.PostAsJsonAsync(new Uri($"/v1/payout-destinations/{created.PayoutDestinationId}/disable", UriKind.Relative), new { }))
        {
            disabled.EnsureSuccessStatusCode();
        }

        var item = Assert.Single((await reviewer.GetFromJsonAsync<List<CryptoPayoutQueueItemResponse>>("/v1/review/crypto-payments/payouts"))!);
        Assert.Equal(("DESTINATION_WITHDRAWN", "Disabled", (string?)null, false, false),
            (item.Problem, item.DestinationStatus, item.MerchantsCurrentDestination, item.CanRetry, item.CanRedirect));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PAYOUT_DESTINATION_NOT_USABLE"), await RefusalAsync(reviewer, created.PaymentId, "retry-payout", "Again."));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "NO_PAYOUT_DESTINATION"), await RefusalAsync(reviewer, created.PaymentId, "redirect-payout", "Elsewhere."));
        var unchanged = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{created.PaymentId}"))!;
        Assert.Equal(("PayoutFailed", 1, 0), (unchanged.Payment.Status, unchanged.Payouts.Count, unchanged.ReviewActions.Count));

        static async Task<(HttpStatusCode, string)> RefusalAsync(HttpClient reviewer, Guid paymentId, string decision, string? reason)
        {
            using var response = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{paymentId}/{decision}", UriKind.Relative), new { reason });
            return (response.StatusCode, (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }
    }

    [Fact]
    public async Task APaymentPaidInTheStablecoin_ShowsTheReviewerNoSaleAndNoPayouts()
    {
        using var host = Host();
        using var merchant = await ApiFlows.MerchantWithWalletAsync(host);
        using var reviewer = await host.SignInReviewerAsync();
        var created = await ApiFlows.CreateCryptoPaymentAsync(merchant);

        var full = (await reviewer.GetFromJsonAsync<ReviewCryptoPaymentResponse>($"/v1/review/crypto-payments/{created.PaymentId}"))!;
        using var retry = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/crypto-payments/{created.PaymentId}/retry-payout", UriKind.Relative), new { reason = "Again." });

        Assert.Null(full.Sale);
        Assert.Empty(full.Payouts);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, retry.StatusCode);
        Assert.Equal("PAYMENT_STATE_CONFLICT", (await retry.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    // ---- helpers ----

    /// <summary>The sandbox payout network, which can be made unreachable for sending, or take a payout while its answer is lost.</summary>
    private sealed class SwitchablePayoutNetwork
    {
        public bool Down { get; set; }

        public bool LoseAnswers { get; set; }

        public IPayoutNetwork Over(IPayoutNetwork inner) => new Switched(this, inner);

        private sealed class Switched(SwitchablePayoutNetwork state, IPayoutNetwork inner) : IPayoutNetwork
        {
            public string Name => inner.Name;

            public async Task<PayoutSent> SendAsync(PayoutRequest request, CancellationToken cancellationToken)
            {
                var sent = state.Down ? null : await inner.SendAsync(request, cancellationToken);
                return sent is null || state.LoseAnswers ? throw new HttpRequestException("The payout network did not answer.") : sent;
            }

            public Task<PayoutProgress> GetProgressAsync(string reference, CancellationToken cancellationToken) => inner.GetProgressAsync(reference, cancellationToken);
        }
    }

    private WebApplicationFactory<Program> Host(ManualTimeProvider? clock = null, string? displayName = null, Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Payouts:CoolingOffHours", "0");                   // destinations usable at once; their own tests check the period
            if (displayName is not null)
            {
                builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", displayName);
            }

            if (clock is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
            }

            configure?.Invoke(builder);
        });

    private static async Task<Guid> RegisterBankAccountAsync(HttpClient merchant, string account = SandboxBeneficiaries.BankMatching)
    {
        var registered = await ApiFlows.PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "BankAccount", accountNumber = account, ifsc = SandboxBeneficiaries.TestIfsc });
        Assert.Equal("Active", registered.Status);
        return registered.DestinationId;
    }

    private static async Task<Guid> RegisterUpiAddressAsync(HttpClient merchant, string address = SandboxBeneficiaries.UpiMatching)
    {
        var registered = await ApiFlows.PostAsync<PayoutDestinationResponse>(merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = address });
        Assert.Equal("Active", registered.Status);
        return registered.DestinationId;
    }

    private static string Body(decimal amount = 10_000m, string currency = "INR", string? settleIn = "INR") =>
        JsonSerializer.Serialize(new { priceCurrency = currency, priceAmount = amount, payAsset = "USDC@ethereum", customerId = "cust_verified", settleIn }, WebJson);

    private static async Task<HttpResponseMessage> SendCreateAsync(HttpClient merchant, string body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/crypto-payments", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await merchant.SendAsync(request);
    }

    private static async Task<CryptoPaymentResponse> CreateAsync(HttpClient merchant)
    {
        using var response = await SendCreateAsync(merchant, Body());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;
    }
}
