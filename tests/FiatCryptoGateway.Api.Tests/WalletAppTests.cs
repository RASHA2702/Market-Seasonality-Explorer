using System.Net;
using System.Net.Http.Headers;
using FiatCryptoGateway.Api.Pages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A gateway that has the wallet's app for browsers. The files stand in for the app, which Flutter builds.</summary>
public sealed class GatewayWithWalletApp : IDisposable
{
    public const string FirstPage = "<!DOCTYPE html><head><base href=\"/wallet/\"></head>";

    private readonly GatewayApiFactory _factory = new();
    private readonly DirectoryInfo _place = Directory.CreateTempSubdirectory("wallet-app-test-");

    public GatewayWithWalletApp()
    {
        Folder = Path.Combine(_place.FullName, "web");
        Write("index.html", FirstPage);
        foreach (var name in new[]
        {
            "opening.css", "flutter_bootstrap.js", "main.dart.mjs", "main.dart.wasm", "manifest.json", "favicon.png", "assets/NOTICES", "assets/AssetManifest.bin",
            "assets/fonts/AnekLatin.ttf", "assets/fonts/MaterialIcons-Regular.otf", "assets/fonts/OFL.txt", "assets/shaders/stretch_effect.frag",
            "main.dart.js.symbols", "flutter.js.map", ".last_build_id", ".hidden.json", "notes", "page.htm", "NOTICES.exe", "../outside.json",
            "default.html", // a first page by its name for many servers, but not this app's
        })
        {
            Write(name, name);
        }

        Host = _factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Wallet:AppFolder", Folder));
    }

    public string Folder { get; }

    public WebApplicationFactory<Program> Host { get; }

    public void Write(string name, string content)
    {
        var path = Path.Combine(Folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        Host.Dispose();
        _factory.Dispose();
        _place.Delete(recursive: true);
    }
}

/// <summary>The wallet's app for browsers, as the gateway gives it out.</summary>
public sealed class WalletAppTests(GatewayWithWalletApp gateway) : IClassFixture<GatewayWithWalletApp>
{
    [Theory]
    [InlineData("opening.css", "text/css; charset=utf-8")]
    [InlineData("flutter_bootstrap.js", "text/javascript; charset=utf-8")]
    [InlineData("main.dart.mjs", "text/javascript; charset=utf-8")]
    [InlineData("main.dart.wasm", "application/wasm")]                      // a browser compiles it while it arrives only if it is called so
    [InlineData("manifest.json", "application/json")]
    [InlineData("favicon.png", "image/png")]
    [InlineData("assets/NOTICES", "text/plain; charset=utf-8")]
    [InlineData("assets/AssetManifest.bin", "application/octet-stream")]
    [InlineData("assets/fonts/AnekLatin.ttf", "font/ttf")]
    [InlineData("assets/fonts/MaterialIcons-Regular.otf", "font/otf")]
    [InlineData("assets/fonts/OFL.txt", "text/plain; charset=utf-8")]
    [InlineData("assets/shaders/stretch_effect.frag", "application/octet-stream")]
    public async Task EveryFileOfTheApp_IsGivenToAnybody_AsWhatItIs(string name, string type)
    {
        using var browser = Browser();

        using var response = await browser.GetAsync(At($"/wallet/{name}"));

        Assert.Equal((HttpStatusCode.OK, type), (response.StatusCode, response.Content.Headers.ContentType!.ToString()));
        Assert.Equal(name, await response.Content.ReadAsStringAsync());
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
    }

    [Fact]
    public async Task TheApp_OpensAtItsAddress_AndMayUseNothingButTheGateway()
    {
        using var browser = Browser();
        using var without = await browser.GetAsync(At("/wallet?a=b"));
        Assert.Equal((HttpStatusCode.MovedPermanently, "http://localhost/wallet/?a=b"), (without.StatusCode, without.Headers.Location!.ToString()));

        using var response = await browser.GetAsync(At("/wallet/"));

        Assert.Equal((HttpStatusCode.OK, "text/html; charset=utf-8"), (response.StatusCode, response.Content.Headers.ContentType!.ToString()));
        Assert.Equal(GatewayWithWalletApp.FirstPage, await response.Content.ReadAsStringAsync());
        Assert.Equal(
            [
                "base-uri 'self'", "connect-src 'self'", "default-src 'none'", "form-action 'none'", "frame-ancestors 'none'", "img-src 'self'",
                "manifest-src 'self'", "script-src 'self' 'wasm-unsafe-eval'", "style-src 'self' 'unsafe-inline'",
            ],
            Header(response, "Content-Security-Policy").Split("; ").Order(StringComparer.Ordinal));
        Assert.Equal(
            ("DENY", "no-referrer", "same-origin", "noindex, nofollow"),
            (Header(response, "X-Frame-Options"), Header(response, "Referrer-Policy"), Header(response, "Cross-Origin-Opener-Policy"), Header(response, "X-Robots-Tag")));
    }

