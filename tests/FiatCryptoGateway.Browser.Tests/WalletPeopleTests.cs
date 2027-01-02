using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>
/// Staff look after the people with a wallet in the console: whose passport and visa wait for them, who is in front of them now, and which
/// wallet to freeze.
/// </summary>
public sealed class WalletPeopleTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Why = "Seen at the counter.";
    private const string Waiting = "#people-waiting";
    private const string Latest = "#people-latest";
    private const string Person = "#person";
    private const string Tile = "a.tile[href='#people']";

    [Fact]
    public Task Staff_FindWhoeverIsInFrontOfThem_AndOnceTheyApprove_TheMoneyCanMove() => VisitAsync(async it =>
    {
        using var mei = await SignUpAsync();
        await it.RefreshAsync();
        await it.At("#people > details > summary").ClickAsync();
        await it.SaysAsync(Latest, new Regex($"– {mei.Email} Not sent yet – – Signed up {Day()}"));
        await it.FindPersonAsync($"  {mei.Email.ToUpperInvariant()} ", mei.Email);
        await it.SaysAsync(Person, "None sent yet. The person sends them in the app.");
        await it.SaysAsync(Person, new Regex("The app tells them To send a passport and a visa"));

        await WalletFlows.SendPapersAsync(mei.App, "TEST20011");
        await mei.CannotAddMoneyAsync();
        await it.RefreshAsync(); // whoever is shown is read again too

        var row = $"{Waiting} tr:has-text('{mei.Email}')";
        await it.SaysAsync(row, new Regex($"^Mei Testperson {mei.Email} Waiting for a decision Nothing {Day(30)} {Day()}, "));
        await it.SaysAsync(Person, new Regex(
            $"Mei Testperson Waiting for a decision Passport XXXX0011 Country UTO Visa XXXX0030 Visa until {Day(30)} Found nothing Checked by sandbox.* Sent {Day()}, "));
        await it.SaysAsync($"{Person} .account-title", "Mei Testperson");
        await it.CountsAsync($"{Person} dt:has-text('Waiting for a decision')", 0); // since when is said once
        await it.SaysAsync(Person, new Regex(
            $"Signs in with {mei.Email} Signed up {Day()}, .* In the wallet ₹0.00 Number of the wallet {mei.ShortId} The app tells them That the papers are being checked"));
        Assert.DoesNotContain("TEST20011", await it.Page.ContentAsync(), StringComparison.Ordinal);

        await it.At($"{Person} .decisions button", "Approve").ClickAsync();
        await it.SaysAsync($"{Person} .decision-form", "Approve only with the person, the passport and the visa in front of you.");
        Assert.DoesNotContain("public office", await it.TextAsync($"{Person} .decision-form"), StringComparison.Ordinal);
        await it.DecideAboutPersonAsync("Approve", Why);

        await it.CountsAsync(row, 0);
        await it.SaysAsync($"{Latest} tr:has-text('{mei.Email}')", new Regex($"Approved Nothing {Day(30)}"));
        await it.SaysAsync(Person, new Regex($"The app tells them That the papers are approved .* Approved {Day()}, "));
        await HistoryIsAsync(it, "1 Signed up the person", "2 Papers sent the person", $"3 Papers approved compliance-officer {Why}");
        await WalletFlows.AddByCardAsync(mei.App, "500.00");
        await it.RefreshAsync();
        await it.SaysAsync(Person, new Regex("In the wallet ₹500.00"));

        await it.DecideAboutPersonAsync("Take the approval back", "The passport was not theirs.");
        await it.SaysAsync(Person, new Regex($"The app tells them That the papers were not accepted, and not why .* Approval taken back {Day()}, "));
        await it.CountsAsync($"{Person} .decisions button:has-text('approv')", 0);
        await mei.CannotAddMoneyAsync();
    });

    [Fact]
    public Task WhatWasFound_IsCountedForStaff_AndSomeOfItNobodyCanApprove() => VisitAsync(async it =>
    {
        using var clean = await SignUpAsync("TEST20021");
        await it.RefreshAsync();
        await it.ReadsAsync("#hint-people", "");
        Assert.DoesNotContain("attention", await it.At(Tile).GetAttributeAsync("class"), StringComparison.Ordinal); // they wait for the person to come

        using var minister = await SignUpAsync("TEST20036");
        using var lost = await SignUpAsync("TEST20047");
        using var listed = await SignUpAsync("TEST20058");
        await it.RefreshAsync();

        await it.ReadsAsync("#hint-people", "3 with something found");
        await it.ReadsAsync("#count-people", (await it.TextsAsync($"{Waiting} tbody tr")).Count.ToString(CultureInfo.InvariantCulture));
        Assert.Contains("attention", await it.At(Tile).GetAttributeAsync("class"), StringComparison.Ordinal);
        await it.SaysAsync($"{Waiting} tr:has-text('{lost.Email}')", "The passport was reported lost or stolen");

        await it.FindPersonAsync(minister.Email);
        await it.SaysAsync(Person, "the person holds a public office");
        await it.At($"{Person} .decisions button", "Approve").ClickAsync();
        await it.SaysAsync($"{Person} .decision-form", "say in the reason who agreed to it");
        await it.DecideAboutPersonAsync("Approve", "The head of compliance agreed.");
        await it.SaysAsync(Person, "That the papers are approved");

        foreach (var (person, found) in new[] { (lost, "the passport was reported lost or stolen"), (listed, "the person is on a sanctions list") })
        {
            await it.FindPersonAsync(person.Email);
            await it.SaysAsync(Person, found);
            await it.SaysAsync(Person, "Nobody can be approved with a passport that was reported lost, or when they are on a sanctions list.");
            await it.CountsAsync($"{Person} .decisions button:has-text('approv')", 0);
            await it.DecideAboutPersonAsync("Reject", Why);
            await it.SaysAsync(Person, new Regex($"Rejected {Day()}, "));
            await it.CountsAsync($"{Person} .decisions button:has-text('Reject')", 0);
            await it.CountsAsync($"{Person} .help", 0);
        }

        await it.ReadsAsync("#hint-people", "");
        await WalletFlows.SendPapersAsync(lost.App, "TEST20061"); // the passport they were given instead
        await it.FindPersonAsync(lost.Email);
        await it.SaysAsync(Person, new Regex("Mei Testperson Waiting for a decision Passport XXXX0061"));
        await it.At($"{Person} summary", "Earlier ones (1)").ClickAsync();
        await it.SaysAsync($"{Person} details .item", new Regex("Mei Testperson Rejected Passport XXXX0047"));
        await it.RefreshAsync();
        Assert.Equal(["Earlier ones (1)"], await it.TextsAsync($"{Person} details[open] > summary"));
    });

    [Fact]
    public Task AVisaThatEnds_IsShownAsEnded_WhateverStaffDecided() => VisitAsync(async it =>
    {
        using var approved = await SignUpAsync("TEST20071", "VISA00000");
        using var waiting = await SignUpAsync("TEST20081", "VISA00000");
        await it.FindPersonAsync(approved.Email);
        await it.DecideAboutPersonAsync("Approve", Why);

        chrome.Time.Advance(TimeSpan.FromDays(1));
        await it.At("#refresh").ClickAsync();
        await it.ShowsAsync("#sign-in"); // the session is over too
        await it.SignInAsync();

        await it.FindPersonAsync(approved.Email);
        await it.SaysAsync(Person, new Regex("The app tells them That the visa has ended .* Mei Testperson Approved Visa ended Passport"));
        await it.CountsAsync($"{Person} .help", 0); // there is nothing left to decide
        await it.FindPersonAsync(waiting.Email);
        await it.SaysAsync(Person, new Regex("Mei Testperson Waiting for a decision Visa ended Passport"));
        await it.SaysAsync(Person, "The visa has ended, so these cannot be approved. Reject them, and the person can send newer ones.");
        await it.CountsAsync($"{Person} .help", 1);
        await it.CountsAsync($"{Person} .decisions button:has-text('approv')", 0);

        using var again = await approved.SignInAgainAsync();
        await WalletFlows.SendPapersAsync(again.App, "TEST20071", "VISA00040");
        await it.FindPersonAsync(approved.Email);
        await it.At($"{Person} summary", "Earlier ones (1)").ClickAsync();
        await it.ReadsAsync($"{Person} details .item .row", "Mei Testperson Replaced by newer ones");
    });

    [Fact]
    public Task Staff_SeeWhetherThePersonHasAPinThatWorks_AndOnHowManyPhones() => VisitAsync(async it =>
    {
        using var mei = await SignUpAsync();
        await it.FindPersonAsync(mei.Email);
        await it.SaysAsync(Person, "PIN None yet Phones that open it with the PIN 0");

        await WalletFlows.ChoosePinAsync(mei.App);
        var phone = await WalletFlows.RememberPhoneAsync(mei.App);
        await it.RefreshAsync();
        await it.SaysAsync(Person, new Regex($"PIN Chosen {Day()}, .* Phones that open it with the PIN 1"));

        for (var wrong = 1; wrong <= 5; wrong++)
        {
            using var refused = await mei.App.PostAsJsonAsync(WalletFlows.At(WalletFlows.OnPhone), new { secret = phone.Secret, pin = "271809" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        }

        await it.RefreshAsync();
        await it.SaysAsync(Person, new Regex($"PIN Blocked since {Day()}, .*, after wrong ones. They choose another one with their password. Phones"));
        await HistoryIsAsync(
            it, "1 Signed up the person", "2 PIN chosen the person", "3 Phone remembered the person", "4 PIN blocked after wrong ones the person");
    });

    [Fact]
    public Task Staff_FreezeAWallet_AndLiftOnlyTheirOwnFreeze() => VisitAsync(async it =>
    {
        using var mei = await SignUpAsync("TEST20091");
        await it.FindPersonAsync(mei.Email);
        await it.At($"{Person} .decisions button", "Freeze the wallet").ClickAsync();
        await it.SaysAsync($"{Person} .decision-form", "Only staff can lift it.");
        await it.DecideAboutPersonAsync("Freeze the wallet", "The phone is gone.");

        await it.SaysAsync(Person, new Regex($"Frozen by staff Since {Day()}, .* Only staff can lift it."));
        await it.SaysAsync($"{Person} .account-title", "Frozen");
        await it.SaysAsync($"{Waiting} tr:has-text('{mei.Email}')", "Frozen");
        using (var signedOut = await mei.App.GetAsync(WalletFlows.At(WalletFlows.Wallet)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);
        }

        using var again = await mei.SignInAgainAsync();
        await again.FreezeAsync();
        await it.RefreshAsync();
        await it.SaysAsync(Person, new Regex($"Frozen by the person Since {Day()}, .* Only they can lift it. Frozen by staff"));
        await it.At($"{Person} .decisions button", "Lift the freeze").ClickAsync();
        await it.SaysAsync($"{Person} .decision-form", "The wallet stays frozen until the person lifts their own freeze too.");
        await it.DecideAboutPersonAsync("Lift the freeze", "There is a new phone.");

        await it.CountsAsync($"{Person} dt:has-text('Frozen by staff')", 0);
        await it.SaysAsync(Person, "Frozen by the person");
        await it.SaysAsync($"{Person} .account-title", "Frozen");
        await it.SaysAsync($"{Waiting} tr:has-text('{mei.Email}')", "Frozen");
        await it.CountsAsync($"{Person} .decisions button:has-text('Lift the freeze')", 0);
        await HistoryIsAsync(
            it, "1 Signed up the person", "2 Papers sent the person", "3 Wallet frozen compliance-officer The phone is gone.", "4 Wallet frozen the person",
            "5 Freeze lifted compliance-officer There is a new phone.");

        await it.DecideAboutPersonAsync("Freeze the wallet", Why);
        await (await again.SignInAgainAsync()).UnfreezeAsync();
        await it.RefreshAsync();
        await it.At($"{Person} .decisions button", "Lift the freeze").ClickAsync();
        await it.SaysAsync($"{Person} .decision-form", "Money can move again, as far as the papers allow.");
    });

    [Fact]
    public Task WhoeverIsLookedForNext_TakesThePlaceOfWhoeverWasShown() => VisitAsync(async it =>
    {
        using var first = await SignUpAsync("TEST20101");
        using var second = await SignUpAsync("TEST20111");
        var show = $"{Waiting} button[aria-label='Show {first.Email}']";
        await it.RefreshAsync();
        await it.At(show).ClickAsync();
        await it.SaysAsync(Person, first.Email);

        await it.LookForPersonAsync("nobody@example.com");
        await it.ReadsAsync("#find-person-form .error", "Nobody signs in to a wallet with this address.");
        await it.ReadsAsync(Person, "");
        await it.HoldsAsync("#find-person", "nobody@example.com");

        var late = await it.HoldNextAnswerAsync($"/v1/review/wallets/people/{first.WalletId}");
        await it.At(show).ClickAsync();
        await late.CameAsync();
        await it.LookForPersonAsync("still-nobody@example.com");
        await it.HoldsAsync("#find-person", "still-nobody@example.com");
        await it.ShowsAsync("#find-person-form .error");
        await late.LetGoAsync();
        await it.ReadsAsync(Person, "");

        late = await it.HoldNextAnswerAsync($"/v1/review/wallets/people/{first.WalletId}");
        await it.At(show).ClickAsync();
        await late.CameAsync();
        await it.FindPersonAsync(second.Email);
        await late.LetGoAsync();
        Assert.DoesNotContain(first.Email, await it.TextAsync(Person), StringComparison.Ordinal);
        await it.HoldsAsync("#find-person", "");
        await it.HidesAsync("#find-person-form .error");
        Assert.DoesNotContain(it.Asked, path => path.Contains("example.com", StringComparison.Ordinal)); // addresses stay out of every URL

        await it.At($"{Person} button", "Close").ClickAsync();
        await it.ReadsAsync(Person, "");
        await it.RefreshAsync();
        await it.ReadsAsync(Person, "");
        await it.LoseNextAnswerAsync($"/v1/review/wallets/people/{first.WalletId}");
        await it.At(show).ClickAsync();
        await it.ReadsAsync("#person-error", "The gateway could not be reached. Try again.");
        await it.At(show).ClickAsync();
        await it.SaysAsync(Person, first.Email);
        await it.HidesAsync("#person-error");
        await it.LoseNextAnswerAsync($"/v1/review/wallets/people/{first.WalletId}");
        await it.At(show).ClickAsync();
        await it.ShowsAsync("#person-error");
        await it.FindPersonAsync(first.Email);
        await it.HidesAsync("#person-error");
    });

    [Fact]
    public Task WhoeverIsChosenOrFound_IsSeenAtOnce_AlsoInASmallWindow() => VisitAsync(async it =>
    {
        using var mei = await SignUpAsync("TEST20131");
        await it.Page.SetViewportSizeAsync(1280, 120); // room for little more than the button that was pressed
        await it.RefreshAsync();

        await it.At($"{Waiting} button[aria-label='Show {mei.Email}']").ClickAsync();
        await it.IsInSightAsync($"{Person} .account-title");
        await it.At($"{Person} button", "Close").ClickAsync();
        await it.FindPersonAsync(mei.Email);
        await it.IsInSightAsync($"{Person} .account-title");
    });

    [Fact]
    public Task NothingOfThePeople_StaysOnThePage_OnceStaffSignOut() => VisitAsync(async it =>
    {
        using var mei = await SignUpAsync("TEST20121");
        await it.RefreshAsync();
        await it.LookForPersonAsync("nobody@example.com");
        await it.ShowsAsync("#find-person-form .error");
        await it.At($"{Waiting} button[aria-label='Show {mei.Email}']").ClickAsync();
        await it.SaysAsync(Person, mei.Email);

        await it.At("#sign-out").ClickAsync();
        await it.ShowsAsync("#sign-in");

        var page = await it.Page.ContentAsync();
        Assert.All([mei.Email, "Testperson", "XXXX0121", mei.ShortId], kept => Assert.DoesNotContain(kept, page, StringComparison.Ordinal));
        await it.SignInAsync();
        await it.RefreshAsync();
        await it.HoldsAsync("#find-person", "");
        await it.HidesAsync("#find-person-form .error");
        await it.ReadsAsync(Person, "");
    });

    [Fact]
    public Task WhenNobodyIsThere_ThePageSaysSo() => VisitAsync(async it =>
    {
        using var mei = await SignUpAsync();
        await it.ChangeNextAnswerAsync("/v1/review/wallets/people", people => people["waiting"] = new JsonArray());
        await it.RefreshAsync();
        await it.ReadsAsync(Waiting, "Nobody is waiting.");
        await it.At("#people > details > summary").ClickAsync();
        await it.SaysAsync(Latest, mei.Email);
        await it.ReadsAsync("#count-people", "0"); // it counts who waits for staff, not everybody

        await it.ChangeNextAnswerAsync("/v1/review/wallets/people", people => (people["waiting"], people["latest"]) = (new JsonArray(), new JsonArray()));
        await it.RefreshAsync();
        await it.ReadsAsync(Latest, "Nobody has signed up yet.");
        await it.ReadsAsync("#count-people", "0");
    });

    /// <summary>How the page writes a day in India, so many days from now.</summary>
    private string Day(int fromNow = 0) => DaysInIndia.Of(chrome.Time.GetUtcNow()).AddDays(fromNow).ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>The history of whoever is shown has these lines, and no others.</summary>
    private async Task HistoryIsAsync(ReviewerVisit it, params string[] lines)
    {
        await it.At($"{Person} summary", "History").ClickAsync();
        var rows = await it.TextsAsync($"{Person} tbody tr");
        Assert.Equal(lines.Length, rows.Count);
        Assert.All(lines.Zip(rows), pair => Assert.StartsWith($"{pair.First} {Day()}, ", pair.Second, StringComparison.Ordinal));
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

    /// <summary>Somebody new who signs up in the app and, if a passport is given, sends it with a visa.</summary>
    private async Task<Somebody> SignUpAsync(string? passport = null, string visa = "VISA00030")
    {
        var email = WalletFlows.NewEmail();
        var signedIn = await chrome.Host.SignUpForAWalletAsync(email);
        var person = new Somebody(chrome, email, signedIn.Wallet.WalletId, chrome.Host.ClientWith(signedIn.Token));
        if (passport is not null)
        {
            await WalletFlows.SendPapersAsync(person.App, passport, visa);
        }

        return person;
    }

    /// <summary>Somebody with a wallet, and the app they are signed in to it with.</summary>
    private sealed record Somebody(GatewayInChrome Gateway, string Email, Guid WalletId, HttpClient App) : IDisposable
    {
        /// <summary>How staff and alerts name the wallet.</summary>
        public string ShortId => WalletId.ToString("N")[..8].ToUpperInvariant();

        public async Task<Somebody> SignInAgainAsync() =>
            this with { App = Gateway.Host.ClientWith((await Gateway.Host.SignInToTheWalletAsync(Email)).Token) };

        /// <summary>They are not told what adding money costs, which is where that begins.</summary>
        public async Task CannotAddMoneyAsync()
        {
            using var answer = await App.PostAsJsonAsync(WalletFlows.At(WalletFlows.TopUps), new { amount = "500.00", currency = "GBP" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.StatusCode);
        }

        public Task FreezeAsync() => DoAsync("/v1/wallet/freeze");

        public Task UnfreezeAsync() => DoAsync("/v1/wallet/unfreeze");

        public void Dispose() => App.Dispose();

        private async Task DoAsync(string path)
        {
            using var answer = await App.PostAsync(WalletFlows.At(path), content: null);
            answer.EnsureSuccessStatusCode();
        }
    }
}
