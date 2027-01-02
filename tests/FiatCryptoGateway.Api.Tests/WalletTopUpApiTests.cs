using System.Net;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Adding money to a wallet with a card, over HTTP, as the app does it.</summary>
public sealed class WalletTopUpApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string TopUps = WalletFlows.TopUps;
    private const string Terms = $"{TopUps}/terms";
    private const string British = "4000008260000000";
    private const string German = "4000002760003184"; // its bank wants a code
    private const string BritishWithTooLittle = "4000008260003178"; // so does this one, and then it says no

    [Fact]
    public async Task WhatItCosts_IsShownBeforeAnythingIsAgreedTo()
    {
        using var app = await OpenAsync();
        var now = gateway.Time.GetUtcNow();

        using var asking = await app.GetAsync(At(Terms));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (asking.StatusCode, asking.Headers.CacheControl!.ToString()));
        var terms = (await asking.Content.ReadFromJsonAsync<WalletTopUpTermsResponse>())!;
        Assert.Equal(["USD", "GBP", "EUR", "AUD", "CAD"], terms.Currencies);
        Assert.Equal(
            (Inr("500.00"), Inr("200000.00"), Inr("200000.00"), Inr("0.00")), (terms.LeastAtOnce, terms.MostNow, terms.MostInAMonth, terms.AddedThisMonth));
        Assert.Equal(("2.00", "18.00"), (terms.FeePercent, terms.TaxPercent));
        Assert.Equal((6, "123456"), (terms.Test!.Cards.Count, terms.Test.BankCode));
        Assert.Equal(new WalletTestCardResponse(British, "From the United Kingdom: approved at once"), terms.Test.Cards[0]);

        var offer = await OfferAsync(app);
        Assert.Equal(
            new WalletTopUpResponse(
                offer.TopUpId, "Offered", Inr("5000.00"), Inr("100.00"), Inr("18.00"), Inr("5118.00"), "106.5508", new AmountResponse("GBP", "48.04"),
                now.AddMinutes(10), Card: null, Reason: null),
            offer);
        Assert.Equal(offer, await ReadAsync(app, offer.TopUpId));
        Assert.Equal([Inr("0.00")], (await WalletAsync(app)).Balances);
    }

    /// <summary>The gateway does not start outside a sandbox today. On the day it can, nobody may be told to type a test number.</summary>
    [Fact]
    public async Task TheListOfTestCards_IsForTheSandboxOnly()
    {
        using var host = gateway.With();
        using var app = await OpenAsync(host);
        host.Services.GetRequiredService<IOptions<GatewaySafetyOptions>>().Value.Mode = GatewayMode.Production;

        var terms = (await app.GetFromJsonAsync<WalletTopUpTermsResponse>(Terms))!;

        Assert.Equal((null, 5), (terms.Test, terms.Currencies.Count));
    }

    [Fact]
    public async Task ACardThatItsBankAgreesTo_PutsTheMoneyIntoTheWallet_Once()
    {
        using var app = await OpenAsync();
        var now = gateway.Time.GetUtcNow();
        var offer = await OfferAsync(app);

        using var paying = await PostAsync(app, $"{TopUps}/{offer.TopUpId}/card", Card(British));
        var text = await paying.Content.ReadAsStringAsync();
        Assert.Equal((HttpStatusCode.OK, "no-store"), (paying.StatusCode, paying.Headers.CacheControl!.ToString()));
        Assert.DoesNotContain(British, text, StringComparison.Ordinal);
        var added = (await paying.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
        Assert.Equal(offer with { Status = "Added", Card = new WalletTopUpCardResponse("Visa ····0000", now.AddMinutes(10), TriesLeft: null) }, added);

        // The answer got lost, so the app sends it again, and then asks how far it has got.
        Assert.Equal(added, await StepAsync(app, offer.TopUpId, "card", Card(British)));
        Assert.Equal(added, await ReadAsync(app, offer.TopUpId));
        Assert.Equal([Inr("5000.00")], (await WalletAsync(app)).Balances);
        var movement = Assert.Single((await app.GetFromJsonAsync<WalletMovementsResponse>(At("/v1/wallet/movements")))!.Movements);
        Assert.Equal(new WalletMovementResponse(movement.MovementId, 1, "MoneyAdded", "INR", "5000.00", "5000.00", "Visa ····0000", now), movement);
        var terms = (await app.GetFromJsonAsync<WalletTopUpTermsResponse>(At(Terms)))!;
        Assert.Equal((Inr("195000.00"), Inr("5000.00")), (terms.MostNow, terms.AddedThisMonth));
    }

    [Fact]
    public async Task WhenTheBankWantsACode_ItIsTyped_UntilItIsRight()
    {
        using var app = await OpenAsync();
        var offer = await OfferAsync(app, "EUR");

        var waiting = await StepAsync(app, offer.TopUpId, "card", Card(German));
        Assert.Equal(("AwaitingCode", 3), (waiting.Status, waiting.Card!.TriesLeft));
        Assert.Equal(waiting with { Card = waiting.Card with { TriesLeft = 2 } }, await StepAsync(app, offer.TopUpId, "code", new { code = "111111" }));
        foreach (var body in new object[] { new { code = " " }, new { } })
        {
            await AssertRefusedAsync("INVALID_CODE", PostAsync(app, $"{TopUps}/{offer.TopUpId}/code", body)); // not a try
        }

        var added = await StepAsync(app, offer.TopUpId, "code", new { code = "123456" });

        Assert.Equal(waiting with { Status = "Added", Card = waiting.Card with { TriesLeft = 2 } }, added);
        Assert.Equal([Inr("5000.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task WhenTheBankSaysNo_ItIsSaid_AndThatNothingWasTaken()
    {
        using var app = await OpenAsync();
        var offer = await OfferAsync(app);
        await StepAsync(app, offer.TopUpId, "card", Card(BritishWithTooLittle));

        var refused = await StepAsync(app, offer.TopUpId, "code", new { code = "123456" });

        Assert.Equal(
            ("NotTaken", new ErrorDetail("INSUFFICIENT_FUNDS", "There is not enough money on this card. Nothing was taken from your card.")),
            (refused.Status, refused.Reason));
        Assert.Equal(refused, await ReadAsync(app, offer.TopUpId));
        Assert.Equal([Inr("0.00")], (await WalletAsync(app)).Balances);
    }

    [Theory]
    [InlineData("""{ "amount": "499.99", "currency": "GBP" }""", "AMOUNT_TOO_SMALL")]
    [InlineData("""{ "amount": "200000.01", "currency": "GBP" }""", "WALLET_FULL")]
    [InlineData("""{ "amount": 79228162514264337593543950335, "currency": "GBP" }""", "WALLET_FULL")]
    [InlineData("""{ "amount": "1000.001", "currency": "GBP" }""", "AMOUNT_PRECISION")]
    [InlineData("""{ "amount": "1000", "currency": "INR" }""", "CURRENCY_NOT_ACCEPTED")]
    [InlineData("""{ "amount": "1000" }""", "CURRENCY_NOT_ACCEPTED")]
    [InlineData("""{ "currency": "GBP" }""", "INVALID_REQUEST")]
    [InlineData("""{ "amount": "1000", "currency": "GBP", "rate": "200" }""", "INVALID_REQUEST")]
    [InlineData("", "INVALID_REQUEST")]
    public async Task WhatCannotBeAdded_IsNotOffered(string body, string code)
    {
        using var app = await OpenAsync();
        await AssertRefusedAsync(code, app.PostAsync(At(TopUps), new StringContent(body, Encoding.UTF8, "application/json")));
    }

    [Theory]
    [InlineData("""{ "number": "4539148803436467", "expiryMonth": 12, "expiryYear": 2029, "securityCode": "123" }""", "TEST_CARDS_ONLY")]
    [InlineData("""{ "number": "4111 1111 1111 1111", "expiryMonth": 12, "expiryYear": 2029, "securityCode": "123" }""", "CARD_COUNTRY_NOT_ACCEPTED")]
    [InlineData("""{ "expiryMonth": 12, "expiryYear": 2029, "securityCode": "123" }""", "INVALID_CARD_NUMBER")]
    [InlineData("""{ "number": "4000008260000000", "expiryYear": 2029, "securityCode": "123" }""", "INVALID_EXPIRY")]
    [InlineData("""{ "number": "4000008260000000", "expiryMonth": 12, "securityCode": "123" }""", "INVALID_EXPIRY")]
    [InlineData("""{ "number": "4000008260000000", "expiryMonth": 10, "expiryYear": 2026, "securityCode": "123" }""", "INVALID_EXPIRY")]
    [InlineData("""{ "number": "4000008260000000", "expiryMonth": 12, "expiryYear": 2029 }""", "INVALID_SECURITY_CODE")]
    [InlineData("""{ "number": "4000008260000000", "expiryMonth": 12, "expiryYear": 2029, "securityCode": "123", "name": "Maya" }""", "INVALID_REQUEST")]
    public async Task ACardThatCannotPay_IsRefused_AndTheOfferStillStands(string body, string code)
    {
        using var app = await OpenAsync();
        var offer = await OfferAsync(app);

        using var refused = await app.PostAsync(At($"{TopUps}/{offer.TopUpId}/card"), new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (refused.StatusCode, await DisputeFlows.CodeAsync(refused)));
        Assert.DoesNotContain("4539148803436467", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(offer, await ReadAsync(app, offer.TopUpId));
        Assert.Equal("Added", (await StepAsync(app, offer.TopUpId, "card", Card(British))).Status);
    }

    [Theory]
    [InlineData("""{ "code": "123456", "name": "Maya" }""")]
    [InlineData("")]
    public async Task ACodeThatCannotBeRead_IsNotTried(string body)
    {
        using var app = await OpenAsync();
        var offer = await OfferAsync(app);
        var waiting = await StepAsync(app, offer.TopUpId, "card", Card(German));

        await AssertRefusedAsync(
            "INVALID_REQUEST", app.PostAsync(At($"{TopUps}/{offer.TopUpId}/code"), new StringContent(body, Encoding.UTF8, "application/json")));

        Assert.Equal(waiting, await ReadAsync(app, offer.TopUpId));
    }

    [Fact]
    public void ACardThatIsPrintedByMistake_IsNotToBeSeen()
    {
        var request = new WalletCardRequest(British, 12, 2029, "987");
        Assert.Equal("WalletCardRequest (details hidden)", $"{request}");
    }

    [Fact]
    public async Task MoneyIsAddedToTheOwnWalletOnly()
    {
        using var app = await OpenAsync();
        using var another = await OpenAsync();
        using var merchant = gateway.Host.ClientWith(GatewayApiFactory.ClientAKey);
        using var reviewer = await gateway.Host.SignInReviewerAsync();
        using var nobody = gateway.Host.CreateClient();
        var offer = await OfferAsync(app);

        await AssertAnsweredAsync(another, HttpStatusCode.NotFound, ofAnybody: false);
        await AssertAnsweredAsync(merchant, HttpStatusCode.Forbidden);
        await AssertAnsweredAsync(reviewer, HttpStatusCode.Forbidden);
        await AssertAnsweredAsync(nobody, HttpStatusCode.Unauthorized);
        Assert.Equal(offer, await ReadAsync(app, offer.TopUpId));

        async Task AssertAnsweredAsync(HttpClient who, HttpStatusCode status, bool ofAnybody = true)
        {
            var requests = new List<Task<HttpResponseMessage>>
            {
                who.GetAsync(At($"{TopUps}/{offer.TopUpId}")),
                PostAsync(who, $"{TopUps}/{offer.TopUpId}/card", Card(British)),
                PostAsync(who, $"{TopUps}/{offer.TopUpId}/code", new { code = "123456" }),
            };
            if (ofAnybody)
            {
                requests.Add(who.GetAsync(At(Terms)));
                requests.Add(PostAsync(who, TopUps, new { amount = "5000", currency = "GBP" }));
            }

            foreach (var request in requests)
            {
                using var response = await request;
                Assert.True(response.StatusCode == status, $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} answers {response.StatusCode}.");
            }
        }
    }

    [Theory]
    [InlineData(British, false)]
    [InlineData(German, true)]
    public async Task WhatWasAgreedTo_IsDoneToTheEnd_AlsoWhenThePhoneLosesItsConnection(string card, bool withCode)
    {
        using var host = gateway.With(services: services => services.Intercept<ITopUpStore>());
        using var app = await OpenAsync(host);
        var offer = await OfferAsync(app);
        var (step, body) = ("card", (object)Card(card));
        if (withCode)
        {
            await StepAsync(app, offer.TopUpId, step, body);
            (step, body) = ("code", new { code = "123456" });
        }

        // The gateway saves the first step, and at that moment the connection is lost.
        using var saving = new SemaphoreSlim(0);
        using var lost = new SemaphoreSlim(0);
        FaultyStores.ControlOf(host.Services.GetRequiredService<ITopUpStore>()).FailWhen(nameof(ITopUpStore.SaveAsync), arguments =>
        {
            saving.Release();
            return !lost.Wait(TimeSpan.FromSeconds(10)) || arguments.OfType<CancellationToken>().Single().IsCancellationRequested;
        });
        using var connection = new CancellationTokenSource();
        var sending = app.PostAsJsonAsync(At($"{TopUps}/{offer.TopUpId}/{step}"), body, connection.Token);
        Assert.True(await saving.WaitAsync(TimeSpan.FromSeconds(10)));
        await connection.CancelAsync();
        lost.Release(10);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending); // no answer, once the gateway is done

        Assert.Equal("Added", (await ReadAsync(app, offer.TopUpId)).Status);
        Assert.Equal([Inr("5000.00")], (await WalletAsync(app)).Balances);
    }

    [Fact]
    public async Task OneAddress_CannotAskWithoutEnd()
    {
        using var host = gateway.With(testRequestsPerMinute: "3");
        using var app = await OpenAsync(host);
        var offer = await OfferAsync(app, "EUR");
        await StepAsync(app, offer.TopUpId, "card", Card(German));
        await StepAsync(app, offer.TopUpId, "code", new { code = "111111" });

        foreach (var asking in new[]
        {
            PostAsync(app, TopUps, new { amount = "5000", currency = "GBP" }),
            PostAsync(app, $"{TopUps}/{offer.TopUpId}/card", Card(British)),
            PostAsync(app, $"{TopUps}/{offer.TopUpId}/code", new { code = "123456" }),
        })
        {
            using var refused = await asking;
            Assert.Equal((HttpStatusCode.TooManyRequests, "TOO_MANY_REQUESTS"), (refused.StatusCode, await DisputeFlows.CodeAsync(refused)));
        }

        Assert.Equal(("AwaitingCode", 2), ((await ReadAsync(app, offer.TopUpId)).Status, (await ReadAsync(app, offer.TopUpId)).Card!.TriesLeft));
    }

    [Fact]
    public void EveryStep_HasAWordForTheApp()
    {
        var catalog = gateway.Host.Services.GetRequiredService<AssetCatalog>();
        var (inr, usd) = (catalog.Get(AssetId.Fiat("INR")), catalog.Get(AssetId.Fiat("USD")));
        var now = gateway.Time.GetUtcNow();
        var cost = new TopUpCost(new Money(5_000m, inr), new Money(100m, inr), new Money(18m, inr), 84.74576271m, 83.8983m, new Money(61.01m, usd));
        var offer = TopUp.Offer(Guid.NewGuid(), cost, now, TimeSpan.FromMinutes(10));
        var started = offer.PayWith(new PaymentInstrument(PaymentMethod.Card, "Visa ····0001", "Visa", "0001", "US"), now, TimeSpan.FromMinutes(10));
        var taken = started.Approve("card_1", now).Take(now, now);
        var returning = taken.SendBack("WALLET_FROZEN", now);

        Assert.Equal(
            ["Offered", "UnderWay", "AwaitingCode", "UnderWay", "UnderWay", "Added", "NotTaken", "Returning", "Returned"],
            new[]
            {
                offer, started, started.AskForCode("card_1", 3, now), started.Approve("card_1", now), taken, taken.PutIn(Guid.NewGuid(), now),
                started.End("TIMED_OUT", now), returning, returning.GiveBack(now),
            }.Select(topUp => WalletTopUpResponse.From(topUp).Status));
        Assert.Equal("83.8983", WalletTopUpResponse.From(offer).Rate);
        Assert.Equal("84.0000", WalletTopUpResponse.From(offer with { Cost = cost with { Rate = 84m } }).Rate);
    }

    [Theory]
    [InlineData(TopUpStatus.NotTaken, "DO_NOT_HONOR", "Your bank said no. Nothing was taken from your card.")]
    [InlineData(TopUpStatus.NotTaken, "SUPERSEDED", "You used another card instead. Nothing was taken from your card.")]
    [InlineData(
        TopUpStatus.NotTaken, "TIMED_OUT",
        "Your bank did not agree in time. Nothing was taken from your card. If your bank shows it as pending, that goes away by itself after some days.")]
    [InlineData(
        TopUpStatus.NotTaken, "WALLET_FROZEN",
        "Your wallet was frozen in the meantime. Nothing was taken from your card. If your bank shows it as pending, that goes away by itself after some days.")]
    [InlineData(
        TopUpStatus.NotTaken, "SOMETHING_NEW",
        "This did not work. Nothing was taken from your card. If your bank shows it as pending, that goes away by itself after some days.")]
    [InlineData(TopUpStatus.Returning, "WALLET_FULL", "There was no more room for it in your wallet. All of the money is going back to your card.")]
    [InlineData(
        TopUpStatus.Returned, "VISA_OVER",
        "Your visa ended in the meantime. All of the money went back to your card. Your bank may take some days to show it.")]
    public void WhateverHappenedToTheMoney_IsSaidInWords(TopUpStatus status, string reason, string expected) =>
        Assert.Equal(expected, WalletCardMessages.For(status, reason));

    [Fact]
    public void WhatCanEndATopUp_HasAReasonOfItsOwn()
    {
        string[] codes =
        [
            DeclineCodes.DoNotHonor, DeclineCodes.InsufficientFunds, DeclineCodes.ExpiredCard, DeclineCodes.IncorrectSecurityCode, DeclineCodes.AuthenticationFailed,
            DeclineCodes.Superseded, DeclineCodes.TimedOut, DeclineCodes.RailUnavailable, "WALLET_FROZEN", "PAPERS_NOT_APPROVED", "VISA_OVER", "WALLET_FULL", "MONTHLY_LIMIT",
        ];

        Assert.Equal(codes.Order(StringComparer.Ordinal), WalletCardMessages.Codes.Order(StringComparer.Ordinal));
        var messages = codes.Append("SOMETHING_NEW").Select(code => WalletCardMessages.For(TopUpStatus.Returned, code)).ToList();
        Assert.Equal(messages.Count, messages.Distinct().Count());
    }

    private static Uri At(string path) => new(path, UriKind.Relative);

    private static AmountResponse Inr(string amount) => new("INR", amount);

    private static WalletCardRequest Card(string number) => new(number, 12, 2029, "123");

    private static Task<HttpResponseMessage> PostAsync(HttpClient app, string path, object body) => app.PostAsJsonAsync(At(path), body);

    private static async Task<WalletTopUpResponse> OfferAsync(HttpClient app, string currency = "GBP")
    {
        using var response = await PostAsync(app, TopUps, new { amount = "5000", currency });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        return (await response.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
    }

    private static async Task<WalletTopUpResponse> StepAsync(HttpClient app, Guid topUpId, string step, object body)
    {
        using var response = await PostAsync(app, $"{TopUps}/{topUpId}/{step}", body);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
    }

    private static async Task<WalletTopUpResponse> ReadAsync(HttpClient app, Guid topUpId) =>
        (await app.GetFromJsonAsync<WalletTopUpResponse>(At($"{TopUps}/{topUpId}")))!;

    private static async Task<WalletResponse> WalletAsync(HttpClient app) => (await app.GetFromJsonAsync<WalletResponse>(At(WalletFlows.Wallet)))!;

    private static async Task AssertRefusedAsync(string code, Task<HttpResponseMessage> asking)
    {
        using var response = await asking;
        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
    }

    /// <summary>The app of somebody new, whose passport and visa were approved.</summary>
    private async Task<HttpClient> OpenAsync(WebApplicationFactory<Program>? host = null)
    {
        host ??= gateway.Host;
        return host.ClientWith((await host.SignUpAndBeApprovedAsync(WalletFlows.NewEmail())).Token);
    }
}
