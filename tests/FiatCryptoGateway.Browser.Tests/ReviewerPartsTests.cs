using System.Net;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>What staff open on the console to read more about a merchant, a payment or a dispute.</summary>
public sealed class ReviewerPartsTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    [Fact]
    public async Task WhatStaffOpened_StaysOpen_AndIsReadAgain_WhenThePageIsDrawnAnew()
    {
        using var merchant = await MerchantAsync();
        var held = await HeldAsync(merchant);
        var dispute = await AnsweredAsync(merchant);
        await VisitAsync(async it =>
        {
            await it.ShowMerchantAsync(KeptMerchant.Name);
            await it.CountsAsync("main details[open]", 0);
            foreach (var (where, part) in new[]
            {
                ("#held-list", "Screening, history and decisions"), ("#dispute-list", "The merchant’s answer"), ("#dispute-list", "History"),
                ("#dispute-list", "Notifications to the merchant"), ("#merchant-account", "History"),
            })
            {
                await it.At($"{Item(where, held, dispute)} summary", part).ClickAsync();
            }

            await ReadsAllAsync(times: 1);
            await it.RefreshAsync();
            await ReadsAllAsync(times: 2);
            await it.CountsAsync("main details[open]", 5);

            async Task ReadsAllAsync(int times)
            {
                await it.SaysAsync($"{Item("#held-list", held, dispute)} details", "Order history");
                await it.SaysAsync($"{Item("#dispute-list", held, dispute)} details >> nth=0", "Delivered on the 3rd.");
                await it.SaysAsync($"{Item("#dispute-list", held, dispute)} details >> nth=1", "The merchant answered");
                await it.SaysAsync($"{Item("#dispute-list", held, dispute)} details >> nth=2", "Last error 1 Waiting");
                await it.SaysAsync("#merchant-account details", "Account opened");
                foreach (var asked in new[] { $"GET /v1/review/orders/{held}", $"GET /v1/review/disputes/{dispute}/webhooks" })
                {
                    Assert.Equal(times, it.Asked.Count(request => request == asked));
                }
            }
        });
    }

    [Fact]
    public async Task OfSeveralAlike_OnlyTheOnesThatStaffOpened_AreOpenAfterwards()
    {
        using var merchant = await MerchantAsync();
        var (held, otherHeld) = (await HeldAsync(merchant), await HeldAsync(merchant));
        var (dispute, otherDispute) = (await AnsweredAsync(merchant), await AnsweredAsync(merchant));
        var (registry, none) = (KeptMerchants.Registry(chrome.Host), CancellationToken.None);
        var (key, _) = await registry.CreateKeyAsync(merchant.Kept.Id, "Old shop", none);
        await registry.RevokeKeyAsync(merchant.Kept.Id, key.KeyId, none);
        await registry.OpenAsync(
            $"kept-{Guid.NewGuid():N}", "Initech Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, TestReviewer.Username, KeptMerchants.Why, none);
        await VisitAsync(async it =>
        {
            await it.ShowMerchantAsync(KeptMerchant.Name);
            await it.At("#merchant-account summary", "History").ClickAsync();
            await it.At($"{Item("#held-list", held, dispute)} summary").ClickAsync();
            await it.At($"{Item("#dispute-list", held, dispute)} summary", "The merchant’s answer").ClickAsync();
            await it.At($"{Item("#dispute-list", otherHeld, otherDispute)} summary", "History").ClickAsync();

            await it.RefreshAsync();

            await it.CountsAsync("main details[open]", 4);
            await it.SaysAsync($"{Item("#held-list", held, dispute)} details[open]", "Order history");
            await it.SaysAsync($"{Item("#dispute-list", held, dispute)} details[open]", "Delivered on the 3rd.");
            await it.SaysAsync($"{Item("#dispute-list", otherHeld, otherDispute)} details[open]", "The merchant answered");
            await it.SaysAsync("#merchant-account details[open]", "Account opened");
            await it.CountsAsync("#merchant-account details", 2); // the key that is revoked is in the other one

            await it.ShowMerchantAsync("Initech Books");
            await it.SaysAsync("#merchant-account", "Initech Books");
            await it.CountsAsync("#merchant-account details", 1);
            await it.CountsAsync("#merchant-account details[open]", 0);
        });
    }

    private async Task<SignedInMerchant> MerchantAsync()
    {
        var kept = await KeptMerchants.ActiveAsync(chrome.Host);
        return new SignedInMerchant(chrome.Host, kept, kept.Client(chrome.Host), KeptMerchantSignIns.Browser(chrome.Host, "nobody"));
    }

    /// <summary>A payment of a size that staff look at.</summary>
    private static async Task<Guid> HeldAsync(SignedInMerchant merchant)
    {
        var held = await merchant.OrderAsync("20000.00");
        await merchant.PayAsync(held);
        return held.OrderId;
    }

    /// <summary>A dispute that the merchant has answered.</summary>
    private static async Task<Guid> AnsweredAsync(SignedInMerchant merchant)
    {
        var dispute = await merchant.DisputedAsync((await merchant.PaidOrderAsync("6000.00")).OrderId, 2500m, "notReceived");
        using var answered = await DisputeFlows.AnswerAsync(merchant.Server, dispute.DisputeId, """{ "text": "Delivered on the 3rd." }""");
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        return dispute.DisputeId;
    }

    /// <summary>The held payment or the dispute in its list, for the page may list others too. Anything else is there once.</summary>
    private static string Item(string where, Guid held, Guid dispute) => where switch
    {
        "#held-list" => $"{where} .item:has-text('{held}')",
        "#dispute-list" => $"{where} .item:has-text('{dispute}')",
        _ => where,
    };

    private async Task VisitAsync(Func<ReviewerVisit, Task> look)
    {
        await using var browser = await chrome.BrowserAsync(desk: true);
        var it = new ReviewerVisit(chrome, await browser.NewPageAsync());
        await it.CheckAsync(async () =>
        {
            await it.OpenAsync();
            await it.SignInAsync();
            await look(it);
        });
    }
}
