using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static FiatCryptoGateway.Api.Tests.WalletFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Sending what is left in a wallet back to the cards it came from, over HTTP, as the app does it.</summary>
public sealed class WalletSendBackApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string SendBacks = "/v1/wallet/send-backs";
    private const string British = "4000008260000000";
    private const string American = "4000008400000001";

    [Fact]
    public async Task WhatEachCardGets_IsShownFirst_AndGoesBackOnceTheyAgree()
    {
        using var app = await OpenAsync();
        await AddByCardAsync(app, British, "GBP", "5000");
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        await AddByCardAsync(app, American, "USD", "1000");
        await AddFromNowhereAsync(app, 300m);
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        var now = gateway.Time.GetUtcNow();

        using var asking = await app.PostAsync(At(SendBacks), content: null);
        Assert.Equal((HttpStatusCode.Created, "no-store"), (asking.StatusCode, asking.Headers.CacheControl!.ToString()));
        var offer = (await asking.Content.ReadFromJsonAsync<WalletSendBackResponse>())!;
        Assert.Equal(("Offered", Inr("6000.00"), Inr("300.00"), now.AddMinutes(10)), (offer.Status, offer.Total, offer.Stays, offer.HeldUntil));
        Assert.Equal(
            [
                new WalletSendBackPartResponse("Visa ····0001", Inr("1000.00"), "85.5933", new AmountResponse("USD", "11.68"), "Offered"),
                new WalletSendBackPartResponse("Visa ····0000", Inr("5000.00"), "108.7034", new AmountResponse("GBP", "45.99"), "Offered"),
            ],
            offer.Parts);
        Assert.Equivalent(offer with { Stays = null }, await ReadAsync(app, offer.OfferId), strict: true);
        Assert.Equal([Inr("6300.00")], (await WalletAsync(app)).Balances);

        var sent = await ConfirmAsync(app, offer.OfferId);

        Assert.Equivalent(offer with { Status = "Returned", Stays = null, Parts = [.. offer.Parts.Select(part => part with { Status = "Returned" })] }, sent, strict: true);
        Assert.Equivalent(sent, await ConfirmAsync(app, offer.OfferId), strict: true); // the answer got lost, so the app sends it again
        Assert.Equivalent(sent, await ReadAsync(app, offer.OfferId), strict: true);
        Assert.Equal([Inr("300.00")], (await WalletAsync(app)).Balances);
        var movements = (await app.GetFromJsonAsync<WalletMovementsResponse>(At("/v1/wallet/movements")))!.Movements;
        Assert.Equal(
            [(5, "SentBack", "5000.00", "300.00", "Visa ····0000", now), (4, "SentBack", "1000.00", "5300.00", "Visa ····0001", now)],
            movements.Take(2).Select(movement => (movement.Number, movement.Kind, movement.Amount, movement.BalanceAfter, movement.Description, movement.At)));
        await AssertRefusedAsync("NOTHING_TO_SEND_BACK", app.PostAsync(At(SendBacks), content: null));
    }

    [Fact]
    public async Task AfterTheVisa_NothingIsSpent_ButWhatIsLeftGoesBack()
    {
        var email = NewEmail();
        using (var before = gateway.Host.ClientWith((await gateway.Host.SignUpAndBeApprovedAsync(email, visa: "VISA00001")).Token))
        {
            await AddByCardAsync(before, British, "GBP", "5000");
        }

        gateway.Time.Advance(TimeSpan.FromDays(3));
        using var app = gateway.Host.ClientWith((await gateway.Host.SignInToTheWalletAsync(email)).Token);
        await AssertRefusedAsync("VISA_OVER", MoveMoneyAsync(app, Pay, new { shop = "Asha's Tea", amount = "100" }));

        var offer = await OfferAsync(app);
        Assert.Equal("Returned", (await ConfirmAsync(app, offer.OfferId)).Status);

        Assert.Equal([Inr("0.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task OutOfAFrozenWallet_NothingGoesBack()
    {
        var email = NewEmail();
        using var phone = gateway.Host.ClientWith((await gateway.Host.SignUpAndBeApprovedAsync(email)).Token);
        await AddByCardAsync(phone, British, "GBP", "5000");
        var offer = await OfferAsync(phone);
        (await phone.PostAsync(At("/v1/wallet/freeze"), content: null)).Dispose();
        using var app = gateway.Host.ClientWith((await gateway.Host.SignInToTheWalletAsync(email)).Token);

        await AssertRefusedAsync("WALLET_FROZEN", app.PostAsync(At(SendBacks), content: null));
        await AssertRefusedAsync("WALLET_FROZEN", app.PostAsync(At($"{SendBacks}/{offer.OfferId}/confirm"), content: null));
        Assert.Equal("Offered", (await ReadAsync(app, offer.OfferId)).Status);

        (await app.PostAsync(At("/v1/wallet/unfreeze"), content: null)).Dispose();
        Assert.Equal("Returned", (await ConfirmAsync(app, offer.OfferId)).Status);
    }

    [Fact]
    public async Task AnOfferThatIsOver_OrThatTheMoneyIsNotThereForAnyMore_SendsNothingBack()
    {
        using var app = await OpenAsync();
        await AssertRefusedAsync("NOTHING_TO_SEND_BACK", app.PostAsync(At(SendBacks), content: null));
        await AddByCardAsync(app, British, "GBP", "5000");
        var offer = await OfferAsync(app);
        (await MoveMoneyAsync(app, Pay, new { shop = "Asha's Tea", amount = "100" })).Dispose();
        await AssertRefusedAsync("NOT_ENOUGH_MONEY", app.PostAsync(At($"{SendBacks}/{offer.OfferId}/confirm"), content: null));

        var next = await OfferAsync(app);
        Assert.Equal((Inr("4900.00"), Inr("0.00")), (next.Total, next.Stays));
        using var replaced = await app.GetAsync(At($"{SendBacks}/{offer.OfferId}"));
        Assert.Equal(HttpStatusCode.NotFound, replaced.StatusCode);
        gateway.Time.Advance(TimeSpan.FromMinutes(10));
        await AssertRefusedAsync("OFFER_OVER", app.PostAsync(At($"{SendBacks}/{next.OfferId}/confirm"), content: null));

        Assert.Equal([Inr("4900.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task MoneyGoesBackOutOfTheOwnWalletOnly()
    {
        using var app = await OpenAsync();
        await AddByCardAsync(app, British, "GBP", "5000");
        var offer = await OfferAsync(app);
        using var another = await OpenAsync();
        using var merchant = gateway.Host.ClientWith(GatewayApiFactory.ClientAKey);
        using var reviewer = await gateway.Host.SignInReviewerAsync();
        using var nobody = gateway.Host.CreateClient();

        foreach (var (who, status, asWell) in new[]
        {
            (another, HttpStatusCode.NotFound, HttpStatusCode.UnprocessableEntity), // they have nothing to send back themselves
            (merchant, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden),
            (reviewer, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden),
            (nobody, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),
        })
        {
            using var reading = await who.GetAsync(At($"{SendBacks}/{offer.OfferId}"));
            using var agreeing = await who.PostAsync(At($"{SendBacks}/{offer.OfferId}/confirm"), content: null);
            using var asking = await who.PostAsync(At(SendBacks), content: null);
            Assert.Equal((status, status, asWell), (reading.StatusCode, agreeing.StatusCode, asking.StatusCode));
        }

        Assert.Equal("Offered", (await ReadAsync(app, offer.OfferId)).Status);
        Assert.Equal([Inr("5000.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task WhatWasAgreedTo_IsDoneToTheEnd_AlsoWhenThePhoneLosesItsConnection()
    {
        using var host = gateway.With(services: services => services.Intercept<ISendBackStore>());
        using var app = await OpenAsync(host);
        await AddByCardAsync(app, British, "GBP", "5000");
        var offer = await OfferAsync(app);

        // The gateway takes the money out of the wallet, and at that moment the connection is lost.
        using var saving = new SemaphoreSlim(0);
        using var lost = new SemaphoreSlim(0);
        FaultyStores.ControlOf(host.Services.GetRequiredService<ISendBackStore>()).FailWhen(nameof(ISendBackStore.SaveTakenOutAsync), arguments =>
        {
            saving.Release();
            return !lost.Wait(TimeSpan.FromSeconds(10)) || arguments.OfType<CancellationToken>().Single().IsCancellationRequested;
        });
        using var connection = new CancellationTokenSource();
        var sending = app.PostAsync(At($"{SendBacks}/{offer.OfferId}/confirm"), content: null, connection.Token);
        Assert.True(await saving.WaitAsync(TimeSpan.FromSeconds(10)));
        await connection.CancelAsync();
        lost.Release(10);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending); // no answer, once the gateway is done

        Assert.Equal("Returned", (await ReadAsync(app, offer.OfferId)).Status);
        Assert.Equal([Inr("0.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task OneAddress_CannotAskWithoutEnd()
    {
        using var host = gateway.With(testRequestsPerMinute: "3");
        using var app = await OpenAsync(host);
        await AddByCardAsync(app, British, "GBP", "5000"); // two requests
        var offer = await OfferAsync(app);

        foreach (var path in new[] { SendBacks, $"{SendBacks}/{offer.OfferId}/confirm" })
        {
            using var refused = await app.PostAsync(At(path), content: null);
            Assert.Equal((HttpStatusCode.TooManyRequests, "TOO_MANY_REQUESTS"), (refused.StatusCode, await DisputeFlows.CodeAsync(refused)));
        }

        Assert.Equal("Offered", (await ReadAsync(app, offer.OfferId)).Status);
    }

    private static AmountResponse Inr(string amount) => new("INR", amount);

    /// <summary>Money that no card paid for: a wallet can still have some from before cards could be used.</summary>
    private async Task AddFromNowhereAsync(HttpClient app, decimal amount)
    {
        var store = gateway.Host.Services.GetRequiredService<IWalletStore>();
        var balance = (await store.ListBalancesAsync((await WalletAsync(app)).WalletId, CancellationToken.None)).Single();
        var more = new Money(amount, balance.Amount.Asset);
        var added = balance.Add(more, balance.Amount.Add(more), "Test money", "before-cards", gateway.Time.GetUtcNow());
        await store.SaveMovementAsync(balance, added, WalletPostings.For(balance, added), CancellationToken.None);
    }

    private static async Task<WalletSendBackResponse> OfferAsync(HttpClient app)
    {
        using var response = await app.PostAsync(At(SendBacks), content: null);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<WalletSendBackResponse>())!;
    }

    private static async Task<WalletSendBackResponse> ConfirmAsync(HttpClient app, Guid offerId)
    {
        using var response = await app.PostAsync(At($"{SendBacks}/{offerId}/confirm"), content: null);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<WalletSendBackResponse>())!;
    }

    private static async Task<WalletSendBackResponse> ReadAsync(HttpClient app, Guid offerId) =>
        (await app.GetFromJsonAsync<WalletSendBackResponse>(At($"{SendBacks}/{offerId}")))!;

    private static async Task<WalletResponse> WalletAsync(HttpClient app) => (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!;

    private static async Task AssertRefusedAsync(string code, Task<HttpResponseMessage> asking)
    {
        using var response = await asking;
        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
    }

    /// <summary>The app of somebody new, whose passport and visa were approved.</summary>
    private async Task<HttpClient> OpenAsync(WebApplicationFactory<Program>? host = null)
    {
        host ??= gateway.Host;
        return host.ClientWith((await host.SignUpAndBeApprovedAsync(NewEmail())).Token);
    }
}
