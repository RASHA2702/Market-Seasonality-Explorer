using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Tests;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Disputes on the merchant's page: what waits for an answer, writing one, giving up, and what the card network decides.</summary>
public sealed class MerchantDisputeTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Card = "#payment-disputes";
    private const string Form = "#dispute-form";
    private const string Answer = "#dispute-answer";
    private const string Problem = Form + " .error";
    private const string Said = "#dispute-said";
    private const string List = "#disputes-list li";
    private const string Written = "Delivered on the 3rd to <b>Asha</b>.\nTracking: AB 12 IN.";

    [Fact]
    public Task WhatWaitsForAnAnswer_IsSaidOnHome_AndComesFirstInTheList() => chrome.VisitAsync(async it =>
    {
        var (one, two, three) = (await it.Merchant.PaidOrderAsync(), await it.Merchant.PaidOrderAsync("4000.00"), await it.Merchant.PaidOrderAsync("3000.00"));
        await it.Merchant.DisputedAsync(one.OrderId, reason: "NotReceived");
        await it.RefreshAsync();
        await it.SaysAsync("#home-disputes", new Regex(@"^A dispute waits for your answer\. Answer by \d+ \w+ \d{4}, .+, or you lose the money\. Open it$"));
        await it.At("#home-disputes a").ClickAsync();
        await it.ArrivedAsync("payment");
        Assert.Equal($"#payments/{one.OrderId}", it.Place);
        await it.ReadsAsync("#payment-back", "← Home");

        await it.PassAsync(TimeSpan.FromMinutes(5));
        await it.Merchant.DisputedAsync(two.OrderId, 1500m, "Duplicate");
        await it.PassAsync(TimeSpan.FromMinutes(5));
        await it.Merchant.DisputedAsync(three.OrderId);
        await it.PressAsync("home");
        var firstDeadline = await it.TextAsync("#home-disputes");
        Assert.Matches(@"^3 disputes wait for your answer\. Answer the first by .+, or you lose the money\. See them$", firstDeadline);
        await it.At("#home-disputes a").ClickAsync();
        await it.ArrivedAsync("disputes");
        var rows = await it.TextsAsync(List);
        Assert.Equal(3, rows.Count);
        Assert.Matches(@"^The customer says it never came Answer by .+ \(6 days 23 h left\) ₹10,000\.00 Needs your answer$", rows[0]);
        Assert.Matches(@"^The customer says they were charged twice Answer by .+ ₹1,500\.00 Needs your answer$", rows[1]);
        Assert.Matches(@"^The cardholder says they did not pay Answer by .+ ₹3,000\.00 Needs your answer$", rows[2]);
        Assert.Contains(Regex.Match(rows[0], @"Answer by (.+) \(").Groups[1].Value, firstDeadline, StringComparison.Ordinal);
        await it.ReadsAsync("#disputes-cut", "");
        await it.At(List + " a").First.ClickAsync();
        await it.ArrivedAsync("payment");
        await it.ReadsAsync("#payment-back", "← Disputes");
        await it.SaysAsync(Card, "Dispute ₹10,000.00 Needs your answer The card network has taken this money back, so you owe it to us until the network decides. "
            + "If you do not answer in time, you lose the dispute. Why The customer says it never came");
    });

    [Fact]
    public Task WhatIsWritten_IsKeptUntilItIsSent_AndEachDisputeHasItsOwn() => chrome.VisitAsync(async it =>
    {
        var (one, other) = (await it.Merchant.PaidOrderAsync(), await it.Merchant.PaidOrderAsync("4000.00"));
        await it.Merchant.DisputedAsync(one.OrderId);
        await it.Merchant.DisputedAsync(other.OrderId);
        await it.PaymentAsync(one.OrderId);
        await it.At(Answer).FillAsync("  \n ");
        await SubmitAsync(it);
        await it.ReadsAsync(Problem, "Write your answer first.");
        Assert.False(await it.WouldLoseSomethingAsync());

        await it.At(Answer).FillAsync(Written);
        Assert.True(await it.WouldLoseSomethingAsync());
        await it.RefreshAsync();
        await it.HoldsAsync(Answer, Written);
        await it.PaymentAsync(other.OrderId);
        await it.HoldsAsync(Answer, "");
        await it.GoAsync("#statement", "statement");
        await it.PaymentAsync(one.OrderId);
        await it.HoldsAsync(Answer, Written);

        await SubmitAsync(it);
        await it.ReadsAsync(Form + " .question", "Send this answer to the card network? You can answer only once, and you cannot change it afterwards.");
        await Expect(it.At(Answer)).ToBeDisabledAsync();
        await it.At(Form + " .actions .secondary").ClickAsync();
        await it.CountsAsync(Form + " .question", 0);
        await it.HoldsAsync(Answer, Written);
        await Expect(it.At(Answer)).ToBeEnabledAsync();
        Assert.DoesNotContain(it.Asked, asked => asked.EndsWith("/evidence", StringComparison.Ordinal));
    });

    [Fact]
    public Task AnAnswer_StandsAsItWasWritten_EvenIfItHadToBeSentTwice() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var dispute = await it.Merchant.DisputedAsync(paid.OrderId);
        await it.PaymentAsync(paid.OrderId);
        await SendAsync(it, "Paid with 4111 1111 1111 1111");
        await it.SaysAsync(Problem, "must not contain a card number");

        await it.LoseNextAnswerAsync($"/v1/account/disputes/{dispute.DisputeId}/evidence");
        await SendAsync(it, Written);
        await it.ReadsAsync(Problem, "The gateway could not be reached. Try again.");
        await it.HoldsAsync(Answer, Written);
        await SubmitAsync(it);
        await it.SureAsync(Form);
        await it.ReadsAsync(Said, "Your answer was sent.");
        await it.SaysAsync(Card, new Regex(@"^Dispute ₹10,000\.00 With the card network You answered on .+\. The card network decides now, and you do not need to do anything\. Why "));
        Assert.Equal(Written, await it.At("#dispute-now .answer").InnerTextAsync());
        await it.CountsAsync("#dispute-now b", 0); // text, and never a part of the page
        await it.HidesAsync(Form);
        await it.CountsAsync("#dispute-accept button", 0);
        Assert.False(await it.WouldLoseSomethingAsync());
        await it.PressAsync("home");
        await it.HidesAsync("#home-disputes");
    });

    [Fact]
    public Task WhatTheShopsServerAnsweredMeanwhile_Counts() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var dispute = await it.Merchant.DisputedAsync(paid.OrderId);
        await it.PaymentAsync(paid.OrderId);
        await AnswerFromTheServerAsync(it, dispute, "Two orders, two parcels.");
        await SendAsync(it, "Something else.");
        await it.ReadsAsync(Problem, "This dispute was already answered, and an answer cannot be changed.");
        await it.RefreshAsync();
        await it.ReadsAsync("#dispute-now .answer", "Two orders, two parcels.");
        await it.HidesAsync(Form);
    });

    [Fact]
    public Task WhatGoesWrongAfterThePersonLeft_IsSaidWhereTheyAre_AndTheAnswerIsStillThere() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var dispute = await it.Merchant.DisputedAsync(paid.OrderId);
        await it.PaymentAsync(paid.OrderId);
        var left = new TaskCompletionSource();
        await it.NextAsync(
            $"/v1/account/disputes/{dispute.DisputeId}/evidence",
            async route =>
            {
                await left.Task;
                await route.AbortAsync(); // it never reaches the gateway
            },
            "POST");
        await SendAsync(it, "We have a receipt.");
        await it.PressAsync("home");
        left.SetResult();
        await it.ReadsAsync("#account-error", "Your answer to a dispute: The gateway could not be reached. Try again.");
        await it.PaymentAsync(paid.OrderId);
        await it.HoldsAsync(Answer, "We have a receipt.");
        await SubmitAsync(it);
        await it.SureAsync(Form);
        await it.ReadsAsync("#dispute-now .answer", "We have a receipt.");
    });

    [Fact]
    public Task GivingUp_SaysWhatItCosts_AndTakesAYes() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync("3000.00");
        await it.Merchant.DisputedAsync(paid.OrderId);
        await it.PaymentAsync(paid.OrderId);
        await it.At("#dispute-accept button", "Accept the dispute").ClickAsync();
        await it.SaysAsync("#dispute-accept", "You then give up on answering it. Your customer keeps the money, and you owe us ₹3,000.00 for good. You cannot take this back.");
        await it.At("#dispute-accept .confirm .secondary").ClickAsync();
        await it.ReadsAsync("#dispute-accept", "Accept the dispute");
        Assert.DoesNotContain(it.Asked, asked => asked.EndsWith("/accept", StringComparison.Ordinal) && asked.Contains("/disputes/", StringComparison.Ordinal));

        await it.At("#dispute-accept button").ClickAsync();
        await it.At("#dispute-accept .confirm .danger").ClickAsync();
        await it.SaysAsync(Card, new Regex(@"^Dispute ₹3,000\.00 Lost You accepted it on .+\. Your customer keeps the money, and we take it out of your payouts\. Why "));
        await it.HidesAsync(Form);
        await it.PressAsync("disputes");
        await it.SaysAsync(List, new Regex(@" Opened .+ ₹3,000\.00 Lost$"));
    });

    [Fact]
    public Task WhatTheCardNetworkDecides_IsSaid_AndSoIsADeadlineThatPassed() => chrome.VisitAsync(async it =>
    {
        var orders = new List<OrderResponse>();
        foreach (var amount in new[] { "10000.00", "4000.00", "3000.00", "2000.00" })
        {
            orders.Add(await it.Merchant.PaidOrderAsync(amount));
            await it.PassAsync(TimeSpan.FromMinutes(1));
        }

        var disputes = new List<DisputeResponse>();
        foreach (var order in orders)
        {
            disputes.Add(await it.Merchant.DisputedAsync(order.OrderId));
            await it.PassAsync(TimeSpan.FromMinutes(1));
        }

        await AnswerFromTheServerAsync(it, disputes[0], "Delivered on the 3rd.");
        await DecideAsync(it, disputes[0], "Won");
        await DecideAsync(it, disputes[1], "Lost");
        await it.PaymentAsync(orders[0].OrderId);
        await it.SaysAsync(Card, new Regex(@"^Dispute ₹10,000\.00 Won The card network decided for you on .+\. You no longer owe us this money\. Why "));
        await it.PaymentAsync(orders[1].OrderId);
        await it.SaysAsync(Card, new Regex(@"^Dispute ₹4,000\.00 Lost The card network decided against you on .+\. Your customer keeps the money"));

        // What the gateway says of one whose time is over, before and after it has closed it.
        await it.ChangeNextAnswerAsync($"/v1/account/payments/{orders[2].OrderId}", payment =>
            payment["disputes"]![0]!["respondBy"] = it.Now.AddMinutes(-1).ToString("O"));
        await it.PaymentAsync(orders[2].OrderId);
        await it.SaysAsync(Card, "(Deadline passed)");
        await it.ChangeNextAnswerAsync($"/v1/account/payments/{orders[2].OrderId}", payment =>
        {
            payment["disputes"]![0]!["status"] = "Lost";
            payment["disputes"]![0]!["cause"] = "DEADLINE_PASSED";
        });
        await it.RefreshAsync();
        await it.SaysAsync(Card, "Lost It was not answered in time, so it was lost on ");

        // The first deadline is first, then those nobody has to answer, the newest first.
        await it.PressAsync("disputes");
        Assert.Equal(["₹3,000.00 Needs your answer", "₹2,000.00 Needs your answer", "₹4,000.00 Lost", "₹10,000.00 Won"],
            (await it.TextsAsync(List)).Select(row => row[row.IndexOf('₹', StringComparison.Ordinal)..]));
        await it.PressAsync("payments");
        Assert.Equal(["Answer the dispute", "Answer the dispute", "Dispute lost", "Dispute won"], await it.TextsAsync("#payments-list .right .help"));
    });

    [Fact]
    public Task WhatIsWonAfterItWasTakenOutOfAPayout_IsOwedToTheMerchant() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync("12000.00");
        var dispute = await it.Merchant.DisputedAsync(paid.OrderId);
        await it.RefreshAsync();
        await it.SaysAsync("#home-money", "You owe us ₹12,000.00 For refunds and disputed payments. We take it out of your next payouts.");
        await it.Merchant.PaidOrderAsync("19000.00");
        await AnswerFromTheServerAsync(it, dispute, "Delivered.");
        await DecideAsync(it, dispute, "Won");
        await it.RefreshAsync();
        await it.SaysAsync("#home-money", "You owe us Nothing We owe you ₹12,000.00 You won a dispute after we had taken its amount out of a payout. It goes towards what you owe us next.");
    });

    [Fact]
    public Task AListThatIsCut_SaysSo() => chrome.VisitAsync(async it =>
    {
        await it.Merchant.DisputedAsync((await it.Merchant.PaidOrderAsync()).OrderId);
        await it.ChangeNextAnswerAsync("/v1/account/disputes?limit=200", answer =>
        {
            var disputes = answer.AsArray();
            while (disputes.Count < 200)
            {
                disputes.Add(JsonNode.Parse(disputes[0]!.ToJsonString()));
            }
        });
        await it.PressAsync("disputes");
        await it.CountsAsync(List, 200);
        await it.ReadsAsync("#disputes-cut", "These are your newest 200 disputes.");
    });

    private static Task SubmitAsync(MerchantVisit it) => it.At(Form + " button[type=submit]").ClickAsync();

    private static async Task SendAsync(MerchantVisit it, string answer)
    {
        await it.At(Answer).FillAsync(answer);
        await SubmitAsync(it);
        await it.SureAsync(Form);
    }

    private static async Task AnswerFromTheServerAsync(MerchantVisit it, DisputeResponse dispute, string text)
    {
        using var answered = await DisputeFlows.AnswerAsync(it.Merchant.Server, dispute.DisputeId, $$"""{ "text": "{{text}}" }""");
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
    }

    private static async Task DecideAsync(MerchantVisit it, DisputeResponse dispute, string outcome)
    {
        using var decided = await DisputeFlows.DecideAsync(it.Merchant.Server, dispute.DisputeId, $$"""{ "outcome": "{{outcome}}" }""");
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
    }
}
