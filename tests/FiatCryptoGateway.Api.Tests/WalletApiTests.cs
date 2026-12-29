using System.Net;
using System.Net.Http.Headers;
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

/// <summary>One gateway for the tests of this class, which may ask for as many wallets and movements as they like.</summary>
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

/// <summary>A person's wallet over HTTP, as the app uses it.</summary>
public sealed class WalletApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string Wallets = "/v1/sandbox/wallets";
    private const string Wallet = "/v1/wallet";
    private const string Movements = "/v1/wallet/movements";
    private const string Session = "/v1/wallet/session";
    private const string Money = "/v1/sandbox/wallet/money";
    private const string Payments = "/v1/sandbox/wallet/payments";

    [Fact]
    public async Task AWallet_IsOpenedEmpty_AndOnlyItsOwnTokenOpensIt()
    {
        var now = gateway.Time.GetUtcNow();
        using var anyone = gateway.Host.CreateClient();
        using var opening = await anyone.PostAsync(At(Wallets), content: null);
        Assert.Equal((HttpStatusCode.Created, "no-store"), (opening.StatusCode, opening.Headers.CacheControl!.ToString()));
        var opened = (await opening.Content.ReadFromJsonAsync<OpenedWalletResponse>())!;

        Assert.StartsWith("wls_", opened.Token, StringComparison.Ordinal);
        Assert.Equal(now.AddDays(30), opened.ExpiresAt);
        Assert.Matches("^Test visitor [0-9A-F]{4}$", opened.Wallet.HolderName);
        Assert.Equal((now, Inr("200000.00")), (opened.Wallet.OpenedAt, opened.Wallet.MostItMayHold));
        Assert.Equal([Inr("0.00")], opened.Wallet.Balances);

        using var app = Client(opened.Token);
        using var reading = await app.GetAsync(At(Wallet));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (reading.StatusCode, reading.Headers.CacheControl!.ToString()));
        Assert.Equivalent(opened.Wallet, await reading.Content.ReadFromJsonAsync<WalletResponse>(), strict: true);

        using var another = await OpenAsync();
        await AddAsync(another, "100.00");
        Assert.Equal([Inr("0.00")], (await WalletAsync(app)).Balances);
        Assert.Empty((await MovementsAsync(app)).Movements);
    }

    [Fact]
    public async Task MoneyIsAddedAndSpent_AndTheStatementSaysSo_TheLatestFirst()
    {
        using var app = await OpenAsync();
        var start = gateway.Time.GetUtcNow();

        var added = await AddAsync(app, "15000.00");
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        var paid = await PayAsync(app, "  Asha’s Tea  ", "480.5");

        Assert.Equal(new WalletMovementResponse(added.MovementId, 1, "MoneyAdded", "INR", "15000.00", "15000.00", "Test money", start), added);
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

        foreach (var (path, other) in new (string, object)[]
        {
            (Payments, new { shop = "Asha's Tea", amount = "300.01" }),
            (Payments, new { shop = "Asha's Coffee", amount = "300.00" }),
            (Money, new { amount = "300.00" }),
        })
        {
            await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED", SendAsync(app, path, other, "key-1"));
        }

        using var another = await OpenAsync(); // another person's key is another key
        await AddAsync(another, "300.00", "key-1");
        Assert.Equal([Inr("300.00")], (await WalletAsync(another)).Balances);
    }

    [Fact]
    public async Task ARefusedRequest_CanBeMadeAgain_WhenItIsAllRight()
    {
        using var app = await OpenAsync();
        await AssertRefusedAsync(
            HttpStatusCode.UnprocessableEntity, "NOT_ENOUGH_MONEY", SendAsync(app, Payments, new { shop = "Asha's Tea", amount = "300.00" }, "key-1"));

        await AddAsync(app, "300.00");

        Assert.Equal("0.00", (await PayAsync(app, "Asha's Tea", "300.00", "key-1")).BalanceAfter);
    }

    [Theory]
    [InlineData(Money, """{ "amount": "0" }""", "INVALID_AMOUNT")]
    [InlineData(Money, """{ "amount": -5 }""", "INVALID_AMOUNT")]
    [InlineData(Money, """{ "amount": "0.001" }""", "AMOUNT_PRECISION")]
    [InlineData(Money, """{ "amount": "200000.01" }""", "WALLET_FULL")]
    [InlineData(Money, """{ "amount": 79228162514264337593543950335 }""", "WALLET_FULL")]
    [InlineData(Money, """{ }""", "INVALID_REQUEST")]
    [InlineData(Money, "", "INVALID_REQUEST")]
    [InlineData(Money, "null", "INVALID_REQUEST")]
    [InlineData(Money, """{ "amount": "ten" }""", "INVALID_REQUEST")]
    [InlineData(Money, """{ "amount": 5, "currency": "USD" }""", "INVALID_REQUEST")]
    [InlineData(Payments, """{ "shop": "Asha's Tea", "amount": "0.01" }""", "NOT_ENOUGH_MONEY")]
    [InlineData(Payments, """{ "shop": "Asha's Tea", "amount": 79228162514264337593543950335 }""", "NOT_ENOUGH_MONEY")]
    [InlineData(Payments, """{ "shop": "Asha's Tea" }""", "INVALID_REQUEST")]
    [InlineData(Payments, """{ "amount": 5 }""", "INVALID_SHOP")]
    [InlineData(Payments, """{ "shop": "  ", "amount": 5 }""", "INVALID_SHOP")]
    [InlineData(Payments, """{ "shop": "Asha's\nTea", "amount": 5 }""", "INVALID_SHOP")]
    [InlineData(Payments, """{ "shop": "Asha's Tea", "amount": 5, "walletId": "7f3c" }""", "INVALID_REQUEST")]
    public async Task WhatIsWrongWithARequest_IsSaid_AndNothingMoves(string path, string body, string code)
    {
        using var app = await OpenAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, At(path)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", "key-1");

        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, code, app.SendAsync(request));

        Assert.Empty((await MovementsAsync(app)).Movements);
    }

    [Fact]
    public async Task AShopsName_IsAtMostAHundredCharacters_AndSoIsAPageOfTheStatement()
    {
        using var app = await OpenAsync();
        await AddAsync(app, "10.00");
        Assert.Equal(100, (await PayAsync(app, new string('x', 100), "1.00")).Description.Length);
        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "INVALID_SHOP", SendAsync(app, Payments, new { shop = new string('x', 101), amount = 1 }));

        Assert.Equal(2, (await MovementsAsync(app, "?limit=100")).Movements.Count);
        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "INVALID_LIMIT", app.GetAsync(At(Movements + "?limit=101")));
        await AssertRefusedAsync(HttpStatusCode.UnprocessableEntity, "INVALID_POSITION", app.GetAsync(At(Movements + "?before=0")));
    }

    [Fact]
    public async Task MoneyMovesOnlyWithAnIdempotencyKey()
    {
        using var app = await OpenAsync();
        foreach (var path in new[] { Money, Payments })
        {
            foreach (var key in new[] { null, " ", new string('k', 256) })
            {
                await AssertRefusedAsync(
                    HttpStatusCode.BadRequest, "IDEMPOTENCY_KEY_REQUIRED", SendAsync(app, path, new { shop = "Asha's Tea", amount = 1 }, key, withoutKey: key is null));
            }
        }

        await AddAsync(app, "1.00", new string('k', 255));
        Assert.Single((await MovementsAsync(app)).Movements);
    }

    [Fact]
    public async Task ADisconnectedApp_IsLockedOut_AndSoIsOneThatWasOpenedLongAgo()
    {
        using var app = await OpenAsync();
        using var other = await OpenAsync();

        using var ending = await app.DeleteAsync(At(Session));
        Assert.Equal((HttpStatusCode.NoContent, "no-store"), (ending.StatusCode, ending.Headers.CacheControl!.ToString()));
        await AssertLockedOutAsync(app);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(At(Wallet))).StatusCode);

        gateway.Time.Advance(TimeSpan.FromDays(30));
        await AssertLockedOutAsync(other);
    }

    [Fact]
    public async Task AWalletsApp_AMerchantAndAReviewer_CannotDoEachOthersWork()
    {
        using var app = await OpenAsync();
        using var merchant = Client(GatewayApiFactory.ClientAKey);
        using var reviewer = await gateway.Host.SignInReviewerAsync();
        using var nobody = gateway.Host.CreateClient();
        using var madeUp = Client("wls_" + new string('A', 43));

        foreach (var path in new[] { "/v1/balance", "/v1/account", "/v1/review/queue", "/v1/review/ledger/balances" })
        {
            using var response = await app.GetAsync(At(path));
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path} answers a wallet's app with {response.StatusCode}.");
        }

        foreach (var (who, status) in new[]
        {
            (merchant, HttpStatusCode.Forbidden), (reviewer, HttpStatusCode.Forbidden), (nobody, HttpStatusCode.Unauthorized), (madeUp, HttpStatusCode.Unauthorized),
        })
        {
            await AssertAnsweredAsync(status, who);
        }
    }

    [Fact]
    public async Task OneAddress_CannotOpenWalletsAndMoveTestMoneyWithoutEnd_AndNobodyElseIsHeldUp()
    {
        using var host = gateway.With(testRequestsPerMinute: "3");
        using var app = await OpenAsync(host);
        await AddAsync(app, "10.00");
        await PayAsync(app, "Asha's Tea", "1.00");

        foreach (var asking in new[]
        {
            app.PostAsync(At(Wallets), content: null),
            SendAsync(app, Money, new { amount = 1 }),
            SendAsync(app, Payments, new { shop = "Asha's Tea", amount = 1 }),
        })
        {
            using var refused = await asking;
            var error = (await refused.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
            Assert.Equal(
                (HttpStatusCode.TooManyRequests, "60", "TOO_MANY_REQUESTS", "Too many requests from this address. Wait a minute and try again."),
                (refused.StatusCode, refused.Headers.GetValues("Retry-After").Single(), error.Code, error.Message));
        }

        Assert.Equal(2, (await MovementsAsync(app)).Movements.Count); // reading goes on
        using var reviewer = await host.SignInReviewerAsync(); // and so does everybody's work
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync(At("/v1/review/queue"))).StatusCode);
    }

    [Fact]
    public async Task UnlessSetOtherwise_AnAddressHasThirtyRequestsAMinute()
    {
        using var host = new GatewayApiFactory();
        using var app = host.CreateClient();
        for (var request = 1; request <= 30; request++)
        {
            using var opening = await app.PostAsync(At(Wallets), content: null);
            Assert.Equal(HttpStatusCode.Created, opening.StatusCode);
        }

        using var oneMore = await app.PostAsync(At(Wallets), content: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, oneMore.StatusCode);
    }

    [Fact]
    public async Task AWalletWithTooMuchGoingOnAtOnce_AsksToTryAgain()
    {
        using var host = gateway.With(services: services => services.AddSingleton<IWalletStore>(provider =>
            new AlwaysBusy(ActivatorUtilities.CreateInstance<Sandbox.InMemoryWalletStore>(provider))));
        using var app = await OpenAsync(host);

        using var refused = await SendAsync(app, Money, new { amount = 1 });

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
        await AddAsync(another, "0.50");
        var ledger = await LedgerAsync(reviewer);
        Assert.Equivalent(new WalletBooksResponse(2, [Inr("14520.00")], AddUp: true, []), ledger.Wallets, strict: true);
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
        Assert.Equal([Inr("14520.00")], unclean.Held);
        Assert.Equal([new WalletDifferenceResponse(null, "INR", "0", "5")], unclean.Differences);
    }

    private static Uri At(string path) => new(path, UriKind.Relative);

    private static AmountResponse Inr(string amount) => new("INR", amount);

    private static async Task<WalletResponse> WalletAsync(HttpClient app) => (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!;

    private static async Task<WalletMovementsResponse> MovementsAsync(HttpClient app, string query = "") =>
        (await app.GetFromJsonAsync<WalletMovementsResponse>(At(Movements + query)))!;

    private static async Task<LedgerBalancesResponse> LedgerAsync(HttpClient reviewer) =>
        (await reviewer.GetFromJsonAsync<LedgerBalancesResponse>(At("/v1/review/ledger/balances")))!;

    private static Task<WalletMovementResponse> AddAsync(HttpClient app, string amount, string? key = null) =>
        MoveAsync(app, Money, new { amount }, key);

    private static Task<WalletMovementResponse> PayAsync(HttpClient app, string shop, string amount, string? key = null) =>
        MoveAsync(app, Payments, new { shop, amount }, key);

    private static async Task<WalletMovementResponse> MoveAsync(HttpClient app, string path, object body, string? key)
    {
        using var response = await SendAsync(app, path, body, key);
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

    private static Task AssertLockedOutAsync(HttpClient app) => AssertAnsweredAsync(HttpStatusCode.Unauthorized, app);

    /// <summary>Everything the wallet's app can ask for is answered like this.</summary>
    private static async Task AssertAnsweredAsync(HttpStatusCode status, HttpClient who)
    {
        foreach (var asking in new[]
        {
            who.GetAsync(At(Wallet)),
            who.GetAsync(At(Movements)),
            SendAsync(who, Money, new { amount = 1 }),
            SendAsync(who, Payments, new { shop = "Asha's Tea", amount = 1 }),
            who.DeleteAsync(At(Session)),
        })
        {
            using var response = await asking;
            Assert.True(response.StatusCode == status, $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} answers {response.StatusCode}.");
        }
    }

    /// <summary>The app of a new wallet.</summary>
    private async Task<HttpClient> OpenAsync(WebApplicationFactory<Program>? host = null)
    {
        var app = (host ?? gateway.Host).CreateClient();
        using var response = await app.PostAsync(At(Wallets), content: null);
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await response.Content.ReadFromJsonAsync<OpenedWalletResponse>())!.Token);
        return app;
    }

    private HttpClient Client(string token)
    {
        var client = gateway.Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A store where somebody else's movement is always first.</summary>
    private sealed class AlwaysBusy(IWalletStore store) : IWalletStore
    {
        public Task SaveMovementAsync(WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken) =>
            throw new WalletConcurrencyException();

        public Task AddAsync(PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, WalletSession session, CancellationToken cancellationToken) =>
            store.AddAsync(wallet, balances, session, cancellationToken);

        public Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken) => store.FindAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken) =>
            store.ListBalancesAsync(walletId, cancellationToken);

        public Task<WalletMovement?> FindMovementAsync(Guid walletId, string requestId, CancellationToken cancellationToken) =>
            store.FindMovementAsync(walletId, requestId, cancellationToken);

        public Task<IReadOnlyList<WalletMovement>> ListMovementsAsync(
            Guid walletId, AssetId currency, int? before, int limit, CancellationToken cancellationToken) =>
            store.ListMovementsAsync(walletId, currency, before, limit, cancellationToken);

        public Task<WalletSession?> FindSessionAsync(string tokenSha256, CancellationToken cancellationToken) => store.FindSessionAsync(tokenSha256, cancellationToken);

        public Task EndSessionAsync(Guid sessionId, DateTimeOffset at, CancellationToken cancellationToken) => store.EndSessionAsync(sessionId, at, cancellationToken);

        public Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken) => store.ReadBooksAsync(cancellationToken);
    }
}
