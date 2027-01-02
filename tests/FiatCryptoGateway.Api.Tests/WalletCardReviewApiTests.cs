using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Endpoints;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static FiatCryptoGateway.Api.Tests.WalletFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What staff see of the money between people's cards and their wallets, over HTTP.</summary>
public sealed class WalletCardReviewApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string OnItsWay = "/v1/review/wallets/card-money";
    private const string British = "4000008260000000";
    private const string German = "4000002760003184"; // its bank wants a code
    private const string BritishWithTooLittle = "4000008260003178"; // so does this one, and then it says no

    private DateTimeOffset Now => gateway.Time.GetUtcNow();

    [Fact]
    public async Task StaffSee_WhatSomebodyDidWithCards_TheLastFirst_AndWhatTheyWereToldAboutIt()
    {
        var (wallet, app) = await OpenAsync(gateway.Host);
        using var _ = app;
        using var staff = await gateway.Host.SignInReviewerAsync();
        Assert.Empty((await PersonAsync(staff, wallet)).CardMoney);

        var added = await GiveCardAsync(app, British, "GBP", "5000");
        var addedAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        var refused = await GiveCardAsync(app, BritishWithTooLittle, "EUR", "1000");
        var givenAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        (await app.PostAsJsonAsync(At($"/v1/wallet/top-ups/{refused.TopUpId}/code"), new { code = "123456" })).Dispose();
        var refusedAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        await SendBackAsync(app);
        var sentBackAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        using var offering = await app.PostAsJsonAsync(At("/v1/wallet/top-ups"), new { amount = "2000", currency = "USD" });
        var offer = (await offering.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
        gateway.Time.Advance(TimeSpan.FromMinutes(1)); // while they look for their card
        using var giving = await app.PostAsJsonAsync(At($"/v1/wallet/top-ups/{offer.TopUpId}/card"), new WalletCardRequest(German, 12, 2029, "123"));
        var waiting = (await giving.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
        (await app.PostAsJsonAsync(At("/v1/wallet/top-ups"), new { amount = "700", currency = "GBP" })).Dispose(); // nobody agreed to this

        var seen = (await PersonAsync(staff, wallet)).CardMoney;

        Assert.Equal(
            [
                new ReviewCardMoneyResponse(
                    wallet, waiting.TopUpId, "TopUp", "AwaitingCode", "Visa ····3184", "DE", Inr("2000.00"), Inr("40.00"), Inr("7.20"), "83.8983",
                    new AmountResponse("USD", "24.41"), $"card_{waiting.TopUpId:N}", Reason: null, Now, Now, WaitingMinutes: null, Overdue: false),
                new ReviewCardMoneyResponse(
                    wallet, seen[1].Id, "SendBack", "Returned", "Visa ····0000", "GB", Inr("5000.00"), Fee: null, Tax: null, "108.7034",
                    new AmountResponse("GBP", "45.99"), $"card_{added.TopUpId:N}", Reason: null, sentBackAt, sentBackAt, WaitingMinutes: null, Overdue: false),
                new ReviewCardMoneyResponse(
                    wallet, refused.TopUpId, "TopUp", "NotTaken", "Visa ····3178", "GB", Inr("1000.00"), Inr("20.00"), Inr("3.60"), seen[2].Rate,
                    seen[2].OnCard, $"card_{refused.TopUpId:N}",
                    new ErrorDetail("INSUFFICIENT_FUNDS", "There is not enough money on this card. Nothing was taken from your card."),
                    givenAt, refusedAt, WaitingMinutes: null, Overdue: false),
                new ReviewCardMoneyResponse(
                    wallet, added.TopUpId, "TopUp", "Added", "Visa ····0000", "GB", Inr("5000.00"), Inr("100.00"), Inr("18.00"), "106.5508",
                    new AmountResponse("GBP", "48.04"), $"card_{added.TopUpId:N}", Reason: null, addedAt, addedAt, WaitingMinutes: null, Overdue: false),
            ],
            seen);
        Assert.Equal((refused.Rate, refused.Charged), (seen[2].Rate, seen[2].OnCard));
        Assert.Empty(await staff.GetFromJsonAsync<List<ReviewCardMoneyResponse>>(At(OnItsWay)) ?? []); // a card nobody agreed about yet is no money
    }

    [Fact]
    public async Task MoneyOnItsWay_IsListedForStaff_WhatHasWaitedLongestFirst_UntilItArrives()
    {
        using var host = gateway.With(services: services => services.InterceptTheCardNetwork());
        var network = host.CardNetworkOf();
        var (sender, senders) = await OpenAsync(host);
        using var first = senders;
        await AddByCardAsync(first, British, "GBP", "5000");
        var (refused, refuseds) = await OpenAsync(host);
        using var second = refuseds;
        var (adder, adders) = await OpenAsync(host);
        using var third = adders;
        network.Fail(nameof(IPaymentRail.RefundAsync));
        network.Fail(nameof(IPaymentRail.CaptureAsync));

        // Money that is going into a wallet, then money that goes back out of one, and then money that could not go in.
        var adding = await GiveCardAsync(third, British, "GBP", "3000");
        Assert.Equal("UnderWay", adding.Status); // all that the person is told
        var addingAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(10));
        var sending = await SendBackAsync(first);
        Assert.Equal("Returning", sending.Status);
        var sendingAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(10));
        var stuck = await GiveCardAsync(second, British, "GBP", "4000");
        (await second.PostAsync(At("/v1/wallet/freeze"), content: null)).Dispose();
        network.Mend(nameof(IPaymentRail.CaptureAsync));
        network.FailWhen(nameof(IPaymentRail.CaptureAsync), arguments => arguments.Contains($"card_{adding.TopUpId:N}"));
        gateway.Time.Advance(TimeSpan.FromMinutes(5));
        await host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
        var stuckAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(4).Add(TimeSpan.FromSeconds(59)));

        using var staff = await host.SignInReviewerAsync();
        using var reading = await staff.GetAsync(At(OnItsWay));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (reading.StatusCode, reading.Headers.CacheControl!.ToString()));
        var seen = (await reading.Content.ReadFromJsonAsync<List<ReviewCardMoneyResponse>>())!;
        Assert.Equal(
            [
                (adder, "TopUp", "Approved", addingAt, addingAt, 29, false, null),
                (sender, "SendBack", "Returning", sendingAt, sendingAt, 19, false, null),
                (refused, "TopUp", "Returning", stuckAt.AddMinutes(-5), stuckAt, 4, false, "WALLET_FROZEN"),
            ],
            seen.Select(item => (item.WalletId, item.Kind, item.Status, item.AskedAt, item.Since, item.WaitingMinutes!.Value, item.Overdue, item.Reason?.Code)));
        Assert.Equal((adding.TopUpId, stuck.TopUpId), (seen[0].Id, seen[2].Id));
        Assert.Equal("Your wallet was frozen in the meantime. All of the money is going back to your card.", seen[2].Reason!.Message);
        Assert.Equal([seen[1]], (await PersonAsync(staff, sender)).CardMoney.Where(item => item.Kind == "SendBack")); // the same on the person's own page

        gateway.Time.Advance(TimeSpan.FromSeconds(1)); // half an hour for the first, which the alert reports from now on
        Assert.Equal([true, false, false], await LateAsync(host));
        gateway.Time.Advance(TimeSpan.FromMinutes(39).Add(TimeSpan.FromSeconds(59)));
        Assert.Equal([true, false, false], await LateAsync(host));
        gateway.Time.Advance(TimeSpan.FromSeconds(1)); // and an hour for those that go back
        Assert.Equal([true, true, false], await LateAsync(host));
        gateway.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal([true, true, true], await LateAsync(host));
        using var later = await host.SignInReviewerAsync(); // the session before is over
        Assert.True((await PersonAsync(later, sender)).CardMoney[0].Overdue);
        var reported = (await later.GetFromJsonAsync<SystemStatusResponse>(At("/v1/review/system")))!.Alerts.Open;
        Assert.Equal(["Urgent", "Warning", "Warning"], seen.Select(item => Assert.Single(reported, problem => problem.Text.Contains(NameOf(item), StringComparison.Ordinal)).Severity));

        network.Mend(nameof(IPaymentRail.CaptureAsync));
        network.Mend(nameof(IPaymentRail.RefundAsync));
        await host.Services.GetRequiredService<TopUpService>().SweepAsync(CancellationToken.None);
        await host.Services.GetRequiredService<SendBackService>().SweepAsync(CancellationToken.None);
        Assert.Empty(await later.GetFromJsonAsync<List<ReviewCardMoneyResponse>>(At(OnItsWay)) ?? []);
        Assert.Equal(["Returned", "Added"], (await PersonAsync(later, sender)).CardMoney.Select(item => item.Status));

        static string NameOf(ReviewCardMoneyResponse item) => $"wallet {item.WalletId.ToString("N")[..8].ToUpperInvariant()} ";
    }

    [Fact]
    public async Task OnlyStaff_SeeIt()
    {
        var (_, app) = await OpenAsync(gateway.Host);
        using var person = app;
        using var merchant = gateway.Host.ClientWith(GatewayApiFactory.ClientAKey);
        using var nobody = gateway.Host.CreateClient();

        foreach (var (who, status) in new[]
        {
            (person, HttpStatusCode.Forbidden),
            (merchant, HttpStatusCode.Forbidden),
            (nobody, HttpStatusCode.Unauthorized),
        })
        {
            using var asking = await who.GetAsync(At(OnItsWay));
            Assert.Equal(status, asking.StatusCode);
        }
    }

    [Fact]
    public async Task OfAllThatIsOnItsWay_StaffSeeAsMuchAsFits_WhatHasWaitedLongestFirst()
    {
        using var host = gateway.With(services: services => services.InterceptTheCardNetwork());
        var (wallet, app) = await OpenAsync(host);
        app.Dispose();
        host.CardNetworkOf().Fail(nameof(IPaymentRail.RefundAsync));
        var topUps = host.Services.GetRequiredService<TopUpService>();
        var sendBacks = host.Services.GetRequiredService<SendBackService>();
        var card = new CardInput(British, 12, 2029, "123", null);
        var times = new List<(string Kind, DateTimeOffset Since)>();
        for (var number = 0; number < (WalletReviewView.MostOnItsWay / 2) + 10; number++)
        {
            gateway.Time.Advance(TimeSpan.FromHours(3)); // ten cards a day at most
            var added = await topUps.PayAsync(wallet, (await topUps.OfferAsync(wallet, 500m, "GBP", CancellationToken.None)).TopUpId, card, CancellationToken.None);
            await LeaveOnItsWayAsync(added);
            times.Add(("TopUp", Now));
            gateway.Time.Advance(TimeSpan.FromMinutes(1));
            await sendBacks.ConfirmAsync(wallet, (await sendBacks.OfferAsync(wallet, CancellationToken.None)).OfferId, CancellationToken.None);
            times.Add(("SendBack", Now));
        }

        using var staff = await host.SignInReviewerAsync();
        var seen = (await staff.GetFromJsonAsync<List<ReviewCardMoneyResponse>>(At(OnItsWay)))!;

        Assert.Equal(200, seen.Count);
        Assert.Equal(times.Take(200), seen.Select(item => (item.Kind, item.Since)));

        // Somebody else paid as much with the same card, and it has not got to their wallet yet.
        async Task LeaveOnItsWayAsync(TopUp paid)
        {
            var store = host.Services.GetRequiredService<ITopUpStore>();
            var offer = await store.OfferAsync(TopUp.Offer(Guid.NewGuid(), paid.Cost, Now, TimeSpan.FromMinutes(10)), CancellationToken.None);
            var started = await store.SaveAsync(offer.PayWith(paid.Card!.Instrument, Now, TimeSpan.FromMinutes(10)), entry: null, CancellationToken.None);
            await store.SaveAsync(started.Approve($"card_{offer.TopUpId:N}", Now), entry: null, CancellationToken.None);
        }
    }

    [Fact]
    public async Task MoneyThatMovedAMomentAgo_ByTheClockOfAnotherCopy_HasNotWaited()
    {
        var (wallet, app) = await OpenAsync(gateway.Host);
        using var _ = app;
        await GiveCardAsync(app, British, "GBP", "1000");
        var topUp = Assert.Single(await gateway.Host.Services.GetRequiredService<ITopUpStore>().ListLatestAsync(wallet, 1, CancellationToken.None));
        var onItsWay = topUp with { Status = TopUpStatus.Taken };

        var seen = ReviewCardMoneyResponse.From(onItsWay, topUp.Since.AddMinutes(-3), new AlertOptions());

        Assert.Equal(0, seen.WaitingMinutes);
    }

    [Fact]
    public async Task OfSomebodyWhoDidALot_StaffSeeTheLastOnly()
    {
        using var host = gateway.With();
        var (wallet, app) = await OpenAsync(host);
        app.Dispose();
        var topUps = host.Services.GetRequiredService<TopUpService>();
        var sendBacks = host.Services.GetRequiredService<SendBackService>();
        var card = new CardInput(British, 12, 2029, "123", null);
        for (var number = 0; number < WalletReviewView.MostOfOnePerson; number++)
        {
            gateway.Time.Advance(TimeSpan.FromHours(3)); // ten cards a day at most
            await topUps.PayAsync(wallet, (await topUps.OfferAsync(wallet, 500m, "GBP", CancellationToken.None)).TopUpId, card, CancellationToken.None);
            gateway.Time.Advance(TimeSpan.FromMinutes(1));
            await sendBacks.ConfirmAsync(wallet, (await sendBacks.OfferAsync(wallet, CancellationToken.None)).OfferId, CancellationToken.None);
        }

        using var staff = await host.SignInReviewerAsync();
        var seen = (await PersonAsync(staff, wallet)).CardMoney;

        Assert.Equal(WalletReviewView.MostOfOnePerson, seen.Count);
        Assert.Equal(("SendBack", Now), (seen[0].Kind, seen[0].AskedAt));
        Assert.All(seen.Chunk(2), pair => Assert.Equal(("SendBack", "TopUp", pair[0].AskedAt.AddMinutes(-1)), (pair[0].Kind, pair[1].Kind, pair[1].AskedAt)));
        Assert.Equal(seen.OrderByDescending(item => item.AskedAt), seen);
    }

    private static AmountResponse Inr(string amount) => new("INR", amount);

    private static async Task<(Guid WalletId, HttpClient App)> OpenAsync(WebApplicationFactory<Program> host)
    {
        var signedIn = await host.SignUpAndBeApprovedAsync(NewEmail());
        return (signedIn.Wallet.WalletId, host.ClientWith(signedIn.Token));
    }

    private static async Task<ReviewWalletPersonResponse> PersonAsync(HttpClient staff, Guid walletId) =>
        (await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(walletId))))!;

    private static async Task<IEnumerable<bool>> LateAsync(WebApplicationFactory<Program> host)
    {
        using var staff = await host.SignInReviewerAsync();
        return (await staff.GetFromJsonAsync<List<ReviewCardMoneyResponse>>(At(OnItsWay)))!.Select(item => item.Overdue);
    }
}