    [Fact]
    public async Task AFileThatIsStillTheSame_IsNotSentAgain()
    {
        using var browser = Browser();
        gateway.Write("version.json", "1");
        using var first = await browser.GetAsync(At("/wallet/version.json"));
        Assert.True(first.Headers.CacheControl!.NoCache);
        Assert.False(first.Headers.CacheControl.NoStore);

        using var same = await AgainAsync(browser, first.Headers.ETag!);
        Assert.Equal((HttpStatusCode.NotModified, ""), (same.StatusCode, await same.Content.ReadAsStringAsync()));
        Assert.Equal((first.Headers.ETag, "no-cache"), (same.Headers.ETag, same.Headers.CacheControl!.ToString()));

        gateway.Write("version.json", "the next one");
        using var changed = await AgainAsync(browser, first.Headers.ETag!);
        Assert.Equal((HttpStatusCode.OK, "the next one"), (changed.StatusCode, await changed.Content.ReadAsStringAsync()));

        static Task<HttpResponseMessage> AgainAsync(HttpClient browser, EntityTagHeaderValue had) =>
            browser.SendAsync(new HttpRequestMessage(HttpMethod.Get, At("/wallet/version.json")) { Headers = { IfNoneMatch = { had } } });
    }

    [Theory]
    [InlineData("/wallet/main.dart.js.symbols")]
    [InlineData("/wallet/flutter.js.map")]
    [InlineData("/wallet/.last_build_id")]
    [InlineData("/wallet/.hidden.json")]
    [InlineData("/wallet/notes")]
    [InlineData("/wallet/page.htm")]
    [InlineData("/wallet/NOTICES.exe")]
    [InlineData("/wallet/assets")]
    [InlineData("/wallet/assets/")]
    [InlineData("/wallet/nothing.js")]
    [InlineData("/walletapp/index.html")]
    [InlineData("/wallet/../outside.json")]
    [InlineData("/wallet/assets/../../outside.json")]
    [InlineData(@"/wallet/..\outside.json")]
    [InlineData("/wallet//../outside.json")]
    public async Task NoOtherFile_IsGivenToAnybody(string path)
    {
        // Straight to the gateway: a browser would tidy up some of these paths before it asks.
        var answer = await gateway.Host.Server.SendAsync(request => (request.Request.Method, request.Request.Path) = ("GET", path));

        Assert.Equal(404, answer.Response.StatusCode);
    }

    [Fact]
    public async Task TheApp_CanOnlyBeRead()
    {
        using var browser = Browser();
        using var head = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Head, At("/wallet/")));
        Assert.Equal((HttpStatusCode.OK, GatewayWithWalletApp.FirstPage.Length), (head.StatusCode, head.Content.Headers.ContentLength!.Value));
        Assert.Empty(await head.Content.ReadAsStringAsync());

        using var post = await browser.PostAsync(At("/wallet/"), content: null);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task WithoutTheApp_ThereIsNothingAtItsAddress_AndTheGatewayWorks()
    {
        using var factory = new GatewayApiFactory();
        using var browser = factory.CreateClient();

        using var app = await browser.GetAsync(At("/wallet/"));
        using var wallet = await browser.GetAsync(At("/v1/wallet"));

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.Unauthorized), (app.StatusCode, wallet.StatusCode)); // which asks who it is for
    }

    [Fact]
    public void AFolderWithoutTheApp_OrWithOneBuiltForAnotherAddress_StopsStartup()
    {
        var folder = Path.Combine(gateway.Folder, "assets");
        Assert.Contains($"there is no app for browsers in {folder}", Refusal(folder), StringComparison.Ordinal);
        Assert.Contains($"there is no app for browsers in {Path.GetFullPath("no-such-folder")}", Refusal("no-such-folder"), StringComparison.Ordinal);

        gateway.Write("assets/shaders/index.html", GatewayWithWalletApp.FirstPage.Replace("/wallet/", "/", StringComparison.Ordinal));
        Assert.Contains("Build it with --base-href /wallet/", Refusal(Path.Combine(folder, "shaders")), StringComparison.Ordinal);

        var options = new WalletAppOptions { AppFolder = gateway.Folder };
        Assert.True(new WalletAppOptionsValidator().Validate(null, options).Succeeded);

        static string Refusal(string folder)
        {
            var refused = new WalletAppOptionsValidator().Validate(null, new WalletAppOptions { AppFolder = folder });
            Assert.StartsWith("Gateway:Wallet:AppFolder: ", refused.FailureMessage, StringComparison.Ordinal);
            return refused.FailureMessage!;
        }
    }

    private static Uri At(string path) => new(path, UriKind.Relative);

    private static string Header(HttpResponseMessage response, string name) => response.Headers.GetValues(name).Single();

    private HttpClient Browser() => gateway.Host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
}
