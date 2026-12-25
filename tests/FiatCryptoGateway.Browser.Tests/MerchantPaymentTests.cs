using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.OnRamp;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>What the merchant's page says of one payment, wherever it stands: whether goods can go out, what it costs and what comes of it.</summary>
public sealed class MerchantPaymentTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Facts = "#payment-facts";
    private const string Wait = "Wait until it is accepted before you hand anything over.";

    [Fact]
    public Task ItSaysToWait_UntilAPaymentIsAccepted_AndChargesNothingForOneThatIsNot() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var said = new Dictionary<string, string>();
        var charged = new List<string>();
        foreach (var status in new[]
        {
            "Confirming", "FiatReceived", "Received", "OnHold", "ReadyToSettle", "CryptoPurchased", "Sold", "CryptoSent", "SettlementSent", "PayoutInitiated",
            "PayoutFailed", "Completed", "RefundPending", "Refunded", "Expired", "Failed",
        })
        {
            await it.ChangeNextAnswerAsync($"/v1/account/payments/{paid.OrderId}", payment => payment["order"]!["status"] = status);
            await it.PaymentAsync(paid.OrderId);
            said[status] = $"{await it.TextAsync("#payment-status")}: {await it.TextAsync("#payment-means")}";
            if ((await it.TextAsync(Facts)).Contains("Our fee", StringComparison.Ordinal))
            {
                charged.Add(status);
            }

            await it.PressAsync("settings");
        }

        Assert.Equal(["Confirming", "FiatReceived", "Received", "OnHold"], WhereItSays(said, Wait));
        Assert.Equal(["Completed"], WhereItSays(said, "You have been paid"));
        Assert.Equal(["Completed"], WhereItSays(said, "Paid out"));
        Assert.Equal(["ReadyToSettle", "CryptoPurchased", "Sold"], WhereItSays(said, "You will be paid for this payment."));
        Assert.Equal(["PayoutFailed"], WhereItSays(said, "We still owe you the money."));
        Assert.Equal(["RefundPending", "Refunded"], WhereItSays(said, "so you are not paid for this payment."));
        Assert.All(said.Values, words => Assert.Matches("^.+: .+$", words));
        Assert.Equal(["RefundPending", "Refunded", "Expired", "Failed"], said.Keys.Except(charged));
    });

    [Fact]
    public Task WhyOneIsOnHold_IsNeverSaid() => chrome.VisitAsync(async it =>
    {
        var order = await it.Merchant.OrderAsync("20000.00"); // staff look at payments of this size
        await it.Merchant.PayAsync(order);
        await it.PaymentAsync(order.OrderId);
        await it.ReadsAsync("#payment-view h1", "₹20,000.00 On hold");
        await it.ReadsAsync("#payment-means", "You do not need to do anything. It goes on, or the money goes back to your customer. " + Wait);
        Assert.Matches(@"^Put on hold \d+ Nov 2026, [\d:]+ pm\.$", (await it.TextsAsync("#payment-steps li"))[^1]);
        await it.HidesAsync("#refund-form");
    });

    [Fact]
    public Task WhatItCosts_AndWhatWasKeptBack_IsSaidToThePaisa() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        await it.PaymentAsync(paid.OrderId);
        await it.SaysAsync(Facts, new Regex(
            @"^Customer cust_verified Paid with Card, Visa ····1111 Our fee ₹150\.00 and ₹27\.00 GST Network fee 1\.500000 USDC You get 113\.831843 USDC on Ethereum "
            + $@"Your wallet {it.Merchant.Kept.Wallet} Transaction \w+ Payment ID {paid.OrderId} Copy the payment ID$"));

        await it.Merchant.RefundAsync(paid.OrderId, 2500m);
        var next = await it.Merchant.PaidOrderAsync("6000.00"); // what the refund left owing comes out of it
        await it.PaymentAsync(next.OrderId);
        await it.SaysAsync(Facts, new Regex(@"Taken out of it for what you owed [\d.]+ USDC on Ethereum, which paid ₹2,500\.00 Sent to you [\d.]+ USDC on Ethereum"));
        await it.ChangeNextAnswerAsync($"/v1/account/payments/{next.OrderId}", payment => payment["order"]!["setOff"]!["amountSent"] = "0.000000");
        await it.RefreshAsync();
        await it.ReadsAsync("#payment-means", "All of it paid what you owed us, so nothing was sent.");
    });

    [Fact]
    public Task OneThatNobodyPaid_HasTheLinkToPayOn_AndNoneOnceItsTimeIsOver() => chrome.VisitAsync(async it =>
    {
        var order = await it.Merchant.OrderAsync();
        await it.PaymentAsync(order.OrderId);
        await it.ReadsAsync("#payment-view h1", "₹10,000.00 Not paid yet");
        await it.SaysAsync(Facts, "Your customer can pay until");
        await it.CountsAsync(Facts + " button", 2);
        await it.PassAsync(TimeSpan.FromMinutes(20));
        await chrome.Host.Services.GetRequiredService<OnRampService>().ExpireOverdueOrdersAsync(CancellationToken.None); // as the gateway does every few seconds
        await it.RefreshAsync();
        await it.ReadsAsync("#payment-view h1", "₹10,000.00 Not paid in time");
        await it.CountsAsync(Facts + " button", 1);
        Assert.DoesNotContain("Our fee", await it.TextAsync(Facts), StringComparison.Ordinal);
    });

    [Fact]
    public Task OneMadeInCrypto_SaysWhatTheCustomerPays_AndWhereItGoes() => chrome.VisitAsync(async it =>
    {
        var asked = await it.Merchant.AskedInCryptoAsync();
        await it.PaymentAsync(asked.PaymentId);
        await it.ReadsAsync("#payment-view h1", "₹10,000.00 Not paid yet");
        await it.SaysAsync(Facts, $"Your customer pays {asked.PayAmount} USDC on Ethereum");
        await it.CountsAsync(Facts + " button", 2);
        await it.Merchant.DepositAsync(asked);
        await it.RefreshAsync();
        await it.ReadsAsync("#payment-view h1", "₹10,000.00 Being paid out");
        await it.SaysAsync(Facts, new Regex($@"Our fee [\d.]+ USDC and [\d.]+ USDC GST Network fee [\d.]+ USDC You get [\d.]+ USDC on Ethereum Your wallet {it.Merchant.Kept.Wallet} "));
        await it.SaysAsync(Facts, "Your customer’s transaction");
        await it.PressAsync("payments");
        await it.SaysAsync("#payments-list li", "In USDC on Ethereum");
    });

    private static IEnumerable<string> WhereItSays(Dictionary<string, string> said, string words) =>
        said.Where(one => one.Value.Contains(words, StringComparison.Ordinal)).Select(one => one.Key);
}
