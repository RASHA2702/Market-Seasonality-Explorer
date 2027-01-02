using System.Net;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Application.Checkout;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>
/// One gateway for a whole class of tests, served on a port of this computer, and Chrome to look at its pages with. Each test has merchants of
/// its own. Every browser's clock starts with the gateway's, which stands still until a test moves it on.
/// </summary>
public sealed class GatewayInChrome : IAsyncLifetime, IDisposable
{
    /// <summary>Where to find Chrome, Chromium or Edge, if not the Chrome that is installed on this computer.</summary>
    public const string PathSetting = "GATEWAY_TEST_BROWSER";

    /// <summary>How long a test waits for the page before it gives up. Only a test that fails takes that long.</summary>
    public const int PatienceMs = 15_000;

    private readonly GatewayOfMerchants _gateway = new();
    private IPlaywright? _playwright;
    private IBrowser? _chrome;

    static GatewayInChrome() => Assertions.SetDefaultExpectTimeout(PatienceMs);

    public GatewayInChrome() => Host = _gateway.Host.WithWebHostBuilder(builder => builder
        .UseSetting("Gateway:Wallet:AppFolder", WalletApp ?? "")
        // Everybody in these tests has the same network address.
        .UseSetting("Gateway:Wallet:SignIn:SignInAttemptsPerMinute", "1000")
        .UseSetting("Gateway:Wallet:SandboxRequestsPerMinute", "1000")
        .UseSetting("Gateway:Review:SignInAttemptsPerMinute", "1000")
        .ConfigureTestServices(services => services.InterceptTheCardNetwork()));

    /// <summary>Where the wallet's app for browsers was built in this copy of the project, if it was.</summary>
    public static string? WalletApp { get; } = FindWalletApp();

    public WebApplicationFactory<Program> Host { get; }

    public ManualTimeProvider Time => _gateway.Time;

    public Uri Address => Host.ClientOptions.BaseAddress;

    public async Task InitializeAsync()
    {
        Host.UseKestrel(server => server.Listen(IPAddress.Loopback, 0));
        Host.StartServer();
        // The gateway's links lead to it. The port is only known now that it is served.
        Host.Services.GetRequiredService<IOptions<CheckoutOptions>>().Value.BaseUrl = Address;
        _playwright = await Playwright.CreateAsync();
        _chrome = await StartAsync(_playwright);
    }

    public async Task DisposeAsync()
    {
        if (_chrome is not null)
        {
            await _chrome.DisposeAsync();
        }

        _playwright?.Dispose();
    }

    public void Dispose() => _gateway.Dispose();

    /// <summary>Lets <paramref name="look"/> look at the page of a new merchant that may take payments and has a wallet, signed in on a phone.</summary>
    internal async Task VisitAsync(Func<MerchantVisit, Task> look)
    {
        var merchant = await KeptMerchants.ActiveAsync(Host);
        using (var server = merchant.Client(Host))
        {
            await ApiFlows.PostAsync<Api.Contracts.SettlementWalletResponse>(server, "/v1/settlement/wallets", new { network = "ethereum", address = merchant.Wallet });
        }

        await VisitAsync(merchant, look);
    }

    /// <summary>Lets <paramref name="look"/> look at the merchant's page: signed in or, without <paramref name="setUp"/>, as the link from staff opens it.</summary>
    internal async Task VisitAsync(KeptMerchant merchant, Func<MerchantVisit, Task> look, bool setUp = true)
    {
        await using var browser = await BrowserAsync();
        using var visit = new MerchantVisit(this, merchant, await browser.NewPageAsync());
        await visit.CheckAsync(async () =>
        {
            await visit.OpenAsync(await KeptMerchantSignIns.InvitedAsync(Host, merchant));
            if (setUp)
            {
                await visit.SetUpAsync();
            }

            await look(visit);
        });
    }

    /// <summary>Somebody's own browser, on a phone or on a desk.</summary>
    internal async Task<IBrowserContext> BrowserAsync(bool desk = false)
    {
        var device = desk ? new() { ViewportSize = new() { Width = 1280, Height = 860 } } : new BrowserNewContextOptions(_playwright!.Devices["iPhone 13"]);
        device.Permissions = ["clipboard-read", "clipboard-write"];
        var browser = await _chrome!.NewContextAsync(device);
        browser.SetDefaultTimeout(PatienceMs);
        await browser.Clock.InstallAsync(new() { TimeDate = Time.GetUtcNow().UtcDateTime });
        return browser;
    }

    private static string? FindWalletApp()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var app = Path.Combine(folder.FullName, "app", "build", "web");
            if (File.Exists(Path.Combine(app, "index.html")))
            {
                return app;
            }
        }

        return null;
    }

    private static async Task<IBrowser> StartAsync(IPlaywright playwright)
    {
        var path = Environment.GetEnvironmentVariable(PathSetting);
        try
        {
            return await playwright.Chromium.LaunchAsync(string.IsNullOrEmpty(path) ? new() { Channel = "chrome" } : new() { ExecutablePath = path });
        }
        catch (PlaywrightException failure)
        {
            throw new InvalidOperationException(
                "These tests look at the gateway's pages in Chrome, and it could not be started. Install Google Chrome, or set "
                    + $"{PathSetting} to the path of another Chrome, Chromium or Edge.", failure);
        }
    }
}
