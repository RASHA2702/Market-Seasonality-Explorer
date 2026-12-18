using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What a merchant reads about its money, through the real services and the in-memory books: a completed payment, a refund, a
/// dispute and its ruling, two merchants side by side, payments paid out in rupees or in a stablecoin, and the rules for the period
/// and the pages.
/// </summary>
public sealed class MerchantAccountServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Other = "client-b";
    private const string Evidence = "Delivered on 12 December by courier; signed for by the customer. Tracking AB123.";
    private static readonly DateOnly Day = new(2026, 11, 24); // the day every test starts on, in India
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = new(Settings());

    public void Dispose() => _h.Dispose();

    private MerchantAccountService Accounts => _h.Services.GetRequiredService<MerchantAccountService>();

    // ---- a payment, a refund and a dispute ----

    [Fact]
    public async Task ACompletedCardOrder_IsFiveMovementsOfTheOrdersOwnAmounts_AndNothingIsWaitingOrOwed()
    {
        var order = await _h.CompletedOrderAsync();
        var quote = order.Quote;
        Assert.True(quote.ServiceFee.Amount > 0m && quote.Gst.Amount > 0m && quote.NetworkFee.Amount > 0m); // so that no row below is an empty claim

        var view = await Accounts.GetStatementAsync(Client, null, null, null, null, None);
        var balance = await Accounts.GetBalanceAsync(Client, None);

        var statement = view.Statement;
        Assert.Equal(
            [
                (MerchantMovementType.ServiceFee, EntryKinds.CryptoPurchased, quote.ServiceFee.ToString()),
                (MerchantMovementType.Gst, EntryKinds.CryptoPurchased, quote.Gst.ToString()),
                (MerchantMovementType.SettlementDue, EntryKinds.CryptoPurchased, quote.GrossDestinationAmount.ToString()),
                (MerchantMovementType.SettlementSent, EntryKinds.CryptoSent, quote.GrossDestinationAmount.ToString()),
                (MerchantMovementType.NetworkFee, EntryKinds.CryptoSent, quote.NetworkFee.ToString()),
            ],
            statement.Movements.Select(movement => (movement.Type, movement.Kind, movement.Amount.ToString())));
        Assert.All(statement.Movements, movement => Assert.Equal((order.OrderId, _h.Time.GetUtcNow()), (movement.OrderId, movement.At)));
        Assert.Equal(5, statement.MovementCount);
        Assert.Equal(
            [
                (MerchantMovementType.SettlementDue, quote.GrossDestinationAmount.ToString(), 1),
                (MerchantMovementType.SettlementSent, quote.GrossDestinationAmount.ToString(), 1),
                (MerchantMovementType.ServiceFee, quote.ServiceFee.ToString(), 1),
                (MerchantMovementType.Gst, quote.Gst.ToString(), 1),
                (MerchantMovementType.NetworkFee, quote.NetworkFee.ToString(), 1),
            ],
            statement.Totals.Select(total => (total.Type, total.Amount.ToString(), total.Count)));
        Assert.Empty(balance.Balance.WaitingToSettle); // the merchant was paid in the same step
        Assert.Empty(balance.Balance.OwedToGateway);
        Assert.Equal(_h.Time.GetUtcNow(), balance.AsOf);
    }

    [Fact]
    public async Task ARefundAfterThePayment_IsWhatTheMerchantOwes_AndTheStatementOfItsDayOpensWithWhatCameBefore()
    {
        var order = await _h.CompletedOrderAsync();
        _h.Time.Advance(TimeSpan.FromDays(1)); // 17:30 in India on the 25th
        await Refund(order, 2_500m);
        var refundDay = Day.AddDays(1);

        var balance = await Accounts.GetBalanceAsync(Client, None);
        var thatDay = (await Accounts.GetStatementAsync(Client, refundDay, refundDay, null, null, None)).Statement;
        var firstDay = (await Accounts.GetStatementAsync(Client, Day, Day, null, null, None)).Statement;
        var both = (await Accounts.GetStatementAsync(Client, Day, refundDay, null, null, None)).Statement;

        Assert.Equal(["2500.00 INR"], Amounts(balance.Balance.OwedToGateway));
        Assert.Empty(balance.Balance.WaitingToSettle);
        var row = Assert.Single(thatDay.Movements);
        Assert.Equal(
            (MerchantMovementType.Refund, EntryKinds.FiatRefunded, order.OrderId, "2500.00 INR"),
            (row.Type, row.Kind, row.OrderId, row.Amount.ToString()));
        Assert.Empty(thatDay.Opening.OwedToGateway);                                  // nothing was owed when the day began
        Assert.Equal(["2500.00 INR"], Amounts(thatDay.Closing.OwedToGateway));
        Assert.Equal(5, firstDay.MovementCount);                                      // the payment's own day has no refund in it
        Assert.Empty(firstDay.Closing.OwedToGateway);
        Assert.Equal(6, both.MovementCount);
        Assert.Equal(Amounts(balance.Balance.OwedToGateway), Amounts(both.Closing.OwedToGateway)); // a period ending today closes at the balance
        Assert.Equal(Amounts(balance.Balance.WaitingToSettle), Amounts(both.Closing.WaitingToSettle));
    }

    [Fact]
    public async Task ADispute_IsOwedInFullUntilTheMerchantWins_AndALossKeepsItOwed()
    {
        var wonOrder = await _h.CompletedOrderAsync();
        var lostOrder = await _h.CompletedOrderAsync();
        var won = await Answer(await Dispute(wonOrder));
        var lost = await Answer(await Dispute(lostOrder));

        var disputed = await Accounts.GetBalanceAsync(Client, None);
        var ledger = _h.Services.GetRequiredService<IMerchantLedger>();
        Assert.Equal(20_000m, await ledger.OwedAsync(Client, Fixtures.Inr.Id, None));
        await Decide(won, CardDisputeOutcome.Won);
        await Decide(lost, CardDisputeOutcome.Lost);
        var ruled = await Accounts.GetBalanceAsync(Client, None);
        Assert.Equal(10_000m, await ledger.OwedAsync(Client, Fixtures.Inr.Id, None));
        Assert.Equal(0m, await ledger.OwedAsync("another-merchant", Fixtures.Inr.Id, None));
        Assert.Equal(0m, await ledger.OwedAsync(Client, Fixtures.Usd.Id, None));
        var statement = (await Accounts.GetStatementAsync(Client, null, null, null, null, None)).Statement;

        Assert.Equal(["20000.00 INR"], Amounts(disputed.Balance.OwedToGateway));
        Assert.Equal(["10000.00 INR"], Amounts(ruled.Balance.OwedToGateway)); // the dispute that was won is no longer owed
        Assert.Equal(
            [(MerchantMovementType.Chargeback, "20000.00 INR", 2), (MerchantMovementType.ChargebackReversed, "10000.00 INR", 1)],
            statement.Totals
                .Where(total => total.Type is MerchantMovementType.Chargeback or MerchantMovementType.ChargebackReversed)
                .Select(total => (total.Type, total.Amount.ToString(), total.Count)));
        var reversal = Assert.Single(statement.Movements, movement => movement.Type == MerchantMovementType.ChargebackReversed);
        Assert.Equal((wonOrder.OrderId, EntryKinds.ChargebackReversed), (reversal.OrderId, reversal.Kind));
    }

    [Fact]
    public async Task ARefundAndADisputeOfTheSamePayment_NeverMakeTheMerchantOweMoreThanThePayment()
    {
        var order = await _h.CompletedOrderAsync();
        await Refund(order, 2_500m);
        await Dispute(order); // the card network takes back what the customer has not already had back

        var balance = await Accounts.GetBalanceAsync(Client, None);
        var statement = (await Accounts.GetStatementAsync(Client, null, null, null, null, None)).Statement;

        Assert.Equal(["10000.00 INR"], Amounts(balance.Balance.OwedToGateway));
        Assert.Equal(
            [(MerchantMovementType.Refund, "2500.00 INR", 1), (MerchantMovementType.Chargeback, "7500.00 INR", 1)],
            statement.Totals
                .Where(total => total.Type is MerchantMovementType.Refund or MerchantMovementType.Chargeback)
                .Select(total => (total.Type, total.Amount.ToString(), total.Count)));
    }

    // ---- two merchants ----

    [Fact]
    public async Task TwoMerchants_EachSeeOnlyTheirOwnPayments_AndBetweenThemTheyAreEverythingOnTheLedger()
    {
        var mine = await _h.CompletedOrderAsync(10_000m);
        var theirs = await _h.CompletedOrderAsync(4_000m, PaymentMethod.Card, Other);
        await Refund(mine, 1_000m);

        var a = (await Accounts.GetStatementAsync(Client, null, null, null, null, None)).Statement;
        var b = (await Accounts.GetStatementAsync(Other, null, null, null, null, None)).Statement;

        Assert.All(a.Movements, movement => Assert.Equal(mine.OrderId, movement.OrderId));
        Assert.All(b.Movements, movement => Assert.Equal(theirs.OrderId, movement.OrderId));
        Assert.Equal((6, 5), (a.MovementCount, b.MovementCount));
        Assert.Equal(["1000.00 INR"], Amounts((await Accounts.GetBalanceAsync(Client, None)).Balance.OwedToGateway));
        Assert.Empty((await Accounts.GetBalanceAsync(Other, None)).Balance.OwedToGateway);
        Assert.Equal(theirs.Quote.ServiceFee.ToString(), b.Totals.Single(total => total.Type == MerchantMovementType.ServiceFee).Amount.ToString());

        var ledger = MerchantBooks.Movements(await _h.Ledger.ListAsync(null, None));
        Assert.Equal(ledger.Count, a.MovementCount + b.MovementCount);
        Assert.Equal(
            MerchantBooks.Totals(ledger).Select(total => (total.Type, total.Amount.ToString(), total.Count)),
            Merged(a, b));
        Assert.True((await Accounts.CheckAsync(None)).AddUp);
    }

    [Fact]
    public async Task AMerchantsId_IsMatchedExactly_SoAnotherMerchantWithTheSameLettersInOtherCapitalsSeesNothing()
    {
        await _h.CompletedOrderAsync();

        var shouting = await Accounts.GetStatementAsync(Client.ToUpperInvariant(), null, null, null, null, None);

        Assert.Equal(0, shouting.Statement.MovementCount);
        Assert.Equal(5, (await Accounts.GetStatementAsync(Client, null, null, null, null, None)).Statement.MovementCount);
    }

    [Fact]
    public async Task AMerchantWithNoPayments_HasAnEmptyBalanceAndAnEmptyStatement()
    {
        await _h.CompletedOrderAsync();

        var balance = await Accounts.GetBalanceAsync("client-with-nothing", None);
        var view = await Accounts.GetStatementAsync("client-with-nothing", null, null, null, null, None);

        Assert.Empty(balance.Balance.WaitingToSettle);
        Assert.Empty(balance.Balance.OwedToGateway);
        Assert.Equal((0, false), (view.Statement.MovementCount, view.HasMore));
        Assert.Empty(view.Statement.Movements);
        Assert.Empty(view.Statement.Totals);
    }

    [Fact]
    public async Task ALineOnAMerchantAccountThatBelongsToNoPayment_IsFoundByTheCheck_AndShownToNoMerchant()
    {
        await _h.CompletedOrderAsync();
        Assert.True((await Accounts.CheckAsync(None)).AddUp);
        var inr = Fixtures.Inr.Id;
        var now = _h.Time.GetUtcNow();
        var amount = new Money(5m, Fixtures.Inr);
        var stray = new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing("test", inr), amount)
            .Credit(LedgerAccount.PayableToMerchants(inr), amount)
            .Build("TEST_ENTRY", null, now);
        var orphan = new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing("test", inr), amount)
            .Credit(LedgerAccount.ServiceFees(inr), amount)
            .Build("TEST_ENTRY", Guid.NewGuid(), now); // a payment that does not exist
        var gatewayOwn = new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing("test", inr), amount)
            .Credit(LedgerAccount.OwnerFunding(inr), amount)
            .Build("TEST_ENTRY", null, now); // touches none of a merchant's accounts
        await _h.Ledger.AppendAsync(stray, None);
        var single = await Accounts.CheckAsync(None);
        Assert.False(single.AddUp); // one stray entry is enough
        Assert.Equal([stray.EntryId], single.UnattributedEntries);
        foreach (var entry in new[] { orphan, gatewayOwn })
        {
            await _h.Ledger.AppendAsync(entry, None);
        }

        var check = await Accounts.CheckAsync(None);
        var shown = await Accounts.GetStatementAsync(Client, null, null, null, null, None);

        Assert.False(check.AddUp);
        Assert.Equal([stray.EntryId, orphan.EntryId], check.UnattributedEntries);
        Assert.Equal(5, shown.Statement.MovementCount); // only the real payment's rows: nobody is shown a line that is not theirs
        Assert.Empty((await Accounts.GetBalanceAsync(Client, None)).Balance.WaitingToSettle);
    }

    // ---- the period ----

    [Fact]
    public async Task WithNoPeriodAsked_AStatementIsTheLastThirtyDaysEndingTodayInIndia()
    {
        var view = await Accounts.GetStatementAsync(Client, null, null, null, null, None);

        Assert.Equal(("Asia/Kolkata", new DateOnly(2026, 10, 26), Day, 0, 100), (view.TimeZone, view.FirstDay, view.LastDay, view.Skip, view.Limit));
        Assert.Equal(
            (new DateTimeOffset(2026, 10, 25, 18, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 24, 18, 30, 0, TimeSpan.Zero)),
            (view.Statement.From, view.Statement.To)); // midnight in India is half past six the evening before in UTC

        _h.Time.Advance(TimeSpan.FromHours(7)); // 19:00 UTC: already half past midnight, and so tomorrow, in India
        var late = await Accounts.GetStatementAsync(Client, null, null, null, null, None);

        Assert.Equal((new DateOnly(2026, 10, 27), Day.AddDays(1)), (late.FirstDay, late.LastDay));
    }

    [Fact]
    public async Task AMovementJustAfterMidnightInIndia_BelongsToTheNextDay()
    {
        await _h.CompletedOrderAsync();
        _h.Time.Advance(TimeSpan.FromHours(7)); // 00:30 in India on the 25th, still the 24th in UTC
        await _h.CompletedOrderAsync();
        var next = Day.AddDays(1);

        var first = await Accounts.GetStatementAsync(Client, Day, Day, null, null, None);
        var second = await Accounts.GetStatementAsync(Client, next, next, null, null, None);
        var both = await Accounts.GetStatementAsync(Client, Day, next, null, null, None);

        Assert.Equal((5, 5, 10), (first.Statement.MovementCount, second.Statement.MovementCount, both.Statement.MovementCount));
        Assert.Single(first.Statement.Movements.Select(movement => movement.OrderId).Distinct());
        Assert.NotEqual(first.Statement.Movements[0].OrderId, second.Statement.Movements[0].OrderId);
    }

    [Theory]
    [InlineData(2026, 11, 24, 2026, 11, 23)] // backwards
    [InlineData(2025, 11, 23, 2026, 11, 24)] // 367 days
    public async Task ABackwardsOrTooLongPeriod_IsRefused(int fromYear, int fromMonth, int fromDay, int toYear, int toMonth, int toDay)
    {
        var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => Accounts.GetStatementAsync(
            Client,
            new DateOnly(fromYear, fromMonth, fromDay),
            new DateOnly(toYear, toMonth, toDay),
            null,
            null,
            None));

        Assert.Equal("INVALID_PERIOD", refused.Code);
    }

    [Fact]
    public async Task APeriodOfExactlyThreeHundredAndSixtySixDays_IsAllowed_AndOneDayIsToo()
    {
        var year = await Accounts.GetStatementAsync(Client, new DateOnly(2025, 11, 24), Day, null, null, None);
        var oneDay = await Accounts.GetStatementAsync(Client, Day, Day, null, null, None);

        Assert.Equal((new DateOnly(2025, 11, 24), Day), (year.FirstDay, year.LastDay));
        Assert.Equal((Day, Day), (oneDay.FirstDay, oneDay.LastDay));
    }

    [Fact]
    public async Task OnlyAFromDay_RunsUpToToday_AndOnlyAToDay_RunsBackThirtyDays()
    {
        var onlyFrom = await Accounts.GetStatementAsync(Client, Day.AddDays(-3), null, null, null, None);
        var onlyTo = await Accounts.GetStatementAsync(Client, null, Day.AddDays(-10), null, null, None);

        Assert.Equal((Day.AddDays(-3), Day), (onlyFrom.FirstDay, onlyFrom.LastDay));
        Assert.Equal((Day.AddDays(-39), Day.AddDays(-10)), (onlyTo.FirstDay, onlyTo.LastDay));
    }

    // ---- the pages ----

    [Fact]
    public async Task APageOfMovements_StartsAfterTheSkippedOnes_SaysWhetherMoreRemain_AndTheTotalsCoverEveryPage()
    {
        await _h.CompletedOrderAsync(); // five movements

        var first = await Accounts.GetStatementAsync(Client, null, null, 0, 2, None);
        var last = await Accounts.GetStatementAsync(Client, null, null, 4, 2, None);
        var past = await Accounts.GetStatementAsync(Client, null, null, 5, 2, None);

        Assert.Equal([MerchantMovementType.ServiceFee, MerchantMovementType.Gst], first.Statement.Movements.Select(movement => movement.Type));
        Assert.Equal((true, 5), (first.HasMore, first.Statement.MovementCount));
        Assert.Equal([MerchantMovementType.NetworkFee], last.Statement.Movements.Select(movement => movement.Type));
        Assert.Equal((false, 5), (last.HasMore, last.Statement.MovementCount));
        Assert.Equal((0, false, 5), (past.Statement.Movements.Count, past.HasMore, past.Statement.MovementCount));
        Assert.Equal(
            first.Statement.Totals.Select(total => (total.Type, total.Amount.ToString(), total.Count)),
            last.Statement.Totals.Select(total => (total.Type, total.Amount.ToString(), total.Count)));
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(250, 250)]
    [InlineData(10_000, 500)]
    public async Task TheLimit_IsKeptBetweenOneAndFiveHundred_AndALessThanZeroSkip_StartsAtTheFirst(int? asked, int used)
    {
        await _h.CompletedOrderAsync();

        var view = await Accounts.GetStatementAsync(Client, null, null, -3, asked, None);

        Assert.Equal((0, used), (view.Skip, view.Limit));
        Assert.Equal(Math.Min(used, 5), view.Statement.Movements.Count);
    }

    // ---- payments made in crypto ----

    [Fact]
    public async Task APaymentPaidOutInRupees_IsWaitingToSettleOnceSold_AndSettledOnceTheMoneyIsPaidOut()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);
        var accounts = world.Services.GetRequiredService<MerchantAccountService>();
        world.NetworkSwitch.SendDown = true;
        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));

        var sold = await accounts.GetBalanceAsync(RupeeWorld.Client, None);
        var soldRows = (await accounts.GetStatementAsync(RupeeWorld.Client, null, null, null, null, None)).Statement.Movements;
        world.NetworkSwitch.SendDown = false;
        await world.Payments.ProcessPendingAsync(None);
        var paid = await accounts.GetBalanceAsync(RupeeWorld.Client, None);
        var paidRows = (await accounts.GetStatementAsync(RupeeWorld.Client, null, null, null, null, None)).Statement.Movements;

        Assert.Equal(["9773.00 INR"], Amounts(sold.Balance.WaitingToSettle));
        Assert.Empty(sold.Balance.OwedToGateway);
        Assert.Equal(
            [(MerchantMovementType.SettlementDue, "9773.00 INR"), (MerchantMovementType.ServiceFee, "150.00 INR"), (MerchantMovementType.Gst, "27.00 INR")],
            soldRows.Select(movement => (movement.Type, movement.Amount.ToString())));
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Empty(paid.Balance.WaitingToSettle);
        Assert.Equal(
            [
                (MerchantMovementType.SettlementDue, "9773.00 INR"),
                (MerchantMovementType.ServiceFee, "150.00 INR"),
                (MerchantMovementType.Gst, "27.00 INR"),
                (MerchantMovementType.SettlementSent, "9773.00 INR"),
            ],
            paidRows.Select(movement => (movement.Type, movement.Amount.ToString())));
        Assert.All(paidRows, movement => Assert.Equal(payment.PaymentId, movement.OrderId));
    }

    [Fact]
    public async Task APaymentSettledInAStablecoin_ShowsItsFeesInThatCoin_AndBelongsToItsMerchantOnly()
    {
        await using var world = new RupeeWorld(new Dictionary<string, string?> { ["Gateway:Settlement:CoolingOffHours"] = "0" });
        await world.UseWalletAsync("0x3333333333333333333333333333333333333333");
        var payment = await world.CreateAsync(10_000m, settleIn: null);
        await world.PayAsync(payment);
        var accounts = world.Services.GetRequiredService<MerchantAccountService>();
        var terms = Assert.IsType<StablecoinTerms>(payment.Quote.Settlement);

        var mine = await accounts.GetStatementAsync(RupeeWorld.Client, null, null, null, null, None);
        var theirs = await accounts.GetStatementAsync(Other, null, null, null, null, None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
        // What is owed to the merchant is booked when it falls due (here at once, on the standard schedule) and released when it is
        // sent: the fee and the GST come with the first, the network fee recovered with the second.
        var owed = terms.Amount.Add(terms.NetworkFee).ToString();
        Assert.Equal(
            [
                (MerchantMovementType.ServiceFee, terms.ServiceFee.ToString()),
                (MerchantMovementType.Gst, terms.Gst.ToString()),
                (MerchantMovementType.SettlementDue, owed),
                (MerchantMovementType.SettlementSent, owed),
                (MerchantMovementType.NetworkFee, terms.NetworkFee.ToString()),
            ],
            mine.Statement.Movements.Select(movement => (movement.Type, movement.Amount.ToString())));
        Assert.All(mine.Statement.Movements, movement => Assert.Equal(payment.PaymentId, movement.OrderId));
        Assert.Equal(0, theirs.Statement.MovementCount);
        Assert.Empty((await accounts.GetBalanceAsync(RupeeWorld.Client, None)).Balance.WaitingToSettle);
        Assert.True((await accounts.CheckAsync(None)).AddUp);
    }

    // ---- helpers ----

    private static List<string> Amounts(IReadOnlyList<Money> amounts) => [.. amounts.Select(amount => amount.ToString())];

    /// <summary>The totals of several statements added together by type and asset.</summary>
    private static List<(MerchantMovementType Type, string Amount, int Count)> Merged(params MerchantStatement[] statements) =>
    [
        .. statements
            .SelectMany(statement => statement.Totals)
            .GroupBy(total => (total.Type, Asset: total.Amount.Asset.Id))
            .OrderBy(group => group.Key.Type)
            .ThenBy(group => group.Key.Asset.ToString(), StringComparer.Ordinal)
            .Select(group => (
                group.Key.Type,
                group.Aggregate(Money.Zero(group.First().Amount.Asset), (sum, total) => sum.Add(total.Amount)).ToString(),
                group.Sum(total => total.Count))),
    ];

    private Task<MerchantRefund> Refund(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    private Task<CardDispute> Dispute(PaymentOrder order) =>
        _h.DisputeSimulator.OpenAsync(Client, order.OrderId, null, CardDisputeReason.NotReceived, None);

    private Task<CardDispute> Answer(CardDispute dispute) => _h.Disputes.AnswerAsync(Client, dispute.DisputeId, Evidence, None);

    private Task<CardDispute> Decide(CardDispute dispute, CardDisputeOutcome outcome) =>
        _h.DisputeSimulator.DecideAsync(Client, dispute.DisputeId, outcome, None);

    private static Dictionary<string, string?> Settings() => new()
    {
        // These tests pay many orders of two merchants with one test card; the limits on that have their own tests.
        ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
        ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
        ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
    };
}
