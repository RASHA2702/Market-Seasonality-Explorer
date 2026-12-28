using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Refunding a payment on the merchant's page: what is asked before, and what is said when the answer is slow, lost or no.</summary>
public sealed class MerchantRefundTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Form = "#refund-form";
    private const string Problem = Form + " .error";
    private const string Question = Form + " .question";
    private const string Send = Form + " button[type=submit]";
    private const string Said = "#refund-said";
    private const string Made = "#payment-refund-list li";
    private const string Unclear = "No clear answer came, so it may or may not have been done. Send it again as it is: it is not done twice.";

    [Fact]
    public Task WhatIsNoAmount_IsSaidToBeNone_BeforeAnythingIsAsked() => chrome.VisitAsync(async it =>
    {
        await it.PaymentAsync((await it.Merchant.PaidOrderAsync()).OrderId);
        foreach (var typed in new[] { "abc", "0", "1.234", "-5", "10 rupees" })
        {
            await it.WriteRefundAsync(typed);
            await it.ReadsAsync(Problem, "Write the amount as a number, such as 2500 or 2500.50.");
            await it.CountsAsync(Question, 0);
        }
    });

    [Fact]
    public Task ItAsksOnceMore_AndCancelSendsNothing() => chrome.VisitAsync(async it =>
    {
        await it.PaymentAsync((await it.Merchant.PaidOrderAsync()).OrderId);
        await it.WriteRefundAsync("₹1,000");
        await it.ReadsAsync(Question, "Refund ₹1,000.00 to customer cust_verified? You cannot take it back. You will owe it to us, and we take it out of your next payouts.");
        await Expect(it.At(Form + " .danger", "Refund ₹1,000.00")).ToBeFocusedAsync();
        await Expect(it.At("#refund-amount")).ToBeDisabledAsync(); // nobody changes it now
        await Expect(it.At(Send)).ToBeDisabledAsync();

        await it.At(Form + " .actions .secondary").ClickAsync();
        await it.CountsAsync(Question, 0);
        await it.HoldsAsync("#refund-amount", "₹1,000");
        await Expect(it.At("#refund-amount")).ToBeEnabledAsync();
        await Expect(it.At(Send)).ToBeEnabledAsync();
        Assert.DoesNotContain(it.Asked, asked => asked.StartsWith("POST", StringComparison.Ordinal) && asked.EndsWith("/refunds", StringComparison.Ordinal));
    });

    [Fact]
    public Task WhatTheGatewayRefuses_IsSaidInItsWords() => chrome.VisitAsync(async it =>
    {
        await it.PaymentAsync((await it.Merchant.PaidOrderAsync()).OrderId);
        await it.WriteRefundAsync("20,000");
        await it.SureAsync(Form);
        await it.ReadsAsync(Problem, "Only 10000.00 INR of this payment is left to refund.");
        await it.WriteRefundAsync("10", "Card 4111 1111 1111 1111");
        await it.SureAsync(Form);
        await it.SaysAsync(Problem, "card number");
        await it.CountsAsync(Made, 0);
    });

    [Fact]
    public Task WhenTheAnswerGetsLost_TheSameIsSentAgain_AndItIsRefundedOnce() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var keys = new ConcurrentQueue<string>();
        it.Page.Request += (_, request) =>
        {
            if (request.Method == "POST" && request.Headers.TryGetValue("idempotency-key", out var key))
            {
                keys.Enqueue(key);
            }
        };
        await it.PaymentAsync(paid.OrderId);
        await it.LoseNextAnswerAsync($"/v1/account/payments/{paid.OrderId}/refunds");
        await it.WriteRefundAsync("1000");
        await it.SureAsync(Form);
        await it.ReadsAsync(Problem, Unclear);
        await it.HoldsAsync("#refund-amount", "1000");

        await it.BusyNextAsync($"/v1/account/payments/{paid.OrderId}/refunds"); // the gateway has not finished what it was asked first
        await it.At(Send).ClickAsync();
        await it.SureAsync(Form);
        await it.ReadsAsync(Problem, Unclear);

        await it.At(Send).ClickAsync();
        await it.SureAsync(Form);
        await it.ReadsAsync(Said, "₹1,000.00 was refunded to customer cust_verified.");
        await it.CountsAsync(Made, 1);
        await it.SaysAsync("#refund-room", "You can refund up to ₹9,000.00 of this payment until ");
        await it.HoldsAsync("#refund-amount", "");
        await it.HoldsAsync("#refund-reason", "");

        await it.WriteRefundAsync("1000"); // the same once more is another refund
        await it.SureAsync(Form);
        await it.CountsAsync(Made, 2);
        var sent = keys.ToArray();
        Assert.Equal(4, sent.Length);
        Assert.Equal(sent[0], sent[1]);
        Assert.Equal(sent[1], sent[2]);
        Assert.NotEqual(sent[2], sent[3]);
        var kept = await it.Merchant.Server.GetFromJsonAsync<RefundResponse[]>($"/v1/orders/{paid.OrderId}/refunds");
        Assert.Equal(["1000.00", "1000.00"], kept!.Select(refund => refund.Amount));
    });

    [Fact]
    public Task WhoeverLooksFirst_AndThenSendsItAgain_IsToldThatItWasMadeAlready() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        await it.PaymentAsync(paid.OrderId);
        await it.LoseNextAnswerAsync($"/v1/account/payments/{paid.OrderId}/refunds");
        await it.WriteRefundAsync("500");
        await it.SureAsync(Form);
        await it.ReadsAsync(Problem, Unclear);
        await it.RefreshAsync();
        await it.CountsAsync(Made, 1);

        await it.At(Send).ClickAsync();
        await it.SureAsync(Form);
        await it.ReadsAsync(Said, "This refund of ₹500.00 had been made already, so nothing more was sent. To refund the same again, send it once more.");
        await it.CountsAsync(Made, 1);
    });

    [Fact]
    public Task GoingElsewhere_TakesTheQuestionBack_AndWhatGoesWrongAfterwardsIsSaidThere() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        await it.PaymentAsync(paid.OrderId);
        await it.WriteRefundAsync("250");
        await it.ShowsAsync(Question);
        await it.PressAsync("home");
        await it.PaymentAsync(paid.OrderId);
        await it.CountsAsync(Question, 0);
        await it.HoldsAsync("#refund-amount", "");
        await Expect(it.At(Send)).ToBeEnabledAsync();

        var answer = await it.HoldNextAnswerAsync($"/v1/account/payments/{paid.OrderId}/refunds", "POST");
        await it.WriteRefundAsync("300");
        await it.SureAsync(Form);
        await answer.CameAsync();
        await it.PressAsync("home");
        await answer.LoseAsync();
        await it.ReadsAsync("#account-error", "Your refund of ₹300.00 to customer cust_verified: " + Unclear);

        await it.PaymentAsync(paid.OrderId);
        await it.SaysAsync(Made, "₹300.00");
        await it.HidesAsync(Said);
    });

    [Fact]
    public Task ItSaysHowMuchCanGoBack_AndWhyItIsNotMore() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var disputed = new List<Guid>();
        foreach (var amount in new[] { "19000.00", "19000.00", "10800.00" })
        {
            disputed.Add((await it.Merchant.PaidOrderAsync(amount)).OrderId);
        }

        await it.PaymentAsync(paid.OrderId);
        await it.SaysAsync("#refund-room", new Regex(@"^You can refund up to ₹10,000\.00 of this payment until \d+ May 2027, .+\.$"));

        // It owes ₹48,800 for the disputes, and may owe ₹50,000 at most.
        foreach (var order in disputed)
        {
            await it.Merchant.DisputedAsync(order);
        }

        await it.RefreshAsync();
        await it.SaysAsync("#refund-room", new Regex(
            @"^Of this payment ₹10,000\.00 is left to refund, until .+\. You can refund up to ₹1,200\.00 of it now, because of what you owe us already\.$"));

        await it.PaymentAsync(disputed[0]);
        await it.SaysAsync("#refund-room", "disputed");
        await it.HidesAsync(Form);
        await it.PaymentAsync((await it.Merchant.OrderAsync()).OrderId);
        await it.HidesAsync("#refunds-of-payment"); // nobody has paid it
        await it.PaymentAsync((await it.Merchant.PaidInCryptoAsync()).PaymentId);
        await it.HidesAsync(Form);
    });

    [Fact]
    public Task ARefundTheNetworkHasNotConfirmed_IsOnItsWay_AndNotSaidToBeDone() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        await it.PaymentAsync(paid.OrderId);
        await it.ChangeNextAnswerAsync($"/v1/account/payments/{paid.OrderId}/refunds", refund => refund["status"] = "Pending");
        await it.WriteRefundAsync("250");
        await it.SureAsync(Form);
        await it.ReadsAsync(Said, "₹250.00 is on its way back to customer cust_verified.");
    });

    [Fact]
    public Task WhileTheNextPlaceIsOnItsWay_NothingCanBeStartedInTheOneBefore() => chrome.VisitAsync(async it =>
    {
        await it.PaymentAsync((await it.Merchant.PaidOrderAsync()).OrderId);
        await it.At("#refund-amount").FillAsync("100");
        await it.At("#refund-reason").FillAsync("A cup was missing.");
        await it.StopClockAsync(); // or the page says that it is loading after a moment
        var next = await it.HoldNextAnswerAsync("/v1/account/refunds");
        await it.StartGoingAsync("#refunds");
        await next.CameAsync();
        await it.ShowsAsync(Form);
        await it.Page.Keyboard.PressAsync("Enter");
        await it.At(Send).DispatchEventAsync("focus");
        await it.At(Send).ClickAsync(new() { Force = true });
        await it.WaitAsync();
        await it.CountsAsync(".question", 0);
        await next.LetGoAsync();
        await it.ArrivedAsync("refunds");
        Assert.DoesNotContain(it.Asked, asked => asked.StartsWith("POST", StringComparison.Ordinal) && asked.EndsWith("/refunds", StringComparison.Ordinal));
    });
}
