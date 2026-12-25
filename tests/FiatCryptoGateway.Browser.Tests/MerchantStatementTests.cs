using System.Globalization;
using System.Text.Json.Nodes;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>The statement on the merchant's page: the days it covers, what moved on them, and what that comes to.</summary>
public sealed class MerchantStatementTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string From = "#statement-from";
    private const string To = "#statement-to";
    private const string List = "#statement-list li";
    private const string Problem = "#statement-form .error";

    [Fact]
    public Task WhatMovedInTheLast30Days_IsThereOnce_TheOldestFirst_AndLeadsToItsPayment() => chrome.VisitAsync(async it =>
    {
        var first = await it.Merchant.PaidOrderAsync();
        await it.Merchant.RefundAsync(first.OrderId, 2500m);
        for (var paid = 1; paid < 7; paid++)
        {
            await it.PassAsync(TimeSpan.FromMinutes(1));
            await it.Merchant.PaidOrderAsync("6000.00");
        }

        await it.PressAsync("payouts");
        await it.At("#payouts-view a[href='#statement']").ClickAsync();
        await it.ArrivedAsync("statement");
        Assert.Equal(29, (await DayAsync(it, To)).DayNumber - (await DayAsync(it, From)).DayNumber);
        await it.CountsAsync(List, 25);
        var all = await it.AnswerAsync("/statement?limit=500");
        var movements = all["movements"]!.AsArray();
        Assert.True(movements.Count > 25);
        await it.At("#statement-more").ClickAsync();
        await it.CountsAsync(List, movements.Count);
        await it.HidesAsync("#statement-more");
        Assert.Equal(movements.Select(movement => $"#payments/{movement!["orderId"]}"),
            await it.At(List + " a").EvaluateAllAsync<string[]>("links => links.map((link) => link.hash)"));

        // What the refund left owing came out of the next payment's share.
        await it.SaysAsync("#statement-balances", "Balance At the start At the end Waiting to be paid out to you Nothing Nothing You owe us Nothing Nothing");
        var totals = await it.TextsAsync("#statement-totals tbody tr");
        Assert.Equal(["Our fee 7", "GST on our fee 7", "Refunded to your customer 1"], totals.Where(total => total.Contains('₹', StringComparison.Ordinal))
            .Select(total => total[..total.IndexOf('₹', StringComparison.Ordinal)].Trim()).Where(total => !total.Contains("owed", StringComparison.Ordinal)));
        Assert.Contains(totals, total => total.StartsWith("Your share of a payment 7 ", StringComparison.Ordinal));
        Assert.Contains(totals, total => total.StartsWith("Paid out to you 7 ", StringComparison.Ordinal));
        Assert.Contains(totals, total => total.StartsWith("Paid off what you owed 1 ", StringComparison.Ordinal));

        await it.At(List + " a").First.ClickAsync();
        await it.ArrivedAsync("payment");
        Assert.Equal($"#payments/{first.OrderId}", it.Place);
        await it.ReadsAsync("#payment-back", "← Statement");
    });

    [Fact]
    public Task OtherDays_CanBeAskedFor_AndWhatIsWrongWithThemIsSaid() => chrome.VisitAsync(async it =>
    {
        await it.Merchant.PaidOrderAsync();
        await it.GoAsync("#statement", "statement");
        var today = await it.At(To).InputValueAsync();
        var moved = await it.At(List).CountAsync();
        Assert.True(moved > 0);
        await ShowAsync(it, today, today);
        await it.HoldsAsync(From, today);
        await it.CountsAsync(List, moved);
        Assert.Contains($"GET /v1/account/statement?from={today}&to={today}&limit=25", it.Asked);

        await ShowAsync(it, "2026-01-01", "2026-01-31");
        await it.ReadsAsync("#statement-none", "Nothing moved on these days.");
        await it.CountsAsync(List, 0);
        await it.HidesAsync("#statement-added");
        var asked = it.Asked.Count;
        await ShowAsync(it, "2026-02-10", "2026-01-31");
        await it.ReadsAsync(Problem, "The first day comes after the last one.");
        Assert.Equal(asked, it.Asked.Count);
        await ShowAsync(it, "2024-01-01", "2026-01-31");
        await it.ReadsAsync(Problem, "A statement covers at most 366 days.");
        await it.HoldsAsync(From, "2024-01-01"); // what was typed stays, to be put right
        await it.RefreshAsync();
        await it.HoldsAsync(From, "2026-01-01"); // these are the days that are shown

        await it.PressAsync("payouts");
        await it.GoAsync("#statement", "statement");
        await it.HoldsAsync(To, today);
        await it.CountsAsync(List, moved);
        await it.HidesAsync(Problem);
    });

    [Fact]
    public Task EveryKindOfMovement_HasItsOwnWords_AndTheStartComesBeforeTheEnd() => chrome.VisitAsync(async it =>
    {
        await it.Merchant.PaidOrderAsync();
        var words = new Dictionary<string, string>
        {
            ["SettlementDue"] = "Your share of a payment", ["SettlementSent"] = "Paid out to you", ["ServiceFee"] = "Our fee", ["Gst"] = "GST on our fee",
            ["NetworkFee"] = "Network fee", ["Refund"] = "Refunded to your customer", ["Chargeback"] = "Taken back in a dispute",
            ["ChargebackReversed"] = "Given back, because you won the dispute", ["SettlementSetOff"] = "Kept back for what you owed",
            ["OwedRepaid"] = "Paid off what you owed", ["Other"] = "Something else",
        };
        await it.ChangeNextAnswerAsync("/v1/account/statement", answer =>
        {
            var one = answer["movements"]![0]!.ToJsonString();
            answer["movements"] = new JsonArray([.. words.Keys.Select(type =>
            {
                var movement = JsonNode.Parse(one)!;
                movement["type"] = type;
                return movement;
            })]);
            answer["opening"]!["waitingToSettle"] = JsonNode.Parse("""[{ "asset": "USDC@ethereum", "amount": "11.000000" }]""");
            answer["closing"]!["waitingToSettle"] = JsonNode.Parse("""[{ "asset": "USDC@ethereum", "amount": "22.000000" }]""");
            answer["closing"]!["owedToGateway"] = JsonNode.Parse("""[{ "asset": "INR", "amount": "-750.00" }]""");
        });
        await it.GoAsync("#statement", "statement");
        Assert.Equal(words.Values, await it.TextsAsync(List + " .left > strong"));
        await it.SaysAsync("#statement-balances", "Waiting to be paid out to you 11.000000 USDC on Ethereum 22.000000 USDC on Ethereum You owe us Nothing Nothing We owe you Nothing ₹750.00");
    });

    private static async Task ShowAsync(MerchantVisit it, string from, string to)
    {
        await it.At(From).FillAsync(from);
        await it.At(To).FillAsync(to);
        await it.At("#statement-form button[type=submit]").ClickAsync();
        await it.UntilAsync(() => it.At("#statement-form button[type=submit]").IsEnabledAsync());
    }

    private static async Task<DateOnly> DayAsync(MerchantVisit it, string field) =>
        DateOnly.ParseExact(await it.At(field).InputValueAsync(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
