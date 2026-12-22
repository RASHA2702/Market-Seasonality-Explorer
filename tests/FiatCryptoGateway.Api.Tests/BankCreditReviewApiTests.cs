using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Endpoints;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// The reviewer's view of the money that arrived by bank transfer: what the gateway has not finished with, and what it sent back
/// lately. Each test has a gateway of its own, because the lists show every merchant's money.
/// </summary>
public sealed class BankCreditReviewApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly Asset Rupees = SandboxAssets.CreateCatalog().Get(AssetId.Fiat("INR"));

    [Fact]
    public async Task AReviewer_SeesTheMoneyNotFinishedWith_TheMoneyThatArrivedFirstFirst_WithWhoseItIsAndHowLongItHasWaited()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock, settings: new() { ["Gateway:ApiKeys:Clients:0:DisplayName"] = "Acme Books" }, services: services => services.Intercept<IBankCreditStore>());
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var credits = host.Services.GetRequiredService<IBankCreditStore>();
        // The bank takes the money back, but saving that it did fails, so it stays to be sent back.
        FaultyStores.ControlOf(credits).FailWhen("SaveAsync", arguments => ((BankCredit)arguments[0]!).Status == BankCreditStatus.Returned);
        var wrong = await SendAsync(merchant, order.OrderId, """{ "amount": 9999.50 }""");
        // Money for an account that is none of ours, which the bank got an hour before and the gateway has only now recorded.
        var stray = BankCredit.Receive(
            Guid.NewGuid(), "BANK-STRAY-1", "1234567890123456", new Money(5m, Rupees), TransferNetwork.Neft, "A Sender xxxx9999", Start.AddHours(-1), Start);
        await credits.AddIfNewAsync(stray, None);
        clock.Advance(TimeSpan.FromMinutes(31));
        using var reviewer = await host.SignInReviewerAsync();

        var waiting = await ListAsync(reviewer, "/v1/review/bank-credits");

        Assert.Equal(2, waiting.Length);
        var (unlooked, held) = (waiting[0], waiting[1]);
        Assert.Equal(
            (stray.CreditId, "BANK-STRAY-1", "Received", (string?)null, "5.00", "INR", "Neft"),
            (unlooked.CreditId, unlooked.BankReference, unlooked.Status, unlooked.ReturnReason, unlooked.Amount, unlooked.Currency, unlooked.Network));
        Assert.Equal(("A Sender xxxx9999", "1234567890123456"), (unlooked.SenderLabel, unlooked.AccountNumber));
        Assert.Equal(((string?)null, (string?)null, (Guid?)null), (unlooked.Merchant, unlooked.MerchantName, unlooked.OrderId));
        Assert.Equal((Start.AddHours(-1), 31, true), (unlooked.ReceivedAt, unlooked.WaitingMinutes, unlooked.Overdue)); // a stuck payment's 30 minutes

        var recorded = (await credits.FindAsync(held.CreditId, None))!;
        Assert.Equal((recorded.BankCreditId, "ToReturn", BankCreditReturnReasons.WrongAmount, "9999.50"), (held.BankReference, held.Status, held.ReturnReason, held.Amount));
        Assert.Equal((wrong.AccountNumber, "Sandbox test account", "Imps"), (held.AccountNumber, held.SenderLabel, held.Network));
        Assert.Equal(("client-a", "Acme Books", order.OrderId), (held.Merchant, held.MerchantName, held.OrderId));
        Assert.Equal((Start, 31, false), (held.ReceivedAt, held.WaitingMinutes, held.Overdue));       // money to go back has a refund's 60 minutes
        Assert.Equal(((string?)null, (DateTimeOffset?)null), (held.ReturnReference, held.ReturnedAt));
        Assert.Empty(await ListAsync(reviewer, "/v1/review/bank-credits/returned"));
    }

    [Fact]
    public async Task MoneyToBeSentBack_IsOverdueOnceItHasWaitedARefundsTime()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock, settings: new() { ["Gateway:Alerts:RefundPendingAfterMinutes"] = "10" }, services: services => services.Intercept<IBankCreditStore>());
        using var merchant = Client(host, GatewayApiFactory.ClientBKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var credits = host.Services.GetRequiredService<IBankCreditStore>();
        FaultyStores.ControlOf(credits).FailWhen("SaveAsync", arguments => ((BankCredit)arguments[0]!).Status == BankCreditStatus.Returned);
        await SendAsync(merchant, order.OrderId, """{ "amount": 9999 }""");
        using var reviewer = await host.SignInReviewerAsync();

        clock.Advance(TimeSpan.FromMinutes(9));
        var before = Assert.Single(await ListAsync(reviewer, "/v1/review/bank-credits"));
        clock.Advance(TimeSpan.FromMinutes(1));
        var after = Assert.Single(await ListAsync(reviewer, "/v1/review/bank-credits"));

        Assert.Equal((9, false, "client-b", "client-b"), (before.WaitingMinutes, before.Overdue, before.Merchant, before.MerchantName));
        Assert.Equal((10, true), (after.WaitingMinutes, after.Overdue));
    }

    [Fact]
    public async Task MoneySentBack_IsListedForReviewers_TheOneSentBackLastFirst_WithTheBanksReference()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        await SendAsync(merchant, order.OrderId, """{ "amount": 1 }""");
        clock.Advance(TimeSpan.FromMinutes(2));
        await SendAsync(merchant, order.OrderId, """{ "amount": 2 }""");
        using var reviewer = await host.SignInReviewerAsync();

        var returned = await ListAsync(reviewer, "/v1/review/bank-credits/returned");

        Assert.Equal(["2.00", "1.00"], returned.Select(credit => credit.Amount));
        Assert.All(returned, credit => Assert.Equal(("Returned", BankCreditReturnReasons.WrongAmount, "client-a", order.OrderId, false), (credit.Status, credit.ReturnReason, credit.Merchant, credit.OrderId, credit.Overdue)));
        Assert.Equal((Start.AddMinutes(2), 0), (returned[0].ReturnedAt, returned[0].WaitingMinutes));
        Assert.All(returned, credit => Assert.StartsWith("SBXRET-", credit.ReturnReference, StringComparison.Ordinal));
        Assert.Empty(await ListAsync(reviewer, "/v1/review/bank-credits"));

        // Sent back, the money waits no more, however long ago it was.
        clock.Advance(TimeSpan.FromMinutes(90));
        using var again = await host.SignInReviewerAsync();
        var later = await ListAsync(again, "/v1/review/bank-credits/returned");
        Assert.Equal([(0, false), (0, false)], later.Select(credit => (credit.WaitingMinutes, credit.Overdue)));
    }

    [Theory]
    [InlineData("/v1/review/bank-credits")]
    [InlineData("/v1/review/bank-credits/returned")]
    public async Task OnlyAReviewer_CanSeeTheMoney(string path)
    {
        using var host = Host(new ManualTimeProvider(Start));
        using var anyone = host.CreateClient();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);

        using var anonymous = await anyone.GetAsync(new Uri(path, UriKind.Relative));
        using var asMerchant = await merchant.GetAsync(new Uri(path, UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains(asMerchant.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    [Fact]
    public async Task TheListsAreShort_SoAFloodCannotSwampThePage()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        var credits = host.Services.GetRequiredService<IBankCreditStore>();
        for (var index = 0; index <= BankTransferEndpoints.ReviewUnfinishedLimit; index++)
        {
            await credits.AddIfNewAsync(
                BankCredit.Receive(Guid.NewGuid(), $"BANK-{index}", "1234567890123456", new Money(1m, Rupees), TransferNetwork.Imps, null, Start.AddSeconds(index), Start),
                None);
        }

        using var reviewer = await host.SignInReviewerAsync();

        var waiting = await ListAsync(reviewer, "/v1/review/bank-credits");

        Assert.Equal(200, waiting.Length);
        Assert.Equal("BANK-0", waiting[0].BankReference);
        Assert.Equal("BANK-199", waiting[^1].BankReference);

        // The money sent back is cut shorter still: the latest 50 of it.
        for (var index = 0; index <= BankTransferEndpoints.ReviewReturnedLimit; index++)
        {
            var sent = BankCredit.Receive(Guid.NewGuid(), $"SENT-{index}", "1234567890123456", new Money(1m, Rupees), TransferNetwork.Imps, null, Start, Start);
            await credits.AddIfNewAsync(sent, None);
            sent.Hold(BankCreditReturnReasons.UnknownReference, null, Start);
            await credits.SaveAsync(sent, [], None);
            sent.MarkReturned($"RET-{index}", Start.AddSeconds(index), Start.AddSeconds(index));
            await credits.SaveAsync(sent, [], None);
        }

        var returned = await ListAsync(reviewer, "/v1/review/bank-credits/returned");

        Assert.Equal(50, returned.Length);
        Assert.Equal(("RET-50", "RET-1"), (returned[0].ReturnReference, returned[^1].ReturnReference));
    }

    // --------------------------------------------------------------------------------------------------------------------

    private WebApplicationFactory<Program> Host(
        ManualTimeProvider clock, Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", "Processor");
            foreach (var (key, value) in settings ?? [])
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(collection =>
            {
                collection.AddSingleton<TimeProvider>(clock);
                services?.Invoke(collection);
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static async Task<SandboxBankTransferResponse> SendAsync(HttpClient merchant, Guid orderId, string body)
    {
        using var response = await merchant.PostAsync(
            new Uri($"/v1/sandbox/orders/{orderId}/bank-transfer", UriKind.Relative), new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SandboxBankTransferResponse>())!;
    }

    private static async Task<ReviewBankCreditResponse[]> ListAsync(HttpClient reviewer, string path) =>
        (await reviewer.GetFromJsonAsync<ReviewBankCreditResponse[]>(new Uri(path, UriKind.Relative)))!;
}
