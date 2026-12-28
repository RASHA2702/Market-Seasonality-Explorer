using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Tests;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>How a session on the merchant's page begins and ends, and what is left of it then.</summary>
public sealed partial class MerchantSignInTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    [Fact]
    public async Task TheLinkFromStaff_SetsUpTheSignInOnce_AndIsGoneFromThePageAndItsAddress()
    {
        var merchant = await KeptMerchants.OpenAsync(chrome.Host);
        await chrome.VisitAsync(merchant, async it =>
        {
            var link = it.Page.Url;
            await it.SaysAsync("#set-up", $"For {KeptMerchant.Name}. This link works once, until ");
            await it.HoldsAsync("#set-up-id", merchant.Id);
            await it.ShowsAsync("#qr svg");

            await it.At("#new-password").FillAsync(KeptMerchantSignIns.Password);
            await it.At("#repeat-password").FillAsync(KeptMerchantSignIns.Password + "!");
            await it.At("#set-up-code").FillAsync(it.Code());
            await it.At("#set-up-form button[type=submit]").ClickAsync();
            await it.ReadsAsync("#set-up-form .error", "The two passwords are not the same.");

            await it.At("#repeat-password").FillAsync(KeptMerchantSignIns.Password);
            await it.At("#set-up-code").FillAsync(it.WrongCode());
            await it.At("#set-up-form button[type=submit]").ClickAsync();
            await it.SaysAsync("#set-up-form .error", "code");
            await Expect(it.At("#set-up-code")).ToBeFocusedAsync();
            await it.HoldsAsync("#set-up-code", "");
            await it.HoldsAsync("#new-password", KeptMerchantSignIns.Password);

            var key = await it.TextAsync("#authenticator-key");
            await it.SetUpAsync();
            Assert.Equal("#home", it.Place);
            await it.SaysAsync("#sign-in-notice", "This is your first sign-in.");
            var left = await it.LeftAsync();
            Assert.DoesNotContain(key, left, StringComparison.Ordinal);
            Assert.DoesNotContain(KeptMerchantSignIns.Password, left, StringComparison.Ordinal);

            await it.Page.GotoAsync("about:blank");
            await it.Page.GotoAsync(link);
            await it.ShowsAsync("#link-problem");
            await it.HidesAsync("#try-again");
            await it.At("#sign-in-instead").ClickAsync();
            await it.ShowsAsync("#sign-in-form");
            Assert.Equal("", it.Place);
        }, setUp: false);
    }

    [Fact]
    public Task WhoeverSignsIn_IsToldWhatWasTriedSinceTheLastTime() => chrome.VisitAsync(async it =>
    {
        await it.At("#sign-out").ClickAsync();
        await it.SignInAsync("a password that is not theirs");
        await it.ShowsAsync("#sign-in-form .error");
        await it.HoldsAsync("#password", "");
        await it.SignInAsync();
        await it.ArrivedAsync("home");
        await it.SaysAsync("#sign-in-notice", Guessed());
        await it.PressAsync("payments");
        await it.HidesAsync("#sign-in-notice");

        await it.At("#sign-out").ClickAsync();
        await it.SignInAsync(code: it.WrongCode());
        await it.ShowsAsync("#sign-in-form .error");
        await it.SignInAsync();
        await it.ArrivedAsync("home");
        await it.SaysAsync("#sign-in-notice", "1 attempt with the right password and a wrong code failed. If that was not you, someone knows your password");
        await it.PressAsync("payments");
        await it.ShowsAsync("#sign-in-notice"); // a warning stays
    });

    [Fact]
    public Task SomebodyWhoIsAwayFor30Minutes_IsSignedOut_AndNothingOfTheMerchantIsLeftInThePage() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        await LookAndTypeEverywhereAsync(it, paid.OrderId);
        int Kept() => it.Asked.Count(asked => asked == "GET /v1/account");

        // Somebody who writes for longer than the gateway keeps a session that asks for nothing.
        var before = Kept();
        await it.PassAsync(TimeSpan.FromMinutes(10));
        await it.Page.Keyboard.PressAsync("Shift");
        await it.PassAsync(TimeSpan.FromMinutes(6));
        await it.WaitAsync();
        Assert.Equal(before + 1, Kept());
        await it.ShowsAsync("#account");

        await it.PassAsync(TimeSpan.FromMinutes(16));
        await it.WaitAsync();
        Assert.Equal(before + 1, Kept()); // nobody is there, so the session is not kept open

        await it.PassAsync(TimeSpan.FromMinutes(15));
        await it.ReadsAsync("#sign-in-said", "Signed out after 30 minutes without activity.");
        Assert.DoesNotMatch(OfTheMerchant(), await it.LeftAsync());
        await it.CountsAsync(".question", 0);
        Assert.Equal($"#payments/{paid.OrderId}", it.Place);
        await it.UntilAsync(async () => !await it.SessionIsOpenAsync());

        await it.SignInAsync();
        await it.ArrivedAsync("payment");
        await it.SaysAsync("#payment-view h1", "₹10,000.00");
        await it.HoldsAsync("#refund-amount", "");
        await Expect(it.At("#refund-form button[type=submit]")).ToBeEnabledAsync();
    });

    [Fact]
    public Task SigningOut_ForgetsEverything_EvenWhatComesAfterwards() => chrome.VisitAsync(async it =>
    {
        var paid = await it.Merchant.PaidOrderAsync();
        var disputed = await LookAndTypeEverywhereAsync(it, paid.OrderId);

        // A new key is asked for, and its answer is still on its way.
        var answer = await it.HoldNextAnswerAsync("/v1/account/keys", "POST");
        await it.GoAsync("#settings", "settings");
        await it.At("#key-label").FillAsync("Till");
        await it.At("#key-form button[type=submit]").ClickAsync();
        var key = (string)(await answer.CameAsync())["apiKey"]!;

        await it.At("#sign-out").ClickAsync();
        await it.ReadsAsync("#sign-in-said", "Signed out.");
        Assert.DoesNotMatch(OfTheMerchant(), await it.LeftAsync());
        Assert.Equal("", it.Place);
        await it.UntilAsync(async () => !await it.SessionIsOpenAsync());

        await answer.LetGoAsync();
        Assert.StartsWith("gwk_test_", key, StringComparison.Ordinal);
        Assert.DoesNotMatch(OfTheMerchant(), await it.LeftAsync());
        await it.ShowsAsync("#sign-in");

        await it.Page.GoBackAsync();
        await it.WaitAsync();
        await it.ShowsAsync("#sign-in");
        Assert.DoesNotMatch(OfTheMerchant(), await it.LeftAsync());

        // Not even what was written about a dispute and not sent is there for whoever signs in next.
        await it.SignInAsync();
        await it.ShowsAsync("#account");
        await it.PaymentAsync(disputed);
        await it.HoldsAsync("#dispute-answer", "");
    });

    [Fact]
    public Task WhatWasOnItsWayWhenSomebodySignedOut_IsNotShownToWhoeverSignsInNext() => chrome.VisitAsync(async it =>
    {
        await it.GoAsync("#settings", "settings");
        var balance = await it.HoldNextAnswerAsync("/v1/account/balance");
        await it.StartGoingAsync("#home");
        await balance.CameAsync();
        await it.At("#sign-out").ClickAsync();
        await it.SignInAsync();
        await it.ArrivedAsync("home");
        await balance.LetGoAsync();
        await it.ShowsAsync("#home-view");
        await it.HidesAsync("#account-error");
        await it.HidesAsync("#sign-in");
    });

    [Fact]
    public Task ASessionTheGatewayHasEnded_IsOverOnThePageToo_AndThatIsSaidOnce() => chrome.VisitAsync(async it =>
    {
        await it.EndSessionAsync();
        await it.StartGoingAsync("#payouts");
        await it.ReadsAsync("#sign-in-said", "Your session has ended. Sign in again.");
        Assert.DoesNotMatch(OfTheMerchant(), await it.LeftAsync());

        await it.SignInAsync();
        await it.ArrivedAsync("payouts");
        await it.GoAsync("#settings", "settings");
        await it.EndSessionAsync();
        await it.At("#key-form button[type=submit]").ClickAsync();
        await it.ReadsAsync("#sign-in-said", "Your session has ended. Sign in again.");
        Assert.NotNull(await it.At("#key-form .error").GetAttributeAsync("hidden"));
    });

    [Fact]
    public async Task ALinkFromStaffOpenedInThePage_EndsTheSession_AndIsSetUp()
    {
        var merchant = await KeptMerchants.ActiveAsync(chrome.Host);
        await chrome.VisitAsync(merchant, async it =>
        {
            var link = await KeptMerchantSignIns.InvitedAsync(chrome.Host, merchant);
            await it.StartGoingAsync(link.Fragment);
            await it.ShowsAsync("#set-up-replaces");
            await Expect(it.At("#account-name")).ToBeEmptyAsync();
            await it.UntilAsync(async () => !await it.SessionIsOpenAsync());
        });
    }

    [Fact]
    public Task WhatThePageAsksFor_GoesWithoutCookies_AndIsNeverAnsweredFromTheBrowsersMemory() => chrome.VisitAsync(async it =>
    {
        // Something else at this address has left a cookie in the browser, which would send it along by itself.
        await it.Page.Context.AddCookiesAsync([new() { Name = "left", Value = "by-another-page", Url = chrome.Address.ToString() }]);
        var plain = await it.HeadersAsync("/health", () => it.Page.EvaluateAsync("() => fetch('/health').then(() => null)"));
        Assert.Equal("left=by-another-page", plain["cookie"]);

        foreach (var (path, ask) in new (string, Func<Task>)[]
        {
            ("/v1/account/payments", () => it.GoAsync("#payments", "payments")),
            ("/v1/account/sign-out", () => it.At("#sign-out").ClickAsync()),
        })
        {
            var headers = await it.HeadersAsync(path, ask);
            Assert.StartsWith("Bearer ", headers["authorization"], StringComparison.Ordinal);
            Assert.DoesNotContain("cookie", headers.Keys);
            Assert.Equal("no-cache", headers["cache-control"]);
        }
    });

    /// <summary>
    /// Looks at every place, and leaves something typed in the forms and a question open on this payment. Returns another payment, whose
    /// dispute has an answer that was written and not sent.
    /// </summary>
    private static async Task<Guid> LookAndTypeEverywhereAsync(MerchantVisit it, Guid paid)
    {
        await it.Merchant.RefundAsync(paid, 100m);
        var disputed = await it.Merchant.PaidOrderAsync("5000.00");
        await it.Merchant.DisputedAsync(disputed.OrderId);
        foreach (var place in new[] { "home", "payments", "refunds", "settings", "disputes", "statement" })
        {
            await it.GoAsync("#" + place, place);
        }

        await it.PaymentAsync(disputed.OrderId);
        await it.At("#dispute-answer").FillAsync("secret words");
        await it.GoAsync("#payouts", "payouts");
        await it.At("#payouts-view summary", "Add a wallet").ClickAsync();
        await it.At("#wallet-label").FillAsync("secret words");
        await it.PaymentAsync(paid);
        await it.At("#refund-amount").FillAsync("77.00");
        await it.At("#refund-reason").FillAsync("secret words");
        await it.At("#refund-form button[type=submit]").ClickAsync();
        await it.ShowsAsync("#refund-form .question");
        return disputed.OrderId;
    }

    [GeneratedRegex("Globex|cust_|₹|10,000|77\\.00|Visa|0x|Item returned|secret words|gwk_|Ethereum|USDC|2026")]
    private static partial Regex OfTheMerchant();

    [GeneratedRegex(@"You last signed in on \d+ \w+ \d{4}, .+\. Since then, 1 attempt with a wrong password failed\.")]
    private static partial Regex Guessed();
}
