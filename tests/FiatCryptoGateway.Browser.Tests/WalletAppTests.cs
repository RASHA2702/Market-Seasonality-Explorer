using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>
/// The wallet's app in a browser that got it from the gateway. What the app shows and does is up to its own tests, in <c>app/test</c>. These see
/// that it runs under the gateway's rules for its pages, and that the app and the gateway understand each other.
/// </summary>
public sealed class WalletAppTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // as on a phone that is a few years old: the app is then made of other files
    public Task AVisitor_AddsTestMoney_AndPaysAShop(bool webAssembly) => VisitAsync(webAssembly, async it =>
    {
        await it.PressAsync("Open a test wallet");
        await it.PressAsync("Add test money");
        await it.TypeAsync("Amount", "1,50,000");
        await it.PressAsync("Add ₹1,50,000.00");
        await it.PressAsync("Pay a test shop");
        await it.PressAsync("Pay ₹20.00");

        await it.ReadsAsync("₹1,49,980.00");
        await it.HasAsync("149980.00", "20.00", "150000.00");
        Assert.Equal(webAssembly, it.Files.Contains("/wallet/main.dart.wasm"));
        Assert.Equal(!webAssembly, it.Files.Contains("/wallet/main.dart.js"));
    });

    [Fact]
    public Task APaymentWhoseAnswerGotLost_IsMadeOnce() => VisitAsync(webAssembly: true, async it =>
    {
        await it.PressAsync("Open a test wallet");
        await it.PressAsync("Add test money");
        await it.TypeAsync("Amount", "500");
        await it.PressAsync("Add ₹500.00");
        await it.PressAsync("Pay a test shop");
        await it.LoseNextAnswerAsync("/v1/sandbox/wallet/payments");
        await it.PressAsync("Pay ₹20.00");

        await it.PressAsync("Try again");

        await it.ReadsAsync("₹480.00");
        await it.HasAsync("480.00", "20.00", "500.00");
        Assert.Equal(2, it.Asked.Count(asked => asked == "POST /v1/sandbox/wallet/payments"));
    });

    [Fact]
    public Task AWalletThatIsClosed_OpensNoMore() => VisitAsync(webAssembly: true, async it =>
    {
        await it.PressAsync("Open a test wallet");
        await it.PressAsync("Add test money");
        await it.TypeAsync("Amount", "500");
        await it.PressAsync("Add ₹500.00");
        await it.ReadsAsync("₹500.00");
        await it.HasAsync("500.00", "500.00");
        await it.PressAsync("Close this test wallet");
        await it.PressAsync("Close wallet");

        await it.ShowsAsync("Open a test wallet");
        await it.HasNothingAsync();
    });

    [Fact]
    public Task TheApp_CanBePutOnTheHomeScreen() => VisitAsync(webAssembly: true, async it =>
    {
        await it.ShowsAsync("Open a test wallet");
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
        await it.PressAsync("Open a test wallet");
        await it.PressAsync("Add test money");
        await it.TypeAsync("Amount", "500");
        await it.PressAsync("Add ₹500.00");
        await it.ReadsAsync("₹500.00");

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

        public Task PressAsync(string button) => Page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).ClickAsync();

        public Task TypeAsync(string field, string text) => Page.GetByRole(AriaRole.Textbox, new() { Name = field }).FillAsync(text);

        public new Task ShowsAsync(string button) => Expect(Page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true })).ToBeVisibleAsync();

        /// <summary>Waits until this can be read somewhere.</summary>
        public Task ReadsAsync(string words) => Expect(Page.GetByText(words).First).ToBeVisibleAsync();

        /// <summary>The gateway has this much in the wallet, after movements of these amounts, the latest first.</summary>
        public async Task HasAsync(string balance, params string[] movements)
        {
            using var gateway = Client();
            Assert.Equal(balance, (await gateway.GetFromJsonAsync<WalletResponse>("/v1/wallet"))!.Balances.Single().Amount);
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
