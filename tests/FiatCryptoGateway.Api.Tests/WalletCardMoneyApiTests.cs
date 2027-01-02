using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static FiatCryptoGateway.Api.Tests.WalletFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What somebody is told about money that is not where they sent it, whenever the app asks for their wallet.</summary>
public sealed class WalletCardMoneyApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string British = "4000008260000000";
    private const string German = "4000002760003184"; // its bank wants a code
    private const string BritishWithTooLittle = "4000008260003178"; // so does this one, and then it says no

    [Fact]
    public async Task MoneyThatHasNotArrived_IsToldWithTheWallet_UntilItHas()
    {
        using var host = gateway.With(services: services => services.InterceptTheCardNetwork());
        var network = host.CardNetworkOf();
        using var app = host.ClientWith((await host.SignUpAndBeApprovedAsync(NewEmail())).Token);
        (await app.PostAsJsonAsync(At("/v1/wallet/top-ups"), new { amount = "700", currency = "GBP" })).Dispose(); // nobody agreed to this
        await AssertToldAsync(app, "0.00", [], []);

        var waiting = await GiveCardAsync(app, German, "EUR", "2000");
        Assert.Equal("AwaitingCode", waiting.Status);
        await AssertToldAsync(app, "0.00", [waiting], []);
        Assert.Equal("Added", (await TypeCodeAsync(app, waiting)).Status);
        await AssertToldAsync(app, "2000.00", [], []);

        network.Fail(nameof(IPaymentRail.CaptureAsync));
        var approved = await GiveCardAsync(app, British, "GBP", "3000");
        Assert.Equal("UnderWay", approved.Status);
        await AssertToldAsync(app, "2000.00", [approved], []);
        network.Mend(nameof(IPaymentRail.CaptureAsync));
        await SweepAsync(host);
        await AssertToldAsync(app, "5000.00", [], []);

        network.Fail(nameof(IPaymentRail.RefundAsync));
        var sending = await SendBackAsync(app);
        Assert.Equal(["Returning", "Returning"], sending.Parts.Select(part => part.Status));
        await AssertToldAsync(app, "0.00", [], sending.Parts);
        network.FailWhen(nameof(IPaymentRail.RefundAsync), arguments => arguments.Contains($"card_{approved.TopUpId:N}"));
        await SweepAsync(host);
        await AssertToldAsync(app, "0.00", [], [sending.Parts[0]]); // what goes back to the card that paid last, which comes first
        network.Mend(nameof(IPaymentRail.RefundAsync));
        await SweepAsync(host);
        await AssertToldAsync(app, "0.00", [], []);
    }

    [Fact]
    public async Task MoneyThatArrives_WhileTheWalletIsRead_IsNotMissing()
    {
        using var host = gateway.With(services: services =>
        {
            services.InterceptTheCardNetwork();
            services.Intercept<ITopUpStore>();
        });
        using var app = await OpenAsync(host);
        host.CardNetworkOf().Fail(nameof(IPaymentRail.CaptureAsync));
        Assert.Equal("UnderWay", (await GiveCardAsync(app, British, "GBP", "3000")).Status);
        host.CardNetworkOf().Mend(nameof(IPaymentRail.CaptureAsync));

        // It arrives just before it is looked for among what has not arrived. By then the balance must not have been read.
        var store = FaultyStores.ControlOf(host.Services.GetRequiredService<ITopUpStore>());
        store.FailWhen(nameof(ITopUpStore.ListLatestAsync), _ =>
        {
            store.Mend(nameof(ITopUpStore.ListLatestAsync));
            SweepNow(host);
            return false;
        });

        await AssertToldAsync(app, "3000.00", [], []);
    }

    [Fact]
    public async Task ACardThatCameToNothing_IsToldForADay()
    {
        var email = NewEmail();
        using var app = gateway.Host.ClientWith((await gateway.Host.SignUpAndBeApprovedAsync(email)).Token);
        var refused = await TypeCodeAsync(app, await GiveCardAsync(app, BritishWithTooLittle, "GBP", "1000"));
        Assert.Equal(("NotTaken", "INSUFFICIENT_FUNDS"), (refused.Status, refused.Reason!.Code));
        await AssertToldAsync(app, "0.00", [refused], []);

        // Whoever comes back later is told as they sign in.
        gateway.Time.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
        Assert.Equal([refused], (await gateway.Host.SignInToTheWalletAsync(email)).Wallet.CardMoney.TopUps);
        gateway.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty((await gateway.Host.SignInToTheWalletAsync(email)).Wallet.CardMoney.TopUps);
    }

    [Fact]
    public async Task ACardThatCameToNothing_IsNoLongerTold_OnceAnotherWasUsed()
    {
        using var app = await OpenAsync(gateway.Host);
        await TypeCodeAsync(app, await GiveCardAsync(app, BritishWithTooLittle, "GBP", "1000"));

        gateway.Time.Advance(TimeSpan.FromSeconds(1)); // of two cards at the very same moment, neither would be the last
        await AddByCardAsync(app, British, "GBP", "1000");

        await AssertToldAsync(app, "1000.00", [], []);
    }

    [Fact]
    public async Task MoneyThatCouldNotGoIn_IsToldUntilItIsBack_AndForADayAfter()
    {
        using var host = gateway.With(services: services => services.InterceptTheCardNetwork());
        var network = host.CardNetworkOf();
        var email = NewEmail();
        using var before = host.ClientWith((await host.SignUpAndBeApprovedAsync(email)).Token);

        // The bank agrees, the network does not hand the money over at once, and by the time it does the wallet is frozen.
        network.Fail(nameof(IPaymentRail.CaptureAsync));
        network.Fail(nameof(IPaymentRail.RefundAsync));
        var sent = await GiveCardAsync(before, British, "GBP", "4000");
        (await before.PostAsync(At("/v1/wallet/freeze"), content: null)).Dispose();
        network.Mend(nameof(IPaymentRail.CaptureAsync));
        await SweepAsync(host);

        using var app = host.ClientWith((await host.SignInToTheWalletAsync(email)).Token);
        var returning = await ReadAsync(app, sent);
        Assert.Equal(
            ("Returning", new ErrorDetail("WALLET_FROZEN", "Your wallet was frozen in the meantime. All of the money is going back to your card.")),
            (returning.Status, returning.Reason));
        await AssertToldAsync(app, "0.00", [returning], []);

        // Another card meanwhile does not hide it.
        (await app.PostAsync(At("/v1/wallet/unfreeze"), content: null)).Dispose();
        var waiting = await GiveCardAsync(app, German, "EUR", "2000");
        await AssertToldAsync(app, "0.00", [waiting, returning], []);

        network.Mend(nameof(IPaymentRail.RefundAsync));
        await SweepAsync(host);
        await AssertToldAsync(app, "0.00", [waiting], []); // it is back, and no longer the last one
    }

    [Fact]
    public async Task MoneyThatIsBackOnTheCard_IsToldForADayToo()
    {
        using var host = gateway.With(services: services => services.InterceptTheCardNetwork());
        var network = host.CardNetworkOf();
        var email = NewEmail();
        using var before = host.ClientWith((await host.SignUpAndBeApprovedAsync(email)).Token);
        network.Fail(nameof(IPaymentRail.CaptureAsync));
        var sent = await GiveCardAsync(before, British, "GBP", "4000");
        (await before.PostAsync(At("/v1/wallet/freeze"), content: null)).Dispose();
        network.Mend(nameof(IPaymentRail.CaptureAsync));
        await SweepAsync(host);

        var told = Assert.Single((await host.SignInToTheWalletAsync(email)).Wallet.CardMoney.TopUps);
        Assert.Equal((sent.TopUpId, "Returned", "WALLET_FROZEN"), (told.TopUpId, told.Status, told.Reason!.Code));
        gateway.Time.Advance(TimeSpan.FromDays(1));
        Assert.Empty((await host.SignInToTheWalletAsync(email)).Wallet.CardMoney.TopUps);
    }

    [Fact]
    public async Task ACardThatSomebodyGaveUpForAnother_IsNoNews()
    {
        using var host = gateway.With(services: services => services.Intercept<ITopUpStore>());
        using var app = await OpenAsync(host);
        var waiting = await GiveCardAsync(app, German, "EUR", "2000");

        // They take another card, which ends the first. Then the gateway fails, and the other card never gets to its bank.
        var store = FaultyStores.ControlOf(host.Services.GetRequiredService<ITopUpStore>());
        store.FailWhen(nameof(ITopUpStore.SaveAsync), arguments => arguments[0] is TopUp { Status: TopUpStatus.Started });
        using var offering = await app.PostAsJsonAsync(At("/v1/wallet/top-ups"), new { amount = "1000", currency = "GBP" });
        var offer = (await offering.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
        using var failing = await app.PostAsJsonAsync(At($"/v1/wallet/top-ups/{offer.TopUpId}/card"), new WalletCardRequest(British, 12, 2029, "123"));
        Assert.Equal(HttpStatusCode.InternalServerError, failing.StatusCode);

        var ended = await ReadAsync(app, waiting);
        Assert.Equal(("NotTaken", "SUPERSEDED"), (ended.Status, ended.Reason!.Code));
        await AssertToldAsync(app, "0.00", [], []);
    }

    private static async Task<HttpClient> OpenAsync(WebApplicationFactory<Program> host) =>
        host.ClientWith((await host.SignUpAndBeApprovedAsync(NewEmail())).Token);

    private static async Task<WalletTopUpResponse> TypeCodeAsync(HttpClient app, WalletTopUpResponse topUp)
    {
        using var typing = await app.PostAsJsonAsync(At($"/v1/wallet/top-ups/{topUp.TopUpId}/code"), new { code = "123456" });
        typing.EnsureSuccessStatusCode();
        return (await typing.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
    }

    private static async Task<WalletTopUpResponse> ReadAsync(HttpClient app, WalletTopUpResponse topUp) =>
        (await app.GetFromJsonAsync<WalletTopUpResponse>(At($"/v1/wallet/top-ups/{topUp.TopUpId}")))!;

    private static async Task AssertToldAsync(
        HttpClient app, string balance, IEnumerable<WalletTopUpResponse> topUps, IEnumerable<WalletSendBackPartResponse> sendBacks)
    {
        var wallet = (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!;
        Assert.Equal(topUps, wallet.CardMoney.TopUps);
        Assert.Equal(sendBacks, wallet.CardMoney.SendBacks);
        Assert.Equal([new AmountResponse("INR", balance)], wallet.Balances);
    }

    private void SweepNow(WebApplicationFactory<Program> host) => SweepAsync(host).GetAwaiter().GetResult();

    /// <summary>The gateway tries again what it could not do, once that has waited long enough.</summary>
    private async Task SweepAsync(WebApplicationFactory<Program> host)
    {
        gateway.Time.Advance(TimeSpan.FromMinutes(5));
        await host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
        await host.Services.GetRequiredService<SendBackService>().SweepAsync(CancellationToken.None);
    }
}
