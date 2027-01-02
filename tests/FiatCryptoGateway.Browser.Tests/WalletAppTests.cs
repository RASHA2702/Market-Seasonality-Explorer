using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Tests;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>
/// The wallet's app in a browser that got it from the gateway. What the app shows and does is up to its own tests, in <c>app/test</c>. These see
/// that it runs under the gateway's rules for its pages, and that the app and the gateway understand each other.
/// </summary>
public sealed class WalletAppTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    // Cards to try, as SandboxTestInstruments has them.
    private const string FromTheUnitedStates = "4000008400000001";
    private const string FromGermanyWithACode = "4000002760003184";
    private const string FromTheUnitedKingdomWithTooLittleMoney = "4000008260003178";

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // as on a phone that is a few years old: the app is then made of other files
    public Task AVisitor_SignsUp_IsApproved_AddsMoneyWithACard_PaysAShop_AndSendsBackWhatIsLeft(bool webAssembly) => VisitAsync(webAssembly, async it =>
    {
        var email = WalletFlows.NewEmail();
        await it.PressAsync("Sign up");
        await it.EnterAsync(email);
        await it.PressAsync("Open my wallet");
        await it.PressAsync("Enter passport and visa");
        await it.PressAsync("Make both up for me");
        await it.PressAsync("Send both numbers");
        await it.ReadsAsync("Show both to our staff when you arrive in India.");
        await chrome.Host.DecideAsync((await it.WalletAsync()).WalletId, "approve");
        await it.PressAsync("Check again");

        await it.SeeWhatItCostsAsync("5000");
        await it.ReadsAsync("That is all we charge.");
        await it.PayByCardAsync(FromGermanyWithACode, "USD 61.01");
        await it.TypeAtTheCursorAsync("Code from your bank", "123456");
        await it.PressAsync("Confirm");
        await it.PressAsync("Pay a test shop");
        await Expect(it.At("form")).ToHaveCountAsync(0); // the browser keeps the code no longer than it is needed
        await it.PressAsync("Pay ₹20.00");
        await it.ReadsAsync("₹4,980.00");
        await it.ReadsAsync($"You are signed in as {email}.");
        await it.HasAsync("4980.00", "20.00", "5000.00");

        await it.PressAsync("Send back what is left");
        await it.ReadsAsync("USD 58.18");
        await it.PressAsync("Send ₹4,980.00 back");
        await it.ReadsAsync("Back to Visa ending in 3184");
        await it.HasAsync("0.00", "4980.00", "20.00", "5000.00");
        Assert.Equal(webAssembly, it.Files.Contains("/wallet/main.dart.wasm"));
        Assert.Equal(!webAssembly, it.Files.Contains("/wallet/main.dart.js"));
    });

    [Fact]
    public Task WhenAnswersGetLost_TheSameIsAskedAgain_AndMoneyMovesOnce() => VisitAsync(webAssembly: true, async it =>
    {
        await it.SignInAsync(await ApprovedAsync());
        await it.SeeWhatItCostsAsync("5000");
        await it.LoseNextAnswerAsync("/v1/wallet/top-ups/");
        await it.PayByCardAsync(FromTheUnitedStates, "USD 61.01");
        await it.ReadsAsync("it cannot be charged twice");
        await it.PressAsync("Try again");
        await it.PressAsync("Pay a test shop");
        await it.LoseNextAnswerAsync("/v1/sandbox/wallet/payments");
        await it.PressAsync("Pay ₹20.00");
        await it.PressAsync("Try again");
        await it.ReadsAsync("₹4,980.00");
        await it.PressAsync("Send back what is left");
        await it.LoseNextAnswerAsync("/v1/wallet/send-backs/");
        await it.PressAsync("Send ₹4,980.00 back");
        await it.ReadsAsync("it cannot be sent twice");
        await it.PressAsync("Try again");
        await it.ReadsAsync("Back to Visa ending in 0001");

        await it.HasAsync("0.00", "4980.00", "20.00", "5000.00");
        Assert.Equal(
            [2, 2, 2],
            new[] { "/card", "/payments", "/confirm" }.Select(end => it.Asked.Count(asked => asked.EndsWith(end, StringComparison.Ordinal))));
    });

    [Fact]
    public Task WhenTheBankSaysNo_TheAppSaysWhy_AndAnotherCardPays() => VisitAsync(webAssembly: true, async it =>
    {
        await it.SignInAsync(await ApprovedAsync());
        await it.SeeWhatItCostsAsync("5000", "British pounds");
        await it.PayByCardAsync(FromTheUnitedKingdomWithTooLittleMoney, "GBP 48.04");
        await it.TypeAsync("Code from your bank", "123456");
        await it.PressAsync("Confirm");
        await it.ReadsAsync("There is not enough money on this card. Nothing was taken from your card.");

        await it.PressAsync("Try another card");
        await it.PayByCardAsync(FromTheUnitedStates, "GBP 48.04");

        await it.ReadsAsync("Visa ending in 0001");
        await it.HasAsync("5000.00", "5000.00");
    });

    /// <summary>A browser remembers what is typed into a field, and offers it again, unless the field says that it should not.</summary>
    [Fact]
    public Task WhereACardIsEntered_NoBrowserOffersARealOne() => VisitAsync(webAssembly: true, async it =>
    {
        await it.SignInAsync(await ApprovedAsync());
        await it.SeeWhatItCostsAsync("5000");
        foreach (var field in new[] { "Card number", "Expiry date", "Security code" })
        {
            await it.TypeAsync(field, "1");
        }

        var offers = await it.Page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('input')].map((field) => field.autocomplete)");
        Assert.NotEmpty(offers);
        Assert.All(offers, offer => Assert.Equal("off", offer));
    });

    /// <summary>
    /// A browser has a mind of its own about where the keyboard goes when a button turns grey or goes away. The app must have the last word:
    /// whoever presses Enter once too often must not sign out, or freeze the wallet.
    /// </summary>
    [Fact]
    public Task WhoeverUsesTheKeyboard_NeverPressesAButtonTheyDidNotGoTo() => VisitAsync(webAssembly: true, async it =>
    {
        var email = await ApprovedAsync();
        await it.SignInAsync(email);
        await it.SeeWhatItCostsAsync("5000");
        await it.PayByCardAsync(FromTheUnitedStates, "USD 61.01");
        await it.ReadsAsync("₹5,000.00");

        await it.TabToAsync("Send back what is left");
        await it.Page.Keyboard.PressAsync("Enter");
        await it.ShowsAsync("Send ₹5,000.00 back");
        await it.TabToAsync("Send ₹5,000.00 back");
        await it.Page.Keyboard.PressAsync("Enter");
        await it.ReadsAsync("Sent ₹5,000.00 back.");
        await it.WaitAsync(600); // the button that led there is gone for good after a moment
        await it.Page.Keyboard.PressAsync("Enter");
        await it.Page.Keyboard.PressAsync("Enter");
        await it.WaitAsync(600);

        Assert.Equal("", await it.AtTheKeyboardAsync());
        await it.ShowsAsync("Add money");
        await it.ReadsAsync($"You are signed in as {email}.");
        await it.HasAsync("0.00", "5000.00", "5000.00");
    });

    [Fact]
    public Task WhoeverSignsOut_IsSignedOutAtTheGatewayToo() => VisitAsync(webAssembly: true, async it =>
    {
        await it.SignInAsync(await ApprovedAsync());
        await it.HasAsync("0.00");

        await it.PressAsync("Sign out");

        await it.ShowsAsync("Sign up");
        await it.HasNothingAsync();
    });

    [Fact]
    public Task AFrozenWallet_SignsEverybodyOut_AndOnlyWhoeverSignsInAgainUnfreezesIt() => VisitAsync(webAssembly: true, async it =>
    {
        var email = await ApprovedAsync();
        await it.SignInAsync(email);
        await it.PressAsync("Freeze this wallet");
        await it.PressAsync("Freeze it");
        await it.ReadsAsync("Your wallet is frozen");
        await it.HasNothingAsync();

        await it.SignInAsync(email);
        await it.ReadsAsync("You froze this wallet today. No money can go in or out.");
        Assert.NotNull((await it.WalletAsync()).Person.FrozenByYouAt);
        await it.PressAsync("Unfreeze it");
        await it.ShowsAsync("Add money");
        Assert.Null((await it.WalletAsync()).Person.FrozenByYouAt);

        // The phone is gone now, and this is somebody else's.
        await it.PressAsync("Sign out");
        await it.PressAsync("Freeze my wallet");
        await it.TypeAsync("Email address", email);
        await it.TypeAsync("Password", WalletFlows.Password);
        await it.PressAsync("Freeze my wallet");
        await it.ReadsAsync("Your wallet is frozen");
        Assert.NotNull((await chrome.Host.SignInToTheWalletAsync(email)).Wallet.Person.FrozenByYouAt);
    });

    [Fact]
    public Task WhoeverHasThePageReadOut_ComesAcrossNothingButTheApp() => VisitAsync(webAssembly: true, async it =>
    {
        await it.PressAsync("Sign in");
        await it.TypeAsync("Email address", "maya@example.com");
        await it.TypeAsync("Password", WalletFlows.Password);

        // The browser is told about each field once, by its name. Flutter has more of them on the page, for password managers.
        var readOut = await it.Page.Locator("body").AriaSnapshotAsync();
        Assert.Equal(["Email address", "Password"], Regex.Matches(readOut, "- textbox(?: \"([^\"]*)\")?").Select(field => field.Groups[1].Value));
        Assert.DoesNotContain("Submit", readOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Opening the app", readOut, StringComparison.Ordinal);
        var ways = await it.Page.EvaluateAsync<string[]>(
            "() => [...document.querySelectorAll('input')].filter((field) => field.tabIndex >= 0).map((field) => field.getAttribute('aria-label'))");
        Assert.Equal(["Email address", "Password"], ways);
    });

    [Fact]
    public Task TheApp_CanBePutOnTheHomeScreen() => VisitAsync(webAssembly: true, async it =>
    {
        await it.ShowsAsync("Sign up");
        var browser = await it.Page.Context.NewCDPSessionAsync(it.Page);

        // A browser reads there what the app is called and what its sign looks like. One without a window does so only when it is asked.
        var read = (await browser.SendAsync("Page.getAppManifest"))!.Value;

        Assert.Equal(new Uri(chrome.Address, "/wallet/manifest.json").ToString(), read.GetProperty("url").GetString());
        Assert.Empty(read.GetProperty("errors").EnumerateArray());
        using var app = JsonDocument.Parse(read.GetProperty("data").GetString()!);
        Assert.Equal("Test wallet", app.RootElement.GetProperty("short_name").GetString());
        using var gateway = new HttpClient { BaseAddress = new Uri(chrome.Address, "/wallet/") };
        foreach (var sign in app.RootElement.GetProperty("icons").EnumerateArray())
        {
            using var picture = await gateway.GetAsync(new Uri(sign.GetProperty("src").GetString()!, UriKind.Relative));
            Assert.Equal((HttpStatusCode.OK, "image/png"), (picture.StatusCode, picture.Content.Headers.ContentType!.ToString()));
        }
    });

    [Fact]
    public Task Staff_ReadThatTheWalletsAddUp_AndNothingThereLooksLikeAWarning() => VisitAsync(webAssembly: true, async it =>
    {
        await it.SignInAsync(await ApprovedAsync());
        await it.SeeWhatItCostsAsync("5000");
        await it.PayByCardAsync(FromTheUnitedStates, "USD 61.01");
        await it.ReadsAsync("Visa ending in 0001");

        await using var desk = await chrome.BrowserAsync(desk: true);
        var staff = new ReviewerVisit(chrome, await desk.NewPageAsync());
        await staff.CheckAsync(async () =>
        {
            await staff.OpenAsync();
            await staff.SignInAsync();

            await staff.ReadsAsync("#wallets-books-state", "Add up");
            await staff.SaysAsync("#hint-wallets-books", new Regex("^[0-9]+ wallets? holds? ₹"));
            var colours = await staff.Page.EvaluateAsync<string[]>(
                "() => ['#hint-wallets-books', '.tile .label'].map((part) => getComputedStyle(document.querySelector(part)).color)");
            Assert.Equal(colours[1], colours[0]);
        });
    });

    /// <summary>The address of somebody new, whose passport and visa were approved.</summary>
    private async Task<string> ApprovedAsync()
    {
        var email = WalletFlows.NewEmail();
        await chrome.Host.SignUpAndBeApprovedAsync(email);
        return email;
    }

    private async Task VisitAsync(bool webAssembly, Func<Visit, Task> look)
    {
        Assert.True(GatewayInChrome.WalletApp is not null, "These tests need the wallet's app for browsers. Build it first, as app/README.md says.");
        await using var browser = await chrome.BrowserAsync();
        if (!webAssembly)
        {
            await browser.AddInitScriptAsync("WebAssembly.validate = () => false;"); // this is how the app asks what the browser can do
        }

        var visit = new Visit(chrome, await browser.NewPageAsync());
        await visit.CheckAsync(async () =>
        {
            await visit.Page.GotoAsync(new Uri(chrome.Address, "/wallet/").ToString());
            await look(visit);
        });
    }

    /// <summary>The app open in a browser. It draws itself, and tells the browser what there is to read and to press.</summary>
    private sealed class Visit : Visitor
    {
        private readonly GatewayInChrome _gateway;
        private readonly ConcurrentQueue<string> _files = new();
        private string _token = "";

        public Visit(GatewayInChrome gateway, IPage page)
            : base(page)
        {
            _gateway = gateway;
            page.Request += (_, request) =>
            {
                _files.Enqueue(PathOf(request.Url));
                if (request.Headers.TryGetValue("authorization", out var value))
                {
                    _token = value["Bearer ".Length..];
                }
            };
        }

        /// <summary>Everything the browser has asked for so far.</summary>
        public IReadOnlyCollection<string> Files => [.. _files];

        /// <summary>Signs in with the code from the mail that the app shows.</summary>
        public async Task SignInAsync(string email)
        {
            await PressAsync("Sign in");
            await EnterAsync(email);
            await PressAsync("Sign in");
            await ReadsAsync($"You are signed in as {email}.");
        }

        /// <summary>Asks for a code with this address, and types the one that is in the mail.</summary>
        public async Task EnterAsync(string email)
        {
            await TypeAsync("Email address", email);
            await TypeAsync("Password", WalletFlows.Password);
            await PressAsync("Send me a code");
            await ReadsAsync($"We sent a mail to {email}.");
            var mail = await Page.GetByText(new Regex("Your code is [0-9]{6}")).First.InnerTextAsync();
            await TypeAsync("Code", Regex.Match(mail, "[0-9]{6}").Value);
        }

        /// <summary>Asks what it costs to add this with a card.</summary>
        public async Task SeeWhatItCostsAsync(string amount, string currency = "US dollars")
        {
            await PressAsync("Add money");
            await TypeAsync("Amount", amount);
            await Page.GetByRole(AriaRole.Radio, new() { Name = currency }).ClickAsync();
            await PressAsync("See what it costs");
        }

        /// <summary>Agrees to a price with this card.</summary>
        public async Task PayByCardAsync(string number, string price)
        {
            await TypeAsync("Card number", number);
            await TypeAsync("Expiry date", "1229");
            await TypeAsync("Security code", "123");
            await PressAsync($"Pay {price}");
        }

        public Task PressAsync(string button) => Page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).ClickAsync();

        /// <summary>
        /// Presses a field and types into it. A few milliseconds after the press the app takes the field over, and gives it its own letters.
        /// What is typed before that is lost. Nobody is that fast, but a test is.
        /// </summary>
        public async Task TypeAsync(string field, string text)
        {
            var box = Page.GetByRole(AriaRole.Textbox, new() { Name = field });
            await box.ClickAsync();
            await Expect(box).ToHaveAttributeAsync("style", new Regex("font:"));
            await box.FillAsync(text);
        }

        /// <summary>
        /// Types into the field that the app has put the cursor into. It has to stay there, also once the page before is gone for good, which
        /// is after a moment. Otherwise a phone puts its keyboard away again, and what is typed goes nowhere.
        /// </summary>
        public async Task TypeAtTheCursorAsync(string field, string text)
        {
            var box = Page.GetByRole(AriaRole.Textbox, new() { Name = field });
            await box.WaitForAsync();
            await WaitAsync(600);
            await Expect(box).ToBeFocusedAsync();
            await Page.Keyboard.TypeAsync(text);
        }

        /// <summary>Goes to a button with the Tab key.</summary>
        public async Task TabToAsync(string button)
        {
            var way = new List<string>();
            while (way.LastOrDefault() != button)
            {
                Assert.True(way.Count < 30, $"Never came to “{button}”, but to {string.Join(", ", way)}.");
                await Page.Keyboard.PressAsync("Tab");
                await WaitAsync(100);
                way.Add(await AtTheKeyboardAsync());
            }
        }

        /// <summary>What is written on the button that Enter would press. Nothing if it would press none.</summary>
        public Task<string> AtTheKeyboardAsync() =>
            Page.EvaluateAsync<string>("() => { const at = document.activeElement; return at?.getAttribute('role') === 'button' ? at.innerText.trim() : ''; }");

        public new Task ShowsAsync(string button) => Expect(Page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true })).ToBeVisibleAsync();

        /// <summary>Waits until this can be read somewhere.</summary>
        public Task ReadsAsync(string words) => Expect(Page.GetByText(words).First).ToBeVisibleAsync();

        /// <summary>The wallet as the gateway has it.</summary>
        public async Task<WalletResponse> WalletAsync()
        {
            using var gateway = Client();
            return (await gateway.GetFromJsonAsync<WalletResponse>("/v1/wallet"))!;
        }

        /// <summary>The gateway has this much in the wallet, after movements of these amounts, the latest first.</summary>
        public async Task HasAsync(string balance, params string[] movements)
        {
            using var gateway = Client();
            Assert.Equal(balance, (await WalletAsync()).Balances.Single().Amount);
            Assert.Equal(movements, (await gateway.GetFromJsonAsync<WalletMovementsResponse>("/v1/wallet/movements"))!.Movements.Select(movement => movement.Amount));
        }

        /// <summary>What opened the wallet opens nothing any more.</summary>
        public async Task HasNothingAsync()
        {
            using var gateway = Client();
            await UntilAsync(async () => (await gateway.GetAsync(new Uri("/v1/wallet", UriKind.Relative))).StatusCode == HttpStatusCode.Unauthorized);
        }

        private HttpClient Client()
        {
            var client = new HttpClient { BaseAddress = _gateway.Address };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            return client;
        }
    }
}
