using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Staff see the money between people's cards and wallets in the console: what is on its way, and what somebody did with cards.</summary>
public sealed class WalletCardMoneyTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string British = "4000008260000000";
    private const string GermanWithACode = "4000002760003184";
    private const string BritishWithTooLittle = "4000008260003178";
    private const string OnItsWay = "#card-money-list";
    private const string Person = "#person";
    private const string ByCard = "#person details:has(> summary:has-text('Money by card'))";
    private const string Tile = "a.tile[href='#card-money']";

    [Fact]
    public Task MoneyOnItsWay_IsListed_MarkedOnceItHasWaitedTooLong_AndGoneWhenItArrives() => VisitAsync(async it =>
    {
        await it.ReadsAsync(OnItsWay, "No card money is on its way.");
        await it.ReadsAsync("#count-card-money", "0");
        var network = chrome.Host.CardNetworkOf();
        network.Fail(nameof(IPaymentRail.CaptureAsync));
        network.Fail(nameof(IPaymentRail.RefundAsync));
        try
        {
            using var maya = await OpenAsync();
            var adding = await WalletFlows.GiveCardAsync(maya.App, British, "GBP", "5000");
            var since = Moment();
            await it.RefreshAsync();

            await it.ReadsAsync("#count-card-money", "1");
            await it.ReadsAsync("#hint-card-money", "");
            Assert.DoesNotContain("attention", await it.At(Tile).GetAttributeAsync("class"), StringComparison.Ordinal);
            await it.ReadsAsync(
                $"{OnItsWay} .item",
                $"₹5,000.00 Agreed, but not taken yet Under 2 minutes Number of the wallet {maya.ShortId} Card Visa ····0000 (GB) The card pays £48.04 "
                    + $"Waiting since {since} Card network’s reference card_{adding.TopUpId:N} Show the person");
            await it.CountsAsync($"{OnItsWay} .overdue", 0);

            await it.ChangeNextAnswerAsync("/v1/review/wallets/card-money", list => list[0]!["status"] = "Taken"); // as if the card had paid by now
            await it.RefreshAsync();
            await it.SaysAsync($"{OnItsWay} .badge.wait", "Taken, but not in the wallet yet");

            chrome.Time.Advance(TimeSpan.FromMinutes(29));
            await it.RefreshAsync();
            await it.SaysAsync(OnItsWay, "29 minutes");
            await it.CountsAsync($"{OnItsWay} .overdue", 0);
            chrome.Time.Advance(TimeSpan.FromMinutes(1));
            await it.RefreshAsync();

            await it.ReadsAsync("#hint-card-money", "1 waiting too long");
            Assert.Contains("attention", await it.At(Tile).GetAttributeAsync("class"), StringComparison.Ordinal);
            await it.SaysAsync($"{OnItsWay} .overdue .badge.warn", "30 minutes");
            await it.SaysAsync("#open-list", $"A card payment into wallet {maya.ShortId} was approved 30 minutes ago and could not be taken.");

            await it.At($"{OnItsWay} button[aria-label='Show the person with wallet {maya.ShortId}']").ClickAsync();
            await it.SaysAsync(Person, maya.Email);
            await it.SaysAsync(ByCard, new Regex("^Money by card \\(1\\) .* Agreed, but not taken yet 30 minutes card_")); // open, for it is why staff look

            network.Mend(nameof(IPaymentRail.CaptureAsync));
            await chrome.Host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
            await it.RefreshAsync();
            await it.ReadsAsync(OnItsWay, "No card money is on its way.");
            await it.ReadsAsync("#count-card-money", "0");
            await it.ReadsAsync("#hint-card-money", "");
            await it.SaysAsync(Person, "In the wallet ₹5,000.00");
            await it.CountsAsync($"{ByCard}[open]", 0);
        }
        finally
        {
            network.Mend(nameof(IPaymentRail.CaptureAsync));
            network.Mend(nameof(IPaymentRail.RefundAsync));
        }
    });

    [Fact]
    public Task WhatGoesBackToACard_SaysWhatTheCardGets_AndWhyWhenItCouldNotGoIn() => VisitAsync(async it =>
    {
        var network = chrome.Host.CardNetworkOf();
        using var noah = await OpenAsync();
        await WalletFlows.AddByCardAsync(noah.App, British, "GBP", "5000");
        using var maya = await OpenAsync();
        network.Fail(nameof(IPaymentRail.RefundAsync));
        network.Fail(nameof(IPaymentRail.CaptureAsync));
        try
        {
            Assert.Equal("Returning", (await WalletFlows.SendBackAsync(noah.App)).Status);
            await WalletFlows.GiveCardAsync(maya.App, British, "GBP", "4000");
            (await maya.App.PostAsync(WalletFlows.At("/v1/wallet/freeze"), content: null)).Dispose();
            network.Mend(nameof(IPaymentRail.CaptureAsync));
            chrome.Time.Advance(TimeSpan.FromMinutes(3));
            await chrome.Host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
            await it.RefreshAsync();

            await it.ReadsAsync("#count-card-money", "2");
            await it.SaysAsync(
                $"{OnItsWay} .item:has-text('{noah.ShortId}')", new Regex("^₹5,000.00 On its way back to the card 3 minutes .* The card gets £45.99 "));
            var refused = $"{OnItsWay} .item:has-text('{maya.ShortId}')";
            await it.SaysAsync(refused, new Regex("^₹4,000.00 On its way back to the card Under 2 minutes .* The card gets £38.43 "));
            await it.SaysAsync(refused, "The app told them: “Your wallet was frozen in the meantime. All of the money is going back to your card.”");
        }
        finally
        {
            network.Mend(nameof(IPaymentRail.CaptureAsync));
            network.Mend(nameof(IPaymentRail.RefundAsync));
            await chrome.Host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
            chrome.Time.Advance(TimeSpan.FromMinutes(3));
            await chrome.Host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
            await chrome.Host.Services.GetRequiredService<SendBackService>().SweepAsync(CancellationToken.None);
        }
    });

    [Fact]
    public Task WhatSomebodyDidWithCards_IsShownWithThem_TheLastFirst() => VisitAsync(async it =>
    {
        using var maya = await OpenAsync();
        await it.FindPersonAsync(maya.Email);
        await it.CountsAsync(ByCard, 0); // they did nothing with a card yet
        var added = await WalletFlows.GiveCardAsync(maya.App, British, "GBP", "5000");
        var refused = await WalletFlows.GiveCardAsync(maya.App, BritishWithTooLittle, "USD", "1000");
        (await maya.App.PostAsJsonAsync(WalletFlows.At($"/v1/wallet/top-ups/{refused.TopUpId}/code"), new { code = "123456" })).Dispose();
        var first = Moment();
        chrome.Time.Advance(TimeSpan.FromMinutes(1));
        await WalletFlows.SendBackAsync(maya.App);
        var second = Moment();
        chrome.Time.Advance(TimeSpan.FromMinutes(1));
        var asked = await WalletFlows.GiveCardAsync(maya.App, GermanWithACode, "EUR", "2000");
        var third = Moment();
        await it.RefreshAsync();
        await it.CountsAsync($"{ByCard}[open]", 0); // no money is on its way, although a bank waits for its code
        await it.At($"{ByCard} > summary", "Money by card (4)").ClickAsync();

        var rows = await it.TextsAsync($"{ByCard} tbody tr");

        Assert.Equal(4, rows.Count);
        Assert.Equal(
            $"{third} Adding money ₹2,000.00 €22.60 At {asked.Rate}, with a fee of ₹40.00 and GST of ₹7.20 Visa ····3184 (DE) The bank waits for its code card_{asked.TopUpId:N}",
            rows[0]);
        Assert.Equal($"{second} Sending back ₹5,000.00 £45.99 At 108.7034 Visa ····0000 (GB) Back on the card card_{added.TopUpId:N}", rows[1]);
        Assert.Contains(
            $"{first} Adding money ₹5,000.00 £48.04 At 106.5508, with a fee of ₹100.00 and GST of ₹18.00 Visa ····0000 (GB) In the wallet card_{added.TopUpId:N}", rows);
        Assert.Contains(
            $"{first} Adding money ₹1,000.00 $12.21 At 83.8983, with a fee of ₹20.00 and GST of ₹3.60 Visa ····3178 (GB) Nothing was taken "
                + $"The app told them: “There is not enough money on this card. Nothing was taken from your card.” card_{refused.TopUpId:N}",
            rows);
    });

    [Fact]
    public Task WhatStaffOpenOrClose_StaysSo_WhenThePageIsDrawnAnew() => VisitAsync(async it =>
    {
        const string Open = $"{Person} details[open] > summary";
        using var maya = await OpenAsync();
        await WalletFlows.AddByCardAsync(maya.App, British, "GBP", "5000");
        await it.FindPersonAsync(maya.Email);
        await it.At($"{ByCard} > summary").ClickAsync();
        await it.At($"{Person} summary", "History").PressAsync("Enter");
        await it.RefreshAsync();
        Assert.Equal(["Money by card (1)", "History (3)"], await it.TextsAsync(Open));

        // Nobody has opened anything of somebody else yet. Money on its way is open by itself, and can be closed all the same.
        using var noah = await OpenAsync();
        var network = chrome.Host.CardNetworkOf();
        network.Fail(nameof(IPaymentRail.CaptureAsync));
        try
        {
            await WalletFlows.GiveCardAsync(noah.App, British, "GBP", "5000");
            await it.FindPersonAsync(noah.Email);
            Assert.Equal(["Money by card (1)"], await it.TextsAsync(Open));
            await it.At($"{ByCard} > summary").ClickAsync();
            await it.RefreshAsync();
            await it.SaysAsync(Person, noah.Email);
            Assert.Empty(await it.TextsAsync(Open));
        }
        finally
        {
            network.Mend(nameof(IPaymentRail.CaptureAsync));
            await chrome.Host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
        }

        await it.FindPersonAsync(maya.Email);
        Assert.Equal(["Money by card (1)", "History (3)"], await it.TextsAsync(Open));
        await it.At($"{Person} summary", "History").ClickAsync();
        await it.RefreshAsync();
        Assert.Equal(["Money by card (1)"], await it.TextsAsync(Open));
        await it.At("#sign-out").ClickAsync();
        await it.SignInAsync();
        await it.FindPersonAsync(maya.Email);
        Assert.Empty(await it.TextsAsync(Open)); // whoever signs in next starts with everything closed
    });

    [Fact]
    public Task ACardThatTheNetworkKnowsNothingAboutYet_IsShownWithoutAReference() => VisitAsync(async it =>
    {
        using var maya = await OpenAsync();
        await WalletFlows.AddByCardAsync(maya.App, British, "GBP", "5000");
        await it.ChangeNextAnswerAsync(WalletFlows.Person(maya.WalletId), person =>
        {
            var money = person["cardMoney"]![0]!;
            (money["status"], money["reference"], money["cardCountry"]) = ("Started", null, null);
        });

        await it.RefreshAsync();
        await it.LookForPersonAsync(maya.Email);
        await it.SaysAsync(Person, maya.Email);
        await it.RefreshAsync(); // whoever is shown is read again, and this is the answer that is changed

        await it.At($"{ByCard} > summary").ClickAsync();
        Assert.EndsWith(" Visa ····0000 The bank is being asked –", Assert.Single(await it.TextsAsync($"{ByCard} tbody tr")), StringComparison.Ordinal);
    });

    [Fact]
    public Task NothingOfIt_StaysOnThePage_OnceStaffSignOut() => VisitAsync(async it =>
    {
        var network = chrome.Host.CardNetworkOf();
        network.Fail(nameof(IPaymentRail.CaptureAsync));
        try
        {
            using var maya = await OpenAsync();
            await WalletFlows.GiveCardAsync(maya.App, British, "GBP", "5000");
            await it.RefreshAsync();
            await it.SaysAsync(OnItsWay, maya.ShortId);

            await it.At("#sign-out").ClickAsync();
            await it.ShowsAsync("#sign-in");

            Assert.DoesNotContain(maya.ShortId, await it.Page.ContentAsync(), StringComparison.Ordinal);
            await it.SignInAsync();
            await it.SaysAsync(OnItsWay, maya.ShortId);
        }
        finally
        {
            network.Mend(nameof(IPaymentRail.CaptureAsync));
            chrome.Time.Advance(TimeSpan.FromMinutes(3));
            await chrome.Host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
        }
    });

    /// <summary>How the page writes this moment in India.</summary>
    private string Moment()
    {
        var there = chrome.Time.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
        return there.ToString("d MMM yyyy, h:mm ", CultureInfo.InvariantCulture) + (there.Hour < 12 ? "am" : "pm");
    }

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

    /// <summary>
    /// Somebody new whose passport and visa staff have approved. Staff signed in on the page a moment ago, and a code works once, so the gateway's
    /// clock moves on to the next one first.
    /// </summary>
    private async Task<Somebody> OpenAsync()
    {
        chrome.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var email = WalletFlows.NewEmail();
        var signedIn = await chrome.Host.SignUpAndBeApprovedAsync(email);
        return new Somebody(email, signedIn.Wallet.WalletId, chrome.Host.ClientWith(signedIn.Token));
    }

    private sealed record Somebody(string Email, Guid WalletId, HttpClient App) : IDisposable
    {
        /// <summary>How staff and alerts name the wallet.</summary>
        public string ShortId => WalletId.ToString("N")[..8].ToUpperInvariant();

        public void Dispose() => App.Dispose();
    }
}
