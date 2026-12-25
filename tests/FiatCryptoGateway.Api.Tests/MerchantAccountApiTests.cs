using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static FiatCryptoGateway.Api.Tests.DisputeFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// A merchant reads what the gateway holds for it and what it owes, and a statement of both, over HTTP, after paying, refunding and
/// disputing real orders through the hosted page and the sandbox card network.
/// </summary>
public sealed class MerchantAccountApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly Uri BalanceUri = new("/v1/balance", UriKind.Relative);

    [Fact]
    public async Task ACompletedCardPayment_IsFiveRowsInTheStatement_ThatAgreeWithTheOrdersOwnLedger_AndNothingIsWaitingOrOwed()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);
        var ledger = await LedgerAsync(merchant, order.OrderId);
        var purchase = ledger.Single(entry => entry.Kind == "CRYPTO_PURCHASED");
        var sent = ledger.Single(entry => entry.Kind == "CRYPTO_SENT");

        var balance = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        var statement = await StatementAsync(merchant);

        Assert.Empty(balance.WaitingToSettle);
        Assert.Empty(balance.OwedToGateway);
        Assert.Equal(factory.Time.GetUtcNow(), balance.AsOf);
        var gross = Line(purchase, "liabilities:payable_to_merchants", "Credit");
        var networkFee = Line(sent, "revenue:network_fee_recovery", "Credit");
        Assert.Equal(("INR", "150.00"), (Line(purchase, "revenue:service_fees", "Credit").Asset, Line(purchase, "revenue:service_fees", "Credit").Amount));
        Assert.Equal(
            [
                ("ServiceFee", "CRYPTO_PURCHASED", "INR", "150.00"),
                ("Gst", "CRYPTO_PURCHASED", "INR", "27.00"),
                ("SettlementDue", "CRYPTO_PURCHASED", gross.Asset, gross.Amount),
                ("SettlementSent", "CRYPTO_SENT", gross.Asset, gross.Amount),
                ("NetworkFee", "CRYPTO_SENT", networkFee.Asset, networkFee.Amount),
            ],
            statement.Movements.Select(movement => (movement.Type, movement.Kind, movement.Asset, movement.Amount)));
        Assert.Equal(
            [purchase.EntryId, purchase.EntryId, purchase.EntryId, sent.EntryId, sent.EntryId],
            statement.Movements.Select(movement => movement.EntryId));
        Assert.All(statement.Movements, movement => Assert.Equal((order.OrderId, factory.Time.GetUtcNow()), (movement.OrderId, movement.At)));
        Assert.Equal(
            ["SettlementDue", "SettlementSent", "ServiceFee", "Gst", "NetworkFee"],
            statement.Totals.Select(total => total.Type));
        Assert.All(statement.Totals, total => Assert.Equal(1, total.Count));
        Assert.Equal(("Asia/Kolkata", 5, 0, 100, false), (statement.TimeZone, statement.MovementCount, statement.Skip, statement.Limit, statement.HasMore));
        Assert.Empty(statement.Opening.OwedToGateway);
        Assert.Empty(statement.Closing.WaitingToSettle);
    }

    [Fact]
    public async Task ARefundAndADispute_AreWhatTheMerchantOwes_UntilTheMerchantWinsTheDispute()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);
        using (var refund = await PostRefundAsync(merchant, order.OrderId, """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var afterRefund = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        using var disputed = await DisputeAsync(merchant, order.OrderId, null);
        var dispute = await ReadAsync(disputed);
        var afterDispute = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        using (var answered = await AnswerAsync(merchant, dispute.DisputeId, """{ "text": "Delivered and signed for." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        }

        using (var won = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Won" }"""))
        {
            Assert.Equal(HttpStatusCode.OK, won.StatusCode);
        }

        var afterWin = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        var statement = await StatementAsync(merchant);

        Assert.Equal([new AmountResponse("INR", "2500.00")], afterRefund.OwedToGateway);
        Assert.Equal([new AmountResponse("INR", "10000.00")], afterDispute.OwedToGateway);  // 2,500 refunded and the 7,500 left disputed
        Assert.Equal([new AmountResponse("INR", "2500.00")], afterWin.OwedToGateway);       // the dispute was won: the refund is still owed
        Assert.Equal(
            [
                ("Refund", "INR", "2500.00", 1),
                ("Chargeback", "INR", "7500.00", 1),
                ("ChargebackReversed", "INR", "7500.00", 1),
            ],
            statement.Totals
                .Where(total => total.Type is "Refund" or "Chargeback" or "ChargebackReversed")
                .Select(total => (total.Type, total.Asset, total.Amount, total.Count)));
        Assert.Equal([new AmountResponse("INR", "2500.00")], statement.Closing.OwedToGateway);
        Assert.Empty(statement.Opening.OwedToGateway);
    }

    [Fact]
    public async Task WhatTheMerchantOwes_IsTakenOutOfItsNextSettlement_AndTheOrderAndTheStatementSaySo()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var first = await CardPaidOrderAsync(host, merchant);
        using (var refund = await PostRefundAsync(merchant, first.OrderId, """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var order = await CardPaidOrderAsync(host, merchant);

        var setOff = order.SetOff!;
        var destination = decimal.Parse(order.DestinationAmount, CultureInfo.InvariantCulture);
        var taken = decimal.Parse(setOff.Taken, CultureInfo.InvariantCulture);
        Assert.Equal(("INR", "2500.00"), (setOff.OwedCurrency, setOff.OwedRepaid));
        Assert.True(taken > 0m);
        Assert.Equal(destination - taken, decimal.Parse(setOff.AmountSent, CultureInfo.InvariantCulture));
        Assert.Null(first.SetOff); // nothing was owed when the first order was paid
        var balance = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        Assert.Empty(balance.OwedToGateway);
        Assert.Empty(balance.WaitingToSettle);
        var statement = await StatementAsync(merchant);
        Assert.Equal(
            [("SettlementSetOff", "SETTLEMENT_SET_OFF", order.DestinationAsset, setOff.Taken), ("OwedRepaid", "SETTLEMENT_SET_OFF", "INR", "2500.00")],
            statement.Movements.Where(movement => movement.Kind == "SETTLEMENT_SET_OFF").Select(movement => (movement.Type, movement.Kind, movement.Asset, movement.Amount)));
        Assert.DoesNotContain(statement.Totals, total => total.Type == "Other");
    }

    [Fact]
    public async Task ADisputeWonAfterItsAmountWasTakenOutOfAPayout_LeavesTheGatewayOwingTheMerchant_WhichGoesTowardsWhatItOwesNext()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var disputed = await CardPaidOrderAsync(host, merchant);
        using var opened = await DisputeAsync(merchant, disputed.OrderId, """{ "amount": "2500.00" }""");
        var dispute = await ReadAsync(opened);
        using (var answered = await AnswerAsync(merchant, dispute.DisputeId, """{ "text": "Delivered and signed for." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        }

        var next = await CardPaidOrderAsync(host, merchant);                                // its payout pays the 2,500 while the network still decides
        var beforeTheRuling = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        using (var won = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Won" }"""))
        {
            Assert.Equal(HttpStatusCode.OK, won.StatusCode);
        }

        var afterTheRuling = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        var statement = await StatementAsync(merchant);
        using var reviewer = await host.SignInReviewerAsync();
        var owing = await reviewer.GetFromJsonAsync<OwingMerchantResponse[]>(new Uri("/v1/review/merchants/owing", UriKind.Relative));
        var owedInTurn = new List<string>();
        foreach (var amount in new[] { "1000.00", "2000.00" })
        {
            using var refund = await PostRefundAsync(merchant, next.OrderId, $$"""{ "amount": "{{amount}}", "currency": "INR", "reason": "Item returned." }""");
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
            owedInTurn.Add(Assert.Single((await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!.OwedToGateway).Amount);
        }

        Assert.Equal("2500.00", next.SetOff!.OwedRepaid);
        Assert.Empty(beforeTheRuling.OwedToGateway);
        Assert.Equal([new AmountResponse("INR", "-2500.00")], afterTheRuling.OwedToGateway); // the gateway has it, and it is the merchant's
        Assert.Equal(afterTheRuling.OwedToGateway, statement.Closing.OwedToGateway);
        Assert.Empty(owing!);                                                                // staff see who owes the gateway, not whom it owes
        Assert.Equal(["-1500.00", "500.00"], owedInTurn);
    }

    [Fact]
    public async Task WhatTheMerchantOwes_IsTakenOutOfItsNextPaymentInStablecoins_AndThePaymentAndTheStatementSaySo()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var first = await CardPaidOrderAsync(host, merchant);
        using (var refund = await PostRefundAsync(merchant, first.OrderId, """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var payment = await CryptoPaidPaymentAsync(merchant);

        var setOff = payment.SetOff!;
        Assert.Equal("Completed", payment.Status);
        Assert.Equal(("INR", "2500.00", "29.500000", "84.911400"), (setOff.OwedCurrency, setOff.OwedRepaid, setOff.Taken, setOff.AmountSent));
        Assert.Equal("114.411400", payment.Terms.SettlementAmount); // what the payment's terms promised stays whole; the set-off says what was taken from it
        Assert.Equal("84.911400", payment.Settlement!.Amount);       // and what was really sent
        var balance = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        Assert.Empty(balance.OwedToGateway);
        Assert.Empty(balance.WaitingToSettle);
        var statement = await StatementAsync(merchant);
        Assert.Equal(
            [("SettlementSetOff", "SETTLEMENT_SET_OFF", "USDC@ethereum", "29.500000"), ("OwedRepaid", "SETTLEMENT_SET_OFF", "INR", "2500.00")],
            statement.Movements.Where(movement => movement.Kind == "SETTLEMENT_SET_OFF").Select(movement => (movement.Type, movement.Kind, movement.Asset, movement.Amount)));
        Assert.DoesNotContain(statement.Totals, total => total.Type == "Other");
        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/crypto-payments/{payment.PaymentId}/ledger", UriKind.Relative)))!;
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "SETTLEMENT_SET_OFF", "CRYPTO_SENT"], ledger.Select(entry => entry.Kind));
    }

    [Fact]
    public async Task APaymentInStablecoinsTakenWhole_IsCompletedWithNothingSent_AndSaysSo()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var first = await CardPaidOrderAsync(host, merchant);
        using (var refund = await PostRefundAsync(merchant, first.OrderId, """{ "amount": "10000.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var payment = await CryptoPaidPaymentAsync(merchant, 5_000m);

        Assert.Equal("Completed", payment.Status);
        Assert.Null(payment.Settlement); // nothing went to the merchant's wallet
        var setOff = payment.SetOff!;
        Assert.Equal((payment.Terms.SettlementAsset, payment.Terms.SettlementAmount, "0.000000"), (payment.PayAsset, setOff.Taken, setOff.AmountSent));
        var last = payment.Events[^1];
        Assert.Equal(("ReadyToSettle", "Completed", "SETTLED_BY_SET_OFF"), (last.From, last.To, last.Reason));
        var owed = Assert.Single((await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!.OwedToGateway);
        Assert.Equal("INR", owed.Asset);
        Assert.Equal(10_000m - decimal.Parse(setOff.OwedRepaid, CultureInfo.InvariantCulture), decimal.Parse(owed.Amount, CultureInfo.InvariantCulture));
        var ledger = (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/crypto-payments/{payment.PaymentId}/ledger", UriKind.Relative)))!;
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "SETTLEMENT_SET_OFF", "SETTLEMENT_CLOSED"], ledger.Select(entry => entry.Kind));
    }

    [Fact]
    public async Task APaymentInStablecoinsOfAMerchantThatOwesNothing_ShowsNoSetOff_AndTheWholeSettlementIsSent()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        await CardPaidOrderAsync(host, merchant); // paid in full and never refunded; it also gives the merchant its settlement wallet

        var payment = await CryptoPaidPaymentAsync(merchant);

        Assert.Null(payment.SetOff); // the settlement was checked for a debt and none was found: nothing to show, not a set-off of nothing
        Assert.Equal("Completed", payment.Status);
        Assert.Equal(payment.Terms.SettlementAmount, payment.Settlement!.Amount); // nothing was kept back
    }

    [Fact]
    public async Task EachMerchantSeesOnlyItsOwnPayments_AndTheReviewerSeesWhetherTheMerchantsAddUpToTheLedger()
    {
        using var host = Host();
        using var a = Client(host, GatewayApiFactory.ClientAKey);
        using var b = Client(host, GatewayApiFactory.ClientBKey);
        using var reviewer = await host.SignInReviewerAsync();
        var orderA = await CardPaidOrderAsync(host, a);
        var orderB = await CardPaidOrderAsync(host, b);
        using (var refund = await PostRefundAsync(a, orderA.OrderId, """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var statementA = await StatementAsync(a);
        var statementB = await StatementAsync(b);
        var clean = (await reviewer.GetFromJsonAsync<LedgerBalancesResponse>(new Uri("/v1/review/ledger/balances", UriKind.Relative)))!;

        Assert.All(statementA.Movements, movement => Assert.Equal(orderA.OrderId, movement.OrderId));
        Assert.All(statementB.Movements, movement => Assert.Equal(orderB.OrderId, movement.OrderId));
        Assert.Equal((6, 5), (statementA.MovementCount, statementB.MovementCount)); // A's five and its refund; B's five
        Assert.Equal([new AmountResponse("INR", "2500.00")], (await a.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!.OwedToGateway);
        Assert.Empty((await b.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!.OwedToGateway); // each is told its own balance
        Assert.True(clean.BalancedPerAsset);
        Assert.True(clean.MerchantsAddUp);
        Assert.Empty(clean.UnattributedEntries);

        // A line on a merchant's account that belongs to no payment is a mistake in the books: the reviewer is told, no merchant sees it.
        var inr = host.Services.GetRequiredService<AssetCatalog>().Get(AssetId.Parse("INR"));
        var amount = new Money(5m, inr);
        var stray = new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing("test", inr.Id), amount)
            .Credit(LedgerAccount.PayableToMerchants(inr.Id), amount)
            .Build("TEST_ENTRY", null, factory.Time.GetUtcNow());
        await host.Services.GetRequiredService<ILedgerStore>().AppendAsync(stray, CancellationToken.None);

        var unclean = (await reviewer.GetFromJsonAsync<LedgerBalancesResponse>(new Uri("/v1/review/ledger/balances", UriKind.Relative)))!;

        Assert.True(unclean.BalancedPerAsset);
        Assert.False(unclean.MerchantsAddUp);
        Assert.Equal([stray.EntryId], unclean.UnattributedEntries);
        Assert.Equal(6, (await StatementAsync(a)).MovementCount);
        Assert.Empty((await a.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!.WaitingToSettle);
    }

    [Fact]
    public async Task TheReviewerSeesTheMerchantsThatOweTheGateway_WithWhatEachOwesAndSinceWhen_AndNoMerchantCanReadIt()
    {
        using var host = Host();
        using var a = Client(host, GatewayApiFactory.ClientAKey);
        using var b = Client(host, GatewayApiFactory.ClientBKey);
        using var reviewer = await host.SignInReviewerAsync();
        var orderA = await CardPaidOrderAsync(host, a);
        var orderB = await CardPaidOrderAsync(host, b);
        var uri = new Uri("/v1/review/merchants/owing", UriKind.Relative);
        Assert.Empty((await reviewer.GetFromJsonAsync<List<OwingMerchantResponse>>(uri))!); // paid in full, nobody owes anything

        using (var refund = await PostRefundAsync(b, orderB.OrderId, """{ "amount": "1000.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var bSince = factory.Time.GetUtcNow();
        factory.Time.Advance(TimeSpan.FromMinutes(10)); // client-a owes later; short of the reviewer's 30 idle minutes, so the session stays
        using (var refund = await PostRefundAsync(a, orderA.OrderId, """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var aSince = factory.Time.GetUtcNow();
        var owing = (await reviewer.GetFromJsonAsync<List<OwingMerchantResponse>>(uri))!;

        Assert.Equal(["client-b", "client-a"], owing.Select(merchant => merchant.ClientId)); // the one that has owed longest first
        Assert.Equal(["client-b", "client-a"], owing.Select(merchant => merchant.Merchant));
        Assert.Equal([bSince, aSince], owing.Select(merchant => merchant.OwingSince));
        Assert.Equal(
            [new MerchantDebtResponse(new AmountResponse("INR", "1000.00"), bSince), new MerchantDebtResponse(new AmountResponse("INR", "2500.00"), aSince)],
            owing.Select(merchant => Assert.Single(merchant.Debts)));
        Assert.All(owing, merchant => Assert.Equal((null, true), (merchant.NextSettlementAt, merchant.NothingWaiting))); // paid in full: nothing waits to take it from

        using var asMerchant = await a.GetAsync(uri);
        using var anonymous = host.CreateClient();
        using var withoutKey = await anonymous.GetAsync(uri);
        Assert.Equal(HttpStatusCode.Forbidden, asMerchant.StatusCode);   // the debts of all merchants are for a reviewer
        Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);

        await CardPaidOrderAsync(host, a); // its settlement takes what client-a owed
        Assert.Equal(["client-b"], (await reviewer.GetFromJsonAsync<List<OwingMerchantResponse>>(uri))!.Select(merchant => merchant.ClientId));
    }

    [Fact]
    public async Task TheReviewersList_NamesTheMerchant_ShowsEachDebtWithItsOwnStart_AndWhenTheMerchantsWaitingPaymentFallsDue()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", "Processor");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", "Acme Books");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:Mode", "Daily"); // client-a is paid once a day, a day after the cut-off
            builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:CutOff", "18:00");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:DelayDays", "1");
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);

        // A first payment waits for its day, is paid out and is then refunded: the merchant owes rupees from that moment.
        var first = await CardPaidOrderAsync(host, merchant, confirm: false);
        var due = (await merchant.GetFromJsonAsync<OrderResponse>(new Uri($"/v1/orders/{first.OrderId}", UriKind.Relative)))!.SettlementDueAt!.Value;
        clock.Advance(due - clock.GetUtcNow());
        await host.Services.GetRequiredService<Application.OnRamp.OnRampService>().ProcessPendingOrdersAsync(CancellationToken.None);
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{first.OrderId}/confirm", new { });
        using (var refund = await PostRefundAsync(merchant, first.OrderId, """{ "amount": "2500.00", "currency": "INR", "reason": "Item returned." }"""))
        {
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        }

        var rupeesSince = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromDays(3));
        var dollarsSince = clock.GetUtcNow();
        await PostDebtAsync(host, first.OrderId, new Money(12.5m, host.Services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("USD"))), dollarsSince); // dollars, three days later
        var second = await CardPaidOrderAsync(host, merchant, confirm: false); // a payment now waits for its day: what a debt will be taken from
        var secondDue = (await merchant.GetFromJsonAsync<OrderResponse>(new Uri($"/v1/orders/{second.OrderId}", UriKind.Relative)))!.SettlementDueAt;
        using var reviewer = await host.SignInReviewerAsync();

        var owing = Assert.Single((await reviewer.GetFromJsonAsync<List<OwingMerchantResponse>>(new Uri("/v1/review/merchants/owing", UriKind.Relative)))!);

        Assert.Equal(("client-a", "Acme Books"), (owing.ClientId, owing.Merchant));
        Assert.Equal(rupeesSince, owing.OwingSince); // since its oldest debt
        Assert.Equal(
            [new MerchantDebtResponse(new AmountResponse("INR", "2500.00"), rupeesSince), new MerchantDebtResponse(new AmountResponse("USD", "12.50"), dollarsSince)],
            owing.Debts);
        Assert.NotNull(secondDue);
        Assert.Equal((secondDue, false), (owing.NextSettlementAt, owing.NothingWaiting));
    }

    [Fact]
    public async Task APeriodAndAPage_AreAskedForInTheQuery()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        await CardPaidOrderAsync(host, merchant);
        var today = TodayInIndia();

        var page = await StatementAsync(merchant, $"?from={today}&to={today}&skip=1&limit=2");
        var yesterday = await StatementAsync(merchant, $"?from={Days(today, -1)}&to={Days(today, -1)}");
        var defaults = await StatementAsync(merchant);

        Assert.Equal((today, today, 1, 2, 5, true), (page.From, page.To, page.Skip, page.Limit, page.MovementCount, page.HasMore));
        Assert.Equal(["Gst", "SettlementDue"], page.Movements.Select(movement => movement.Type));
        Assert.Equal(("5", "5"), (page.Totals.Sum(total => total.Count).ToString(CultureInfo.InvariantCulture), defaults.MovementCount.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal((0, false), (yesterday.MovementCount, yesterday.HasMore));
        Assert.Equal((Days(today, -29), today), (defaults.From, defaults.To));
    }

    [Theory]
    [InlineData("?limit=0", 0, 1)]
    [InlineData("?limit=100000", 0, 500)]
    [InlineData("?skip=-4", 0, 100)]
    public async Task ASkipBelowZero_AndALimitOutsideOneToFiveHundred_AreKeptInRange(string query, int skip, int limit)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);

        var statement = await StatementAsync(merchant, query);

        Assert.Equal((skip, limit), (statement.Skip, statement.Limit));
    }

    [Theory]
    [InlineData("?from=2026-13-40", "INVALID_DAY")]
    [InlineData("?to=yesterday", "INVALID_DAY")]
    [InlineData("?from=2026-11-25&to=2026-11-24", "INVALID_PERIOD")]
    [InlineData("?from=2025-01-01&to=2026-11-24", "INVALID_PERIOD")]
    public async Task ABadDayOrPeriod_IsRefusedWithAStableCode(string query, string code)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);

        using var response = await merchant.GetAsync(new Uri($"/v1/statement{query}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(code, await CodeAsync(response));
    }

    [Fact]
    public async Task AMerchantWithNoPayments_HasEmptyBooks()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientBKey);

        var balance = (await merchant.GetFromJsonAsync<MerchantBalanceResponse>(BalanceUri))!;
        var statement = await StatementAsync(merchant);

        Assert.Empty(balance.WaitingToSettle);
        Assert.Empty(balance.OwedToGateway);
        Assert.Equal((0, false), (statement.MovementCount, statement.HasMore));
        Assert.Empty(statement.Movements);
        Assert.Empty(statement.Totals);
    }

    [Theory]
    [InlineData("/v1/balance")]
    [InlineData("/v1/statement")]
    public async Task WithoutAKey_TheBooksAreRefused_AndAReviewerIsNotAMerchant(string path)
    {
        using var host = Host();
        using var anonymous = host.CreateClient();
        using var reviewer = await host.SignInReviewerAsync();

        using var withoutKey = await anonymous.GetAsync(new Uri(path, UriKind.Relative));
        using var asReviewer = await reviewer.GetAsync(new Uri(path, UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, asReviewer.StatusCode);
    }

    private WebApplicationFactory<Program> Host() =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Fiat:Provider", "Processor"));

    private static HttpClient Client(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    /// <summary>A payment in USDC the customer made: created, deposited, and confirmed on the simulated network until it is complete.</summary>
    private static async Task<CryptoPaymentResponse> CryptoPaidPaymentAsync(HttpClient merchant, decimal amount = 10_000m)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/crypto-payments", UriKind.Relative))
        {
            Content = JsonContent.Create(new { priceCurrency = "INR", priceAmount = amount, payAsset = "USDC@ethereum", customerId = "cust_verified" }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await merchant.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;

        await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/deposit", new { confirmed = false });
        var approved = await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/confirm", new { });
        return approved.Status == "Completed"
            ? approved // what the merchant owed took the whole settlement: nothing was sent to confirm
            : await ApiFlows.PostAsync<CryptoPaymentResponse>(merchant, $"/v1/sandbox/crypto-payments/{created.PaymentId}/confirm", new { blocks = 12 });
    }

    private static async Task<StatementResponse> StatementAsync(HttpClient merchant, string query = "") =>
        (await merchant.GetFromJsonAsync<StatementResponse>(new Uri($"/v1/statement{query}", UriKind.Relative)))!;

    private static async Task<List<LedgerEntryResponse>> LedgerAsync(HttpClient merchant, Guid orderId) =>
        (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/orders/{orderId}/ledger", UriKind.Relative)))!;

    private static LedgerLineResponse Line(LedgerEntryResponse entry, string account, string side) =>
        entry.Lines.Single(line => line.Account == account && line.Side == side);

    private static async Task<HttpResponseMessage> PostRefundAsync(HttpClient client, Guid orderId, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/orders/{orderId}/refunds", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    /// <summary>
    /// A debt in a currency no real flow reaches here (a payment can only be in rupees), posted to the books against one of the merchant's
    /// orders at the time given.
    /// </summary>
    private static Task PostDebtAsync(WebApplicationFactory<Program> host, Guid orderId, Money amount, DateTimeOffset at)
    {
        var entry = new JournalEntryBuilder()
            .Debit(new LedgerAccount(AccountCodes.ReceivableFromMerchants, amount.Asset.Id), amount)
            .Credit(LedgerAccount.PspClearing("test", amount.Asset.Id), amount)
            .Build(EntryKinds.FiatRefunded, orderId, at);
        return host.Services.GetRequiredService<ILedgerStore>().AppendAsync(entry, CancellationToken.None);
    }

    /// <summary>Today in India as yyyy-MM-dd, by the clock the host runs on. India has no summer time, so its offset is fixed.</summary>
    private string TodayInIndia() =>
        factory.Time.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Days(string day, int by) =>
        DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(by).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
