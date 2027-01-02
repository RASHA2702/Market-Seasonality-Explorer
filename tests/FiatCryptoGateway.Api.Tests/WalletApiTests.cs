using System.Net;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>One gateway for the tests of a class, which may sign up and move money as often as they like.</summary>
public sealed class GatewayOfWallets : IDisposable
{
    private readonly GatewayApiFactory _factory = new();

    public GatewayOfWallets() => Host = With();

    public WebApplicationFactory<Program> Host { get; }

    public ManualTimeProvider Time => _factory.Time;

    /// <summary>Another gateway, without a wallet in it.</summary>
    public WebApplicationFactory<Program> With(
        string testRequestsPerMinute = "1000", string signInsPerMinute = "1000", Action<IServiceCollection>? services = null) =>
        _factory.WithWebHostBuilder(builder => builder
            .UseSetting("Gateway:Wallet:SandboxRequestsPerMinute", testRequestsPerMinute)
            .UseSetting("Gateway:Wallet:SignIn:SignInAttemptsPerMinute", signInsPerMinute)
            .ConfigureTestServices(services ?? (_ => { })));

    public void Dispose()
    {
        Host.Dispose();
        _factory.Dispose();
    }
}

/// <summary>The wallet of somebody who was approved, over HTTP, as the app uses it.</summary>
public sealed class WalletApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string Wallet = "/v1/wallet";
    private const string Movements = "/v1/wallet/movements";
    private const string Session = "/v1/wallet/session";
    private const string Payments = "/v1/sandbox/wallet/payments";

    [Fact]
    public async Task AWallet_ShowsWhatIsInIt_ToItsOwnPersonOnly()
    {
        using var app = await OpenAsync();
        using var another = await OpenAsync();
        await AddAsync(another, "500.00");

        using var reading = await app.GetAsync(At(Wallet));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (reading.StatusCode, reading.Headers.CacheControl!.ToString()));
        var wallet = (await reading.Content.ReadFromJsonAsync<WalletResponse>())!;
        Assert.Equal(Inr("200000.00"), wallet.MostItMayHold);
        Assert.Equal([Inr("0.00")], wallet.Balances);
        Assert.Empty((await MovementsAsync(app)).Movements);
        Assert.Equal([Inr("500.00")], (await WalletAsync(another)).Balances);
    }

    [Fact]
    public async Task MoneyIsAddedAndSpent_AndTheStatementSaysSo_TheLatestFirst()
    {
        using var app = await OpenAsync();
        var start = gateway.Time.GetUtcNow();

        var added = await AddAsync(app, "15000.00");
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        var paid = await PayAsync(app, "  Asha’s Tea  ", "480.5");

        Assert.Equal(new WalletMovementResponse(added.MovementId, 1, "MoneyAdded", "INR", "15000.00", "15000.00", "Visa ····0000", start), added);
        Assert.Equal(
            new WalletMovementResponse(paid.MovementId, 2, "Payment", "INR", "480.50", "14519.50", "Asha’s Tea", start.AddMinutes(1)), paid);
        Assert.Equal([Inr("14519.50")], (await WalletAsync(app)).Balances);
        var statement = await MovementsAsync(app);
        Assert.Equal([paid, added], statement.Movements);
        Assert.Null(statement.Next);

        await PayAsync(app, "Asha's Tea", "1");
        var first = await MovementsAsync(app, "?limit=2");
        Assert.Equal([3, 2], first.Movements.Select(movement => movement.Number));
        var rest = await MovementsAsync(app, $"?limit=2&before={first.Next}");
        Assert.Equal([added], rest.Movements);
        Assert.Null(rest.Next);

        // What the app shows is what the books say.
        var books = await gateway.Host.Services.GetRequiredService<ILedgerStore>().ListAsync(added.MovementId, CancellationToken.None);
        Assert.Equal("WALLET_MONEY_ADDED", Assert.Single(books).Kind);
    }

    [Fact]
    public async Task ARequestThatComesAgain_MovesNothing_AndIsAnsweredWithWhatWasDone()
    {
        using var app = await OpenAsync();
        await AddAsync(app, "1000.00");

        using var first = await SendAsync(app, Payments, new { shop = "Asha's Tea", amount = "300.00" }, "key-1");
        await PayAsync(app, "Ravi's Books", "200.00");
        using var again = await SendAsync(app, Payments, new { amount = 300, shop = "Asha's Tea" }, "key-1"); // the same request, written differently

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first.StatusCode, again.StatusCode));
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", again.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadFromJsonAsync<WalletMovementResponse>(), await again.Content.ReadFromJsonAsync<WalletMovementResponse>());
        Assert.Equal([Inr("500.00")], (await WalletAsync(app)).Balances);

        foreach (var other in new[] { new { shop = "Asha's Tea", amount = "300.01" }, new { shop = "Asha's Coffee", amount = "300.00" } })
        {
            await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED", SendAsync(app, Payments, other, "key-1"));
        }

        using var another = await OpenAsync(); // another person's key is another key
        await AddAsync(another, "500.00");
        Assert.Equal("200.00", (await PayAsync(another, "Asha's Tea", "300.00", "key-1")).BalanceAfter);
    }

    [Fact]
    public async Task ARefusedRequest_CanBeMadeAgain_WhenItIsAllRight()
    {
        using var app = await OpenAsync();
        await AssertRefusedAsync(
            HttpStatusCode.UnprocessableEntity, "NOT_ENOUGH_MONEY", SendAsync(app, Payments, new { shop = "Asha's Tea", amount = "500.00" }, "key-1"));

        await AddAsync(app, "500.00");

        Assert.Equal("0.00", (await PayAsync(app, "Asha's Tea", "500.00", "key-1")).BalanceAfter);
    }

    [Theory]
    [InlineData("""{ "shop": "Asha's Tea", "amount": "0" }""", "INVALID_AMOUNT")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": -5 }""", "INVALID_AMOUNT")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": "0.001" }""", "AMOUNT_PRECISION")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": "0.01" }""", "NOT_ENOUGH_MONEY")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": 79228162514264337593543950335 }""", "NOT_ENOUGH_MONEY")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": "ten" }""", "INVALID_REQUEST")]
    [InlineData("""{ "shop": "Asha's Tea" }""", "INVALID_REQUEST")]
    [InlineData("""{ }""", "INVALID_REQUEST")]
    [InlineData("", "INVALID_REQUEST")]
    [InlineData("null", "INVALID_REQUEST")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": 5, "currency": "USD" }""", "INVALID_REQUEST")]
    [InlineData("""{ "shop": "Asha's Tea", "amount": 5, "walletId": "7f3c" }""", "INVALID_REQUEST")]
    [InlineData("""{ "amount": 5 }""", "INVALID_SHOP")]
    [InlineData("""{ "shop": "  ", "amount": 5 }""", "INVALID_SHOP")]
    [InlineData("""{ "shop": "Asha's\nTea", "amount": 5 }""", "INVALID_SHOP")]
    public async Task WhatIsWrongWithARequest_IsSaid_AndNothingMoves(string body, string code)
    {
        using var app = await OpenAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, At(Payments)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", "key-1");

        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, code, app.SendAsync(request));

        Assert.Empty((await MovementsAsync(app)).Movements);
    }

    [Fact]
    public async Task AShopsName_IsAtMostAHundredCharacters_AndSoIsAPageOfTheStatement()
    {
        using var app = await OpenAsync();
        await AddAsync(app, "500.00");
        Assert.Equal(100, (await PayAsync(app, new string('x', 100), "1.00")).Description.Length);
        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "INVALID_SHOP", SendAsync(app, Payments, new { shop = new string('x', 101), amount = 1 }));

        Assert.Equal(2, (await MovementsAsync(app, "?limit=100")).Movements.Count);
        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "INVALID_LIMIT", app.GetAsync(At(Movements + "?limit=101")));
        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "INVALID_POSITION", app.GetAsync(At(Movements + "?before=0")));
    }

    [Fact]
    public async Task AShopIsPaidOnlyWithAnIdempotencyKey()
    {
        using var app = await OpenAsync();
        await AddAsync(app, "500.00");
        foreach (var key in new[] { null, " ", new string('k', 256) })
        {
            await AssertRefusedAsync(
                HttpStatusCode.BadRequest, "IDEMPOTENCY_KEY_REQUIRED", SendAsync(app, Payments, new { shop = "Asha's Tea", amount = 1 }, key, withoutKey: key is null));
        }

        Assert.Equal(2, (await PayAsync(app, "Asha's Tea", "1.00", new string('k', 255))).Number);
    }

    [Fact]
    public async Task NoMoneyIsAdded_WithoutACard()
    {
        using var app = await OpenAsync();

        using var asking = await SendAsync(app, "/v1/sandbox/wallet/money", new { amount = 500 }); // which did, before a card could be used

        Assert.Equal(HttpStatusCode.NotFound, asking.StatusCode);
        Assert.Equal([Inr("0.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task WhoeverSignedOut_IsLockedOutOfEverything_AndSoIsWhoeverWasAway()
    {
        using var app = await OpenAsync();
        using var other = await OpenAsync();

        using var leaving = await app.DeleteAsync(At(Session));
        Assert.Equal((HttpStatusCode.NoContent, "no-store"), (leaving.StatusCode, leaving.Headers.CacheControl!.ToString()));
        await AssertAnsweredAsync(HttpStatusCode.Unauthorized, app);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(At(Wallet))).StatusCode);

        gateway.Time.Advance(TimeSpan.FromMinutes(31));
        await AssertAnsweredAsync(HttpStatusCode.Unauthorized, other);
    }

    [Fact]
    public async Task AWalletsApp_AMerchantAndAReviewer_CannotDoEachOthersWork()
    {
        using var app = await OpenAsync();
        using var merchant = Client(GatewayApiFactory.ClientAKey);
        using var reviewer = await gateway.Host.SignInReviewerAsync();
        using var nobody = gateway.Host.CreateClient();
        using var madeUp = Client("whs_" + new string('A', 43));
        using var fromBeforePeopleSignedUp = Client("wls_" + new string('A', 43)); // the app of an earlier version goes on asking with one

        foreach (var path in new[] { "/v1/balance", "/v1/account", "/v1/review/queue", "/v1/review/ledger/balances" })
        {
            using var response = await app.GetAsync(At(path));
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path} answers a wallet's app with {response.StatusCode}.");
        }

        foreach (var (who, status) in new[]
        {
            (merchant, HttpStatusCode.Forbidden), (reviewer, HttpStatusCode.Forbidden), (nobody, HttpStatusCode.Unauthorized), (madeUp, HttpStatusCode.Unauthorized),
            (fromBeforePeopleSignedUp, HttpStatusCode.Unauthorized),
        })
        {
            await AssertAnsweredAsync(status, who);
        }
    }

    [Fact]
    public async Task NobodyOpensAWallet_WithoutSigningUp()
    {
        using var anyone = gateway.Host.CreateClient();
        using var opening = await anyone.PostAsync(At("/v1/sandbox/wallets"), content: null); // which did, before people could sign up
        Assert.Equal(HttpStatusCode.NotFound, opening.StatusCode);
    }

    [Fact]
    public async Task OneAddress_CannotMoveMoneyWithoutEnd_AndNobodyElseIsHeldUp()
    {
        using var host = gateway.With(testRequestsPerMinute: "3");
        var email = WalletFlows.NewEmail();
        using var app = host.ClientWith((await host.SignUpAndBeApprovedAsync(email)).Token);
        await AddAsync(app, "500.00"); // two requests: what it costs, and then the card
        await PayAsync(app, "Asha's Tea", "1.00");

        foreach (var asking in new[]
        {
            SendAsync(app, WalletFlows.TopUps, new { amount = 500, currency = "GBP" }), SendAsync(app, Payments, new { shop = "Asha's Tea", amount = 1 }),
        })
        {
            using var refused = await asking;
            var error = (await refused.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
            Assert.Equal(
                (HttpStatusCode.TooManyRequests, "60", "TOO_MANY_REQUESTS", "Too many requests from this address. Wait a minute and try again."),
                (refused.StatusCode, refused.Headers.GetValues("Retry-After").Single(), error.Code, error.Message));
        }

        Assert.Equal(2, (await MovementsAsync(app)).Movements.Count); // reading goes on, signing in too, and so does everybody's work
        Assert.StartsWith("whs_", (await host.SignInToTheWalletAsync(email)).Token, StringComparison.Ordinal);
        using var reviewer = await host.SignInReviewerAsync();
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync(At("/v1/review/queue"))).StatusCode);
    }

    [Fact]
    public async Task UnlessSetOtherwise_AnAddressMovesMoneyThirtyTimesAMinute()
    {
        using var host = new GatewayApiFactory();
        using var app = await OpenAsync(host);
        await AddAsync(app, "500.00"); // requests 1 and 2
        for (var request = 3; request <= 30; request++)
        {
            await PayAsync(app, "Asha's Tea", "1.00");
        }

        await AssertRefusedAsync(HttpStatusCode.TooManyRequests, "TOO_MANY_REQUESTS", SendAsync(app, Payments, new { shop = "Asha's Tea", amount = 1 }));
    }

    [Fact]
    public async Task AWalletWithTooMuchGoingOnAtOnce_AsksToTryAgain()
    {
        using var host = gateway.With(services: services => services.AddSingleton<IWalletStore>(provider =>
            new AlwaysBusy(provider.GetRequiredService<Sandbox.InMemoryWalletStore>())));
        using var app = await OpenAsync(host);
        await AddAsync(app, "500.00");

        using var refused = await SendAsync(app, Payments, new { shop = "Asha's Tea", amount = 1 });

        Assert.Equal(
            (HttpStatusCode.ServiceUnavailable, "1", "WALLET_BUSY"),
            (refused.StatusCode, refused.Headers.GetValues("Retry-After").Single(), await DisputeFlows.CodeAsync(refused)));
    }

    [Fact]
    public async Task StaffSeeHowManyWalletsThereAre_WhatTheyHold_AndWhetherTheBooksSayTheSame()
    {
        using var host = gateway.With();
        using var reviewer = await host.SignInReviewerAsync();
        Assert.Equivalent(new WalletBooksResponse(0, [], AddUp: true, []), (await LedgerAsync(reviewer)).Wallets, strict: true);

        using var app = await OpenAsync(host);
        await AddAsync(app, "15000.00");
        await PayAsync(app, "Asha's Tea", "480.50");
        using var another = await OpenAsync(host);
        await AddAsync(another, "500.50");
        var ledger = await LedgerAsync(reviewer);
        Assert.Equivalent(new WalletBooksResponse(2, [Inr("15020.00")], AddUp: true, []), ledger.Wallets, strict: true);
        Assert.True(ledger.BalancedPerAsset && ledger.MerchantsAddUp); // the wallets' money is nobody else's

        // Money booked to people's wallets that is in no wallet is a mistake, and staff are told how much.
        var inr = host.Services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("INR"));
        var stray = new Money(5m, inr);
        await host.Services.GetRequiredService<ILedgerStore>().AppendAsync(
            new JournalEntryBuilder()
                .Debit(LedgerAccount.WalletFunds(WalletService.SandboxIssuer, inr.Id), stray)
                .Credit(LedgerAccount.WalletBalances(inr.Id), stray)
                .Build("TEST_ENTRY", null, gateway.Time.GetUtcNow()),
            CancellationToken.None);

        var unclean = (await LedgerAsync(reviewer)).Wallets;
        Assert.Equal((2, false), (unclean.Count, unclean.AddUp));
        Assert.Equal([Inr("15020.00")], unclean.Held);
        Assert.Equal([new WalletDifferenceResponse(null, "INR", "0", "5")], unclean.Differences);
    }

    private static Uri At(string path) => new(path, UriKind.Relative);

    private static AmountResponse Inr(string amount) => new("INR", amount);

    private static async Task<WalletResponse> WalletAsync(HttpClient app) => (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!;

    private static async Task<WalletMovementsResponse> MovementsAsync(HttpClient app, string query = "") =>
        (await app.GetFromJsonAsync<WalletMovementsResponse>(At(Movements + query)))!;

    private static async Task<LedgerBalancesResponse> LedgerAsync(HttpClient reviewer) =>
        (await reviewer.GetFromJsonAsync<LedgerBalancesResponse>(At("/v1/review/ledger/balances")))!;

    /// <summary>Adds money with a card, 500 at least, and returns what the statement says about it.</summary>
    private static async Task<WalletMovementResponse> AddAsync(HttpClient app, string amount)
    {
        await WalletFlows.AddByCardAsync(app, amount);
        return (await MovementsAsync(app, "?limit=1")).Movements.Single();
    }

    private static async Task<WalletMovementResponse> PayAsync(HttpClient app, string shop, string amount, string? key = null)
    {
        using var response = await SendAsync(app, Payments, new { shop, amount }, key);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        return (await response.Content.ReadFromJsonAsync<WalletMovementResponse>())!;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient app, string path, object body, string? key = null, bool withoutKey = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, At(path)) { Content = JsonContent.Create(body) };
        if (!withoutKey)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        }

        return await app.SendAsync(request);
    }

    private static async Task AssertRefusedAsync(HttpStatusCode status, string code, Task<HttpResponseMessage> asking)
    {
        using var response = await asking;
        Assert.Equal((status, code), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
    }

    /// <summary>Everything the wallet's app can ask for is answered like this.</summary>
    private static async Task AssertAnsweredAsync(HttpStatusCode status, HttpClient who)
    {
        foreach (var asking in new[]
        {
            who.GetAsync(At(Wallet)),
            who.GetAsync(At(Movements)),
            SendAsync(who, WalletFlows.TopUps, new { amount = 500, currency = "GBP" }),
            SendAsync(who, Payments, new { shop = "Asha's Tea", amount = 1 }),
            who.DeleteAsync(At(Session)),
        })
        {
            using var response = await asking;
            Assert.True(response.StatusCode == status, $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} answers {response.StatusCode}.");
        }
    }

    /// <summary>The app of somebody new, whose passport and visa were approved.</summary>
    private async Task<HttpClient> OpenAsync(WebApplicationFactory<Program>? host = null)
    {
        host ??= gateway.Host;
        return host.ClientWith((await host.SignUpAndBeApprovedAsync(WalletFlows.NewEmail())).Token);
    }

    private HttpClient Client(string token) => gateway.Host.ClientWith(token);

    /// <summary>A store where somebody else's movement is always before a payment.</summary>
    private sealed class AlwaysBusy(IWalletStore store) : IWalletStore
    {
        public Task SaveMovementAsync(WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken) =>
            throw new WalletConcurrencyException();

        public Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken) => store.FindAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken) =>
            store.ListBalancesAsync(walletId, cancellationToken);

        public Task<WalletMovement?> FindMovementAsync(Guid walletId, string requestId, CancellationToken cancellationToken) =>
            store.FindMovementAsync(walletId, requestId, cancellationToken);

        public Task<IReadOnlyList<WalletMovement>> ListMovementsAsync(
            Guid walletId, AssetId currency, int? before, int limit, CancellationToken cancellationToken) =>
            store.ListMovementsAsync(walletId, currency, before, limit, cancellationToken);

        public Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken) => store.ReadBooksAsync(cancellationToken);
    }
}
