using FiatCryptoGateway.Api.Contracts;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Finding one's way on the merchant's page: from place to place, through long lists, and when an answer is slow, late or missing.</summary>
public sealed class MerchantPlacesTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Payments = "/v1/account/payments?find=";
    private const string Views = "#shown > div:not([hidden])";
    private const string Marked = "#views a[aria-current]";
    private const string List = "#payments-list li";
    private const string Problem = "#account-error";
    private const string NotReached = "The gateway could not be reached. Try again.";

    [Fact]
    public Task ANewMerchant_FindsAPlaceForEverything_WithNothingInItYet() => chrome.VisitAsync(async it =>
    {
        foreach (var (name, empty, words) in new[]
        {
            ("payments", "#payments-none", "You have no payments yet."), ("disputes", "#disputes-none", "You have no disputes."),
            ("payouts", "#accounts-now", "You have no bank account or UPI address yet."), ("settings", "#webhook-now", "None are sent yet."),
            ("home", "#home-no-payments", "You have no payments yet."),
        })
        {
            await it.PressAsync(name);
            await it.ReadsAsync(empty, words);
            await it.CountsAsync(Views, 1);
            await Expect(it.At(Marked)).ToHaveAttributeAsync("href", "#" + name);
            await Expect(it.At($"#{name}-view h1")).ToBeFocusedAsync(); // where whoever hears the page read out goes on
        }

        await it.HidesAsync("#home-disputes");
        await it.GoAsync("#refunds", "refunds");
        await it.ReadsAsync("#refunds-none", "You have refunded nothing yet.");
        await it.ReadsAsync(Marked, "Payments");
        await it.GoAsync("#statement", "statement");
        await it.ReadsAsync("#statement-none", "Nothing moved on these days.");
        await it.ReadsAsync(Marked, "Payouts");
    });

    [Fact]
    public Task ASlowAnswer_IsWaitedForWhereThePersonWas_AndIsNotShownOnceTheyAreElsewhere() => chrome.VisitAsync(async it =>
    {
        await it.GoAsync("#refunds", "refunds");
        await it.StopClockAsync();
        var answer = await it.HoldNextAnswerAsync(Payments);
        await it.At("#views a[href='#payments']").ClickAsync();
        await answer.CameAsync();
        await it.ShowsAsync("#refunds-view");
        await it.HidesAsync("#loading");
        await it.Page.Clock.RunForAsync(300);
        await it.ShowsAsync("#loading");
        await it.CountsAsync(Views, 0);

        await it.PressAsync("home");
        await answer.LetGoAsync();
        await it.ShowsAsync("#home-view");
        await it.CountsAsync(Views, 1);
        await it.HidesAsync("#loading");
        await it.ReadsAsync(Marked, "Home");
    });

    [Fact]
    public Task WithoutAConnection_ItSaysSo_AndRefreshBringsThePlace() => chrome.VisitAsync(async it =>
    {
        await it.DisconnectAsync(Payments);
        await it.At("#views a[href='#payments']").ClickAsync();
        await it.ReadsAsync(Problem, NotReached);
        await it.CountsAsync(Views, 0);

        await it.ReconnectAsync();
        await it.At("#refresh").ClickAsync();
        await it.ArrivedAsync("payments");
        await it.HidesAsync(Problem);

        await it.NextAsync("/v1/account/disputes", route => route.FulfillAsync(new() { ContentType = "text/html", Body = "<html>Something in between answered.</html>" }));
        await it.StartGoingAsync("#disputes");
        await it.ReadsAsync(Problem, "The answer of the gateway could not be read. Try again.");
    });

    [Fact]
    public Task AnAddressThatLeadsNowhere_LeadsHome_AndAPaymentThatIsNotThereIsSaidToBeMissing() => chrome.VisitAsync(async it =>
    {
        await it.GoAsync("#settings", "settings");
        await it.GoAsync("#nowhere", "home");
        Assert.Equal("#home", it.Place);
        await it.GoAsync("#payments/not-an-id", "payments");
        Assert.Equal("#payments", it.Place);
        await it.StartGoingAsync($"#payments/{Guid.NewGuid()}");
        await it.ReadsAsync(Problem, "The payment does not exist.");
        await it.CountsAsync(Views, 0);
    });

    [Fact]
    public Task APaymentIsFoundByItsIdOrItsCustomers_AndNoAddressSaysWhatWasLookedFor() => chrome.VisitAsync(async it =>
    {
        var orders = await OrdersAsync(it, 3);
        await it.PressAsync("payments");
        await it.CountsAsync(List, 3);

        await FindAsync(it, orders[1].OrderId.ToString());
        await it.CountsAsync(List, 1);
        await it.ReadsAsync("#found-what", $"Showing only the payments of customer “{orders[1].OrderId}”, or the payment with that ID.");
        await it.At(List + " a").ClickAsync();
        await it.ArrivedAsync("payment");
        Assert.Equal($"#payments/{orders[1].OrderId}", it.Place);
        await it.ReadsAsync("#payment-back", "← Payments");
        await it.At("#payment-back").ClickAsync();
        await it.ArrivedAsync("payments");
        await it.CountsAsync(List, 1); // as it was left
        await it.HoldsAsync("#find", orders[1].OrderId.ToString());

        await FindAsync(it, "a&limit=1 b#c");
        await it.ReadsAsync("#payments-none", "No payment found. Only a whole ID is found, exactly as it is written.");
        Assert.Equal("GET /v1/account/payments?find=a%26limit%3D1%20b%23c&limit=25", it.Asked.Last());
        await it.At("#find-all").ClickAsync();
        await it.CountsAsync(List, 3);
        await it.HidesAsync("#found");
        await it.HoldsAsync("#find", "");

        await FindAsync(it, "cust_verified");
        await it.CountsAsync(List, 3);
        await it.ShowsAsync("#found");
        Assert.Equal("#payments", it.Place);
        await it.PressAsync("payments"); // pressed where the person is already: from the start
        await it.HidesAsync("#found");
        await it.HoldsAsync("#find", "");
    });

    [Fact]
    public Task ASearchThatFails_LeavesTheListAsItWas() => chrome.VisitAsync(async it =>
    {
        var orders = await OrdersAsync(it, 27);
        await it.PressAsync("payments");
        await it.DisconnectAsync(Payments);
        await FindAsync(it, "cust_nobody");
        await it.ReadsAsync("#find-form .error", NotReached);
        await it.CountsAsync(List, 25);
        await it.HidesAsync("#found");
        await it.ReconnectAsync();
        await it.At("#payments-more").ClickAsync(); // goes on with the list that is shown, and not with the search
        await it.CountsAsync(List, 27);
        await it.HidesAsync("#payments-more");

        await FindAsync(it, orders[4].OrderId.ToString());
        await it.CountsAsync(List, 1);
        await it.DisconnectAsync(Payments);
        await it.At("#find-all").ClickAsync();
        await it.ReadsAsync(Problem, NotReached);
        await it.CountsAsync(List, 1);
        await it.SaysAsync("#found-what", "Showing only the payments");
        await it.ReconnectAsync();
        await it.RefreshAsync();
        await it.HidesAsync(Problem);
        await it.CountsAsync(List, 1);
    });

    [Fact]
    public Task ALongList_ComesInParts_EachPaymentOnce_AndIsThereAsItWasLeft() => chrome.VisitAsync(async it =>
    {
        var orders = await OrdersAsync(it, 30);
        await it.PressAsync("payments");
        await it.CountsAsync(List, 25);
        await it.At("#payments-more").ClickAsync();
        await it.CountsAsync(List, 30);
        await it.HidesAsync("#payments-more");
        var newestFirst = orders.Select(order => $"#payments/{order.OrderId}").Reverse();
        Assert.Equal(newestFirst, await it.At(List + " a").EvaluateAllAsync<string[]>("links => links.map((link) => link.hash)"));

        await it.At(List + " a").Nth(20).ScrollIntoViewIfNeededAsync();
        var left = await ScrolledAsync(it);
        Assert.True(left > 200, $"The list was scrolled by {left} pixels only.");
        await it.At(List + " a").Nth(20).ClickAsync();
        await it.ArrivedAsync("payment");
        Assert.Equal(0, await ScrolledAsync(it));
        await it.Page.GoBackAsync();
        await it.ArrivedAsync("payments");
        await it.CountsAsync(List, 30);
        Assert.InRange(await ScrolledAsync(it), left - 3, left + 3);

        // The rest of a list comes after something else was looked for.
        await it.PressAsync("payments");
        await it.CountsAsync(List, 25);
        var rest = await it.HoldNextAnswerAsync(Payments + "&limit=25&before=");
        await it.At("#payments-more").ClickAsync();
        await rest.CameAsync();
        await FindAsync(it, orders[3].OrderId.ToString());
        await it.CountsAsync(List, 1);
        await rest.LetGoAsync();
        await it.CountsAsync(List, 1);
    });

    [Fact]
    public Task EveryRefundLeadsToItsPayment_AndAnotherPaymentHasNothingOfTheOneBefore() => chrome.VisitAsync(async it =>
    {
        var first = await it.Merchant.PaidOrderAsync();
        await it.PassAsync(TimeSpan.FromSeconds(1));
        var other = await it.Merchant.PaidOrderAsync("6000.00");
        await it.Merchant.RefundAsync(first.OrderId, 1250.5m);
        await it.PressAsync("payments");
        await it.SaysAsync(List + ":last-child", "₹1,250.50 refunded");
        await it.GoAsync("#refunds", "refunds");
        await it.SaysAsync("#refunds-list li", "₹1,250.50");
        await it.At("#refunds-list a").ClickAsync();
        await it.ArrivedAsync("payment");
        Assert.Equal($"#payments/{first.OrderId}", it.Place);
        await it.ReadsAsync("#payment-back", "← Refunds");
        await it.CountsAsync("#payment-refund-list li", 1);

        await it.PaymentAsync(other.OrderId);
        await it.ReadsAsync("#payment-view h1", "₹6,000.00 Paid out");
        await it.CountsAsync("#payment-refund-list li", 0);
        await it.SaysAsync("#refund-room", "You can refund up to ₹6,000.00 ");
        await it.At("#payment-facts button", "Copy the payment ID").ClickAsync();
        await it.CountsAsync("#payment-facts button:text-is('Copied')", 1);
        Assert.Equal(other.OrderId.ToString(), await it.CopiedAsync());
        await it.CountsAsync("#payment-facts button:has-text('your customer pays on')", 0);

        var unpaid = await it.Merchant.OrderAsync();
        await it.PaymentAsync(unpaid.OrderId);
        await it.At("#payment-facts button", "Copy the link your customer pays on").ClickAsync();
        await it.CountsAsync("#payment-facts button:text-is('Copied')", 1);
        Assert.Equal(unpaid.CheckoutUrl!.ToString(), await it.CopiedAsync());
    });

    [Fact]
    public Task WhatIsPressedTwice_IsSentOnce() => chrome.VisitAsync(async it =>
    {
        await it.PressAsync("settings");
        var answer = await it.HoldNextAnswerAsync("/v1/account/keys", "POST");
        await it.At("#key-label").FillAsync("Till");
        var button = it.At("#key-form button[type=submit]");
        await button.ClickAsync();
        await answer.CameAsync();
        await button.ClickAsync(new() { Force = true });
        await it.At("#key-label").PressAsync("Enter");
        await it.WaitAsync();
        await answer.LetGoAsync();
        await it.ShowsAsync("#new-key .once");
        Assert.Single(it.Asked, asked => asked == "POST /v1/account/keys");
    });

    /// <summary>Orders nobody has paid, one a second.</summary>
    private static async Task<IReadOnlyList<OrderResponse>> OrdersAsync(MerchantVisit it, int count)
    {
        var orders = new List<OrderResponse>();
        while (orders.Count < count)
        {
            orders.Add(await it.Merchant.OrderAsync($"{1500 + orders.Count}.00"));
            await it.PassAsync(TimeSpan.FromSeconds(1));
        }

        return orders;
    }

    private static async Task FindAsync(MerchantVisit it, string typed)
    {
        await it.At("#find").FillAsync(typed);
        await it.At("#find").PressAsync("Enter");
        await Expect(it.At("#find-form button[type=submit]")).ToBeEnabledAsync();
    }

    private static Task<double> ScrolledAsync(MerchantVisit it) => it.Page.EvaluateAsync<double>("() => window.scrollY");
}
