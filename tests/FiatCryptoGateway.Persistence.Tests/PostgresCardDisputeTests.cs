using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// Card disputes on the real database: stored with their history, books and notifications, held to the money's rules, and
/// changed only over the version they were read at.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresCardDisputeTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ADispute_IsStoredWithItsHistory_BookedAndNotified_AndReadBackByAnotherInstance()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 2, 11, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        time.Advance(TimeSpan.FromDays(3));
        var now = time.GetUtcNow();

        var dispute = await services.GetRequiredService<SandboxDisputeSimulator>().OpenAsync(
            order.ClientId, order.OrderId, 4_000m, CardDisputeReason.NotReceived, None);
        Assert.Equal(1, dispute.Version); // as stored: the version a later change of the dispute starts from

        await using var other = fixture.BuildServices(time, Processor);
        var store = other.GetRequiredService<ICardDisputeStore>();
        var stored = (await store.FindAsync(dispute.DisputeId, None))!;
        Assert.Equal(
            (order.OrderId, dispute.AttemptId, order.ClientId, dispute.NetworkCaseId, 4_000m, "INR", CardDisputeReason.NotReceived, CardDisputeStatus.Open),
            (stored.OrderId, stored.AttemptId, stored.ClientId, stored.NetworkCaseId, stored.Amount.Amount, stored.Amount.Asset.Id.ToString(), stored.Reason, stored.Status));
        Assert.Equal((now, now.AddDays(7), now, now, 1), (stored.OpenedAt, stored.RespondBy, stored.CreatedAt, stored.UpdatedAt, stored.Version));
        Assert.Equal(
            [(1, (CardDisputeStatus?)null, CardDisputeStatus.Open, now, "DISPUTE_OPENED")],
            stored.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.OccurredAt, entry.Reason)));
        Assert.Equal(dispute.DisputeId, (await store.FindForAttemptAsync(dispute.AttemptId, None))!.DisputeId);
        Assert.Null(await store.FindForAttemptAsync(Guid.NewGuid(), None));
        Assert.Null(await store.FindAsync(Guid.NewGuid(), None));
        Assert.Equal([dispute.DisputeId], Ids(await store.ListForOrderAsync(order.OrderId, None)));
        Assert.Equal([dispute.DisputeId], Ids(await store.ListForMerchantAsync(order.ClientId, 50, None)));
        Assert.Contains(dispute.DisputeId, Ids(await store.ListOpenedBetweenAsync(now, now.AddSeconds(1), None)));
        Assert.DoesNotContain(dispute.DisputeId, Ids(await store.ListOpenedBetweenAsync(now.AddSeconds(1), now.AddDays(1), None)));
        Assert.DoesNotContain( // a window ends just before its end: a dispute opened at that moment is the next window's
            dispute.DisputeId, Ids(await store.ListOpenedBetweenAsync(now.AddDays(-1), now, None)));

        var booked = Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.Chargeback);
        Assert.Equal(
            (GatewayProcessorProvider.ProviderName, dispute.NetworkCaseId, 4_000m, now),
            (booked.External!.Provider, booked.External.Id, booked.External.Amount.Amount, booked.External.OccurredAt));
        Assert.Equal([1], await NotificationSequencesAsync(other, dispute.DisputeId));
    }

    [Fact]
    public async Task ANetworksReference_FindsTheCardPaymentsTakenWithIt_OldestFirst()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var reference = $"card_{Guid.NewGuid():N}";
        var at = new DateTimeOffset(2036, 1, 5, 10, 0, 0, TimeSpan.Zero);

        var newer = await SeedAsync(services, merchant, PaymentMethod.Card, reference, at.AddMinutes(1), "captured"); // stored first
        var older = await SeedAsync(services, merchant, PaymentMethod.Card, reference, at, "captured");
        var givenBack = await SeedAsync(services, merchant, PaymentMethod.Card, reference, at.AddMinutes(2), "refunded");
        await SeedAsync(services, merchant, PaymentMethod.Card, reference, at, "authorized"); // approved but never taken
        var upi = await SeedAsync(services, merchant, PaymentMethod.Upi, reference, at, "captured");
        await SeedAsync(services, merchant, PaymentMethod.Card, reference + "0", at, "captured");

        Assert.Equal(
            [older.AttemptId, newer.AttemptId, givenBack.AttemptId],
            (await attempts.ListCapturedByRailReferenceAsync(PaymentMethod.Card, reference, None)).Select(attempt => attempt.AttemptId));
        Assert.Equal([upi.AttemptId], (await attempts.ListCapturedByRailReferenceAsync(PaymentMethod.Upi, reference, None)).Select(attempt => attempt.AttemptId));
        Assert.Empty(await attempts.ListCapturedByRailReferenceAsync(PaymentMethod.Card, reference[..^1], None));
    }

    [Fact]
    public async Task ADisputeReadBack_CarriesTheVersionAndTimeOfChangeStoredWithIt()
    {
        // Whole seconds: the database keeps microseconds, the system clock ticks in tenths of them.
        await using var services = fixture.BuildServices(new ManualTimeProvider(new DateTimeOffset(2036, 1, 1, 8, 0, 0, TimeSpan.Zero)), Processor);
        var dispute = await DisputeAsync(services, await CompletedCardOrderAsync(services), 1_000m);
        var changedAt = new DateTimeOffset(2036, 1, 2, 3, 4, 5, TimeSpan.Zero);

        await using (var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            "UPDATE gateway.card_dispute SET updated_at = @at, row_version = row_version + 1 WHERE dispute_id = @id", connection))
        {
            update.Parameters.AddWithValue("at", changedAt);
            update.Parameters.AddWithValue("id", dispute.DisputeId);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var stored = (await services.GetRequiredService<ICardDisputeStore>().FindAsync(dispute.DisputeId, None))!;
        Assert.Equal((2, changedAt, dispute.CreatedAt), (stored.Version, stored.UpdatedAt, stored.CreatedAt));
    }

    [Fact]
    public async Task AReusedIdentifierCaseOrPayment_IsAProgrammingError_AndRecordsNothing()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 2, 20, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var first = await CompletedCardOrderAsync(services);
        var second = await CompletedCardOrderForAsync(services, first.ClientId);
        var dispute = await DisputeAsync(services, first, 1_000m);
        var store = services.GetRequiredService<ICardDisputeStore>();
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var firstPayment = (await attempts.FindAsync(dispute.AttemptId, None))!;
        var secondPayment = (await attempts.FindCapturedForOrderAsync(second.OrderId, None))!;

        var samePayment = CardDispute.Open(Guid.NewGuid(), firstPayment, Notice($"sbx_cbk_{Guid.NewGuid():N}", firstPayment, time), time.GetUtcNow());
        var sameCase = CardDispute.Open(Guid.NewGuid(), secondPayment, Notice(dispute.NetworkCaseId, secondPayment, time), time.GetUtcNow());

        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(store, dispute.Copy()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(store, samePayment));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(store, sameCase));

        Assert.Equal([dispute.DisputeId], Ids(await store.ListForMerchantAsync(first.ClientId, 50, None)));
        var ledger = services.GetRequiredService<ILedgerStore>();
        Assert.Single(await ledger.ListAsync(first.OrderId, None), entry => entry.Kind == EntryKinds.Chargeback);
        Assert.DoesNotContain(await ledger.ListAsync(second.OrderId, None), entry => entry.Kind == EntryKinds.Chargeback);
        Assert.Equal([1], await NotificationSequencesAsync(services, dispute.DisputeId));
        Assert.Empty(await NotificationSequencesAsync(services, sameCase.DisputeId));
    }

    [Fact]
    public async Task ADisputeOfAnOrderTheMerchantWasNotYetPaidFor_IsRefusedByTheDatabase()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        Assert.True((await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(TimeProvider.System), None)).IsPaid);
        var payment = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var store = services.GetRequiredService<ICardDisputeStore>();

        // Straight to the store, past the service's checks: the crypto is sent but not yet confirmed.
        var dispute = CardDispute.Open(Guid.NewGuid(), payment, Notice($"sbx_cbk_{Guid.NewGuid():N}", payment, TimeProvider.System), DateTimeOffset.UtcNow);

        Assert.Equal("DP003", (await Assert.ThrowsAsync<PostgresException>(() => AddAsync(store, dispute))).SqlState);
        Assert.Null(await store.FindAsync(dispute.DisputeId, None));
        Assert.DoesNotContain(await services.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.Chargeback);
    }

    [Fact]
    public async Task ADisputedPayment_IsNeitherRefundedByTheMerchantNorGivenBackInFull_EvenPastTheServices()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedCardOrderAsync(services);
        var dispute = await DisputeAsync(services, order, 4_000m);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var refunds = services.GetRequiredService<IMerchantRefundStore>();
        var payment = (await attempts.FindAsync(dispute.AttemptId, None))!;

        Assert.Equal("RF003", await TryRefundAsync(services, order, payment, 1m));

        payment.Refund($"gp_rfd_{Guid.NewGuid():N}", DateTimeOffset.UtcNow);
        Assert.Equal("DP003", (await Assert.ThrowsAsync<PostgresException>(() => attempts.SaveAsync(payment, None))).SqlState);
        Assert.Equal(PaymentAttemptStatus.Captured, (await attempts.FindAsync(payment.AttemptId, None))!.Status);
        Assert.Empty(await refunds.ListForOrderAsync(order.OrderId, None));
    }

    [Fact]
    public async Task ARefundOfAPaymentBeingDisputedElsewhere_WaitsForTheDispute_AndIsThenRefused()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedCardOrderAsync(services);
        var payment = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        // Another instance is recording the network's dispute of the payment and has not committed yet.
        await using var other = await dataSource.OpenConnectionAsync();
        await using var open = await other.BeginTransactionAsync();
        await InsertUncommittedDisputeAsync(other, open, order, payment);

        var refund = TryRefundAsync(services, order, payment, 1m);
        var giveUpAt = DateTime.UtcNow.AddSeconds(30);
        while (!refund.IsCompleted && !await IsWaitingForALockAsync(dataSource, "INSERT INTO gateway.merchant_refund (%") && DateTime.UtcNow < giveUpAt)
        {
            await Task.Delay(20);
        }

        Assert.False(refund.IsCompleted, "the refund was judged without waiting for the dispute to commit");
        await open.CommitAsync();
        Assert.Equal("RF003", await refund); // judged with the dispute recorded: a disputed payment is not also refunded
    }

    [Fact]
    public async Task AFullGiveBackOfAPaymentBeingDisputedElsewhere_WaitsForTheDispute_AndIsThenRefused()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedCardOrderAsync(services);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var payment = (await attempts.FindCapturedForOrderAsync(order.OrderId, None))!;
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        await using var other = await dataSource.OpenConnectionAsync();
        await using var open = await other.BeginTransactionAsync();
        await InsertUncommittedDisputeAsync(other, open, order, payment);

        // Past every service, as a mistake in the code would: the database alone keeps a disputed payment from being given back.
        payment.Refund($"gp_rfd_{Guid.NewGuid():N}", DateTimeOffset.UtcNow);
        var giveBack = attempts.SaveAsync(payment, None);
        var giveUpAt = DateTime.UtcNow.AddSeconds(30);
        while (!giveBack.IsCompleted && !await IsWaitingForALockAsync(dataSource, "UPDATE gateway.payment_attempt%") && DateTime.UtcNow < giveUpAt)
        {
            await Task.Delay(20);
        }

        Assert.False(giveBack.IsCompleted, "the payment was given back without waiting for the dispute to commit");
        await open.CommitAsync();
        Assert.Equal("DP003", (await Assert.ThrowsAsync<PostgresException>(() => giveBack)).SqlState);
        Assert.Equal(PaymentAttemptStatus.Captured, (await attempts.FindAsync(payment.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task ADisputeOfAPaymentBeingGivenBackElsewhere_WaitsForTheGiveBack_AndIsThenRefused()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedCardOrderAsync(services);
        var payment = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var store = services.GetRequiredService<ICardDisputeStore>();
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        // Another instance is giving the payment back in full and has not committed yet.
        await using var other = await dataSource.OpenConnectionAsync();
        await using var giveBack = await other.BeginTransactionAsync();
        await GiveBackUncommittedAsync(other, giveBack, payment);

        var dispute = CardDispute.Open(
            Guid.NewGuid(), payment, Notice($"sbx_cbk_{Guid.NewGuid():N}", payment, TimeProvider.System), DateTimeOffset.UtcNow);
        var recording = AddAsync(store, dispute);
        var giveUpAt = DateTime.UtcNow.AddSeconds(30);
        while (!recording.IsCompleted && !await IsWaitingForALockAsync(dataSource, "INSERT INTO gateway.card_dispute (%") && DateTime.UtcNow < giveUpAt)
        {
            await Task.Delay(20);
        }

        Assert.False(recording.IsCompleted, "the dispute was judged without waiting for the give-back to commit");
        await giveBack.CommitAsync();
        Assert.Equal("DP003", (await Assert.ThrowsAsync<PostgresException>(() => recording)).SqlState); // judged with the payment given back
        Assert.Null(await store.FindAsync(dispute.DisputeId, None));
        Assert.DoesNotContain(await services.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.Chargeback);
    }

    [Fact]
    public async Task EveryReasonANetworkGives_IsStoredAndReadBack()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var store = services.GetRequiredService<ICardDisputeStore>();

        foreach (var reason in Enum.GetValues<CardDisputeReason>())
        {
            var order = await CompletedCardOrderForAsync(services, merchant);
            var dispute = await services.GetRequiredService<SandboxDisputeSimulator>().OpenAsync(merchant, order.OrderId, null, reason, None);

            Assert.Equal((reason, 10_000m), ((await store.FindAsync(dispute.DisputeId, None))!.Reason, dispute.Amount.Amount));
        }
    }

    [Fact]
    public async Task AMerchantsDisputes_AreListedNewestFirst_UpToTheLimit_AndAnOrdersAreItsOwn()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 3, 17, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var first = await CompletedCardOrderForAsync(services, merchant);
        var second = await CompletedCardOrderForAsync(services, merchant);
        var store = services.GetRequiredService<ICardDisputeStore>();

        var older = await DisputeAsync(services, second, 1_000m);
        time.Advance(TimeSpan.FromMinutes(1));
        var newer = await DisputeAsync(services, first, 1_000m);

        Assert.Equal([newer.DisputeId, older.DisputeId], Ids(await store.ListForMerchantAsync(merchant, 50, None)));
        Assert.Equal([newer.DisputeId], Ids(await store.ListForMerchantAsync(merchant, 1, None)));
        Assert.Equal([older.DisputeId], Ids(await store.ListForOrderAsync(second.OrderId, None)));
        Assert.Equal([newer.DisputeId], Ids(await store.ListForOrderAsync(first.OrderId, None)));
        Assert.Empty(await store.ListForOrderAsync(Guid.NewGuid(), None));
        Assert.Equal(
            [older.DisputeId, newer.DisputeId],
            Ids((await store.ListOpenedBetweenAsync(older.OpenedAt, newer.OpenedAt.AddTicks(10), None)).Where(dispute => dispute.ClientId == merchant)));
    }

    [Fact]
    public async Task ADisputeOpenedJustBeforeMidnight_IsOnThatDaysReport_EvenWhenTheGatewayHearsOfItAfter()
    {
        // Whole seconds, on a day no other test uses: 23:59 IST on 13 May 2036.
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 5, 13, 18, 29, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        var payment = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var notice = await services.GetRequiredService<SandboxCardRail>().OpenDisputeAsync(
            payment.RailReference!, new Money(1_000m, payment.Amount.Asset), CardDisputeReason.Fraud, None);

        time.Advance(TimeSpan.FromMinutes(2)); // the gateway hears of it at 00:01 IST, the next day
        var dispute = await services.GetRequiredService<CardDisputeService>().ReceiveAsync(notice, None);
        Assert.Equal((notice.OpenedAt, notice.OpenedAt.AddMinutes(2)), (dispute.OpenedAt, dispute.CreatedAt));

        var store = services.GetRequiredService<ICardDisputeStore>();
        var midnight = new DateTimeOffset(2036, 5, 13, 18, 30, 0, TimeSpan.Zero);
        Assert.Contains(dispute.DisputeId, Ids(await store.ListOpenedBetweenAsync(midnight.AddDays(-1), midnight, None)));
        Assert.DoesNotContain(dispute.DisputeId, Ids(await store.ListOpenedBetweenAsync(midnight, midnight.AddDays(1), None)));
    }

    [Fact]
    public async Task ARulingGivenJustBeforeMidnight_IsOnThatDaysReport_EvenWhenTheGatewayHearsOfItAfter()
    {
        // Whole seconds, on days no other test uses: the network rules at 23:59:30 IST on 20 May 2036 and the gateway hears at 00:01 IST.
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 5, 18, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        var dispute = await DisputeAsync(services, order, 4_000m);
        var disputes = services.GetRequiredService<CardDisputeService>();
        await disputes.AnswerAsync(order.ClientId, dispute.DisputeId, "Delivered.", None);
        var ruledAt = new DateTimeOffset(2036, 5, 20, 18, 29, 30, TimeSpan.Zero);
        var heardAt = ruledAt.AddSeconds(90);
        time.Advance(heardAt - time.GetUtcNow());

        var won = await disputes.ReceiveRulingAsync(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Won, ruledAt), None);

        Assert.Equal((CardDisputeStatus.Won, (DateTimeOffset?)ruledAt, heardAt), (won.Status, won.DecidedAt, won.UpdatedAt));
        var store = services.GetRequiredService<ICardDisputeStore>();
        var midnight = new DateTimeOffset(2036, 5, 20, 18, 30, 0, TimeSpan.Zero);
        Assert.Contains(dispute.DisputeId, Ids(await store.ListDecidedBetweenAsync(midnight.AddDays(-1), midnight, None)));
        Assert.DoesNotContain(dispute.DisputeId, Ids(await store.ListDecidedBetweenAsync(midnight, midnight.AddDays(1), None)));
    }

    [Fact]
    public async Task ANetworkCase_IsFoundOnlyByItsWholeReference_NotByTheStartOfAnother()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 5, 27, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var first = await CompletedCardOrderAsync(services);
        var second = await CompletedCardOrderForAsync(services, first.ClientId);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var firstPayment = (await attempts.FindCapturedForOrderAsync(first.OrderId, None))!;
        var secondPayment = (await attempts.FindCapturedForOrderAsync(second.OrderId, None))!;
        var store = services.GetRequiredService<ICardDisputeStore>();
        var stem = $"case_{Guid.NewGuid():N}";
        var shorter = CardDispute.Open(Guid.NewGuid(), firstPayment, Notice(stem, firstPayment, time), time.GetUtcNow());
        var longer = CardDispute.Open(Guid.NewGuid(), secondPayment, Notice(stem + "_2", secondPayment, time), time.GetUtcNow());
        await AddAsync(store, shorter);
        await AddAsync(store, longer);

        Assert.Equal(shorter.DisputeId, (await store.FindByNetworkCaseAsync(stem, None))!.DisputeId);
        Assert.Equal(longer.DisputeId, (await store.FindByNetworkCaseAsync(stem + "_2", None))!.DisputeId);
        Assert.Null(await store.FindByNetworkCaseAsync(stem[..^1], None)); // the start of a reference is not the reference
    }

    [Fact]
    public async Task ADayWithADispute_ReconcilesCleanly_AgainstTheRealLedger()
    {
        // A day far from every other test's, so only this test's payments are in its report and its books.
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 4, 22, 12, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        time.Advance(TimeSpan.FromHours(1));
        await DisputeAsync(services, order, 4_000m);

        time.Advance(TimeSpan.FromHours(12)); // 06:30 IST the next day
        var runs = await services.GetRequiredService<ReconciliationService>().RunAsync(new DateOnly(2036, 4, 22), None);

        var run = Assert.Single(runs, entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((2, 2, 2), (run.ReportLines, run.LedgerEntries, run.Matched)); // the payment and the chargeback
        Assert.Empty(run.Discrepancies);
    }

    [Fact]
    public async Task AWonDisputesMoneyBack_IsOnTheReportOfTheDayTheNetworkRuled_AndBothDaysReconcileCleanly_AgainstTheRealLedger()
    {
        // Days far from every other test's, so only this test's payments are in their reports and its books.
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 6, 10, 12, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        time.Advance(TimeSpan.FromHours(1));
        var dispute = await DisputeAsync(services, order, 4_000m);
        await services.GetRequiredService<CardDisputeService>().AnswerAsync(order.ClientId, dispute.DisputeId, "Delivered.", None);
        time.Advance(TimeSpan.FromDays(2)); // the network rules on the 12th
        await services.GetRequiredService<SandboxDisputeSimulator>().DecideAsync(order.ClientId, dispute.DisputeId, CardDisputeOutcome.Won, None);
        time.Advance(TimeSpan.FromHours(12)); // 06:30 in India on the 13th

        var reconciliation = services.GetRequiredService<ReconciliationService>();
        var openedDay = Assert.Single(await reconciliation.RunAsync(new DateOnly(2036, 6, 10), None), run => run.Provider == GatewayProcessorProvider.ProviderName);
        var ruledDay = Assert.Single(await reconciliation.RunAsync(new DateOnly(2036, 6, 12), None), run => run.Provider == GatewayProcessorProvider.ProviderName);

        Assert.Equal((2, 2, 2), (openedDay.ReportLines, openedDay.LedgerEntries, openedDay.Matched)); // the payment and the chargeback: the win came later
        Assert.Empty(openedDay.Discrepancies);
        Assert.Equal((1, 1, 1), (ruledDay.ReportLines, ruledDay.LedgerEntries, ruledDay.Matched)); // only the reversal; its chargeback is two days older
        Assert.Empty(ruledDay.Discrepancies);
    }

    [Fact]
    public async Task TheMerchantsAnswer_IsStoredWithItsEvidence_Notified_AndReadBackByAnotherInstance()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 2, 12, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        var dispute = await DisputeAsync(services, order, 4_000m);
        time.Advance(TimeSpan.FromHours(30));
        const string Text = "Delivered on 12 Feb 2036 \u2014 courier \"Blue Dart\", signed for by A. Verma.\nSecond line,\twith a tab. \u20B94,000 \u2713";

        var answered = await services.GetRequiredService<CardDisputeService>().AnswerAsync(order.ClientId, dispute.DisputeId, $"  {Text}\n", None);

        Assert.Equal(2, answered.Version);
        await using var other = fixture.BuildServices(time, Processor);
        var stored = (await other.GetRequiredService<ICardDisputeStore>().FindAsync(dispute.DisputeId, None))!;
        Assert.Equal(
            (CardDisputeStatus.UnderReview, 2, new CardDisputeEvidence(Text, time.GetUtcNow()), time.GetUtcNow(), null),
            (stored.Status, stored.Version, stored.Evidence, stored.UpdatedAt, stored.DecidedAt));
        Assert.Equal(
            [(1, (CardDisputeStatus?)null, CardDisputeStatus.Open, "DISPUTE_OPENED"), (2, CardDisputeStatus.Open, CardDisputeStatus.UnderReview, "EVIDENCE_SUBMITTED")],
            stored.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.Reason)));
        Assert.Equal(time.GetUtcNow(), stored.Events[1].OccurredAt);
        Assert.Equal([1, 2], await NotificationSequencesAsync(other, dispute.DisputeId));
        Assert.Equal(1, await EvidenceRowsAsync(other, dispute.DisputeId));
        var entries = await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None);
        Assert.DoesNotContain(entries, entry => entry.Kind == EntryKinds.ChargebackReversed);
        Assert.Single(entries, entry => entry.Kind == EntryKinds.Chargeback);

        var again = await other.GetRequiredService<CardDisputeService>().AnswerAsync(order.ClientId, dispute.DisputeId, Text, None); // the same answer, from another instance
        Assert.Equal((2, 1), (again.Version, await EvidenceRowsAsync(other, dispute.DisputeId)));
    }

    [Fact]
    public async Task ARulingForTheMerchant_IsStoredWithTheNetworksTime_Booked_Notified_AndListedByTheDayItRuled()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 3, 3, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        var dispute = await DisputeAsync(services, order, 4_000m);
        await services.GetRequiredService<CardDisputeService>().AnswerAsync(order.ClientId, dispute.DisputeId, "Delivered.", None);
        time.Advance(TimeSpan.FromDays(2));
        var ruledAt = time.GetUtcNow();

        var won = await services.GetRequiredService<SandboxDisputeSimulator>().DecideAsync(order.ClientId, dispute.DisputeId, CardDisputeOutcome.Won, None);

        Assert.Equal((CardDisputeStatus.Won, 3), (won.Status, won.Version));
        await using var other = fixture.BuildServices(time, Processor);
        var store = other.GetRequiredService<ICardDisputeStore>();
        var stored = (await store.FindAsync(dispute.DisputeId, None))!;
        Assert.Equal((CardDisputeStatus.Won, (DateTimeOffset?)ruledAt, ruledAt, 3), (stored.Status, stored.DecidedAt, stored.UpdatedAt, stored.Version));
        Assert.Equal(
            (3, (CardDisputeStatus?)CardDisputeStatus.UnderReview, CardDisputeStatus.Won, ruledAt, "NETWORK_RULED_FOR_MERCHANT"),
            (stored.Events[2].Sequence, stored.Events[2].From, stored.Events[2].To, stored.Events[2].OccurredAt, stored.Events[2].Reason));
        Assert.Equal("Delivered.", stored.Evidence!.Text);
        Assert.Equal([1, 2, 3], await NotificationSequencesAsync(other, dispute.DisputeId));
        var reversal = Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal(
            (GatewayProcessorProvider.ProviderName, dispute.NetworkCaseId, 4_000m, ruledAt),
            (reversal.External!.Provider, reversal.External.Id, reversal.External.Amount.Amount, reversal.External.OccurredAt));

        Assert.Equal(dispute.DisputeId, (await store.FindByNetworkCaseAsync(dispute.NetworkCaseId, None))!.DisputeId);
        Assert.Null(await store.FindByNetworkCaseAsync(dispute.NetworkCaseId.ToUpperInvariant(), None)); // letter for letter
        Assert.Null(await store.FindByNetworkCaseAsync("sbx_cbk_nobody_opened_this", None));
        Assert.Contains(dispute.DisputeId, Ids(await store.ListDecidedBetweenAsync(ruledAt, ruledAt.AddSeconds(1), None)));
        Assert.DoesNotContain(dispute.DisputeId, Ids(await store.ListDecidedBetweenAsync(ruledAt.AddSeconds(1), ruledAt.AddDays(1), None)));
        Assert.DoesNotContain( // a window ends just before its end: a ruling at that moment is the next window's
            dispute.DisputeId, Ids(await store.ListDecidedBetweenAsync(ruledAt.AddDays(-1), ruledAt, None)));
        Assert.DoesNotContain(dispute.DisputeId, Ids(await store.ListOpenPastDeadlineAsync(ruledAt.AddYears(10), 10_000, None)));
    }

    [Fact]
    public async Task OnlyOpenDisputesPastTheirDeadline_AreListedForClosing_AndTheSweepClosesThemAtTheirDeadline()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero)); // before every other test's disputes
        await using var services = fixture.BuildServices(time, Processor);
        var service = services.GetRequiredService<CardDisputeService>();
        var simulator = services.GetRequiredService<SandboxDisputeSimulator>();
        var store = services.GetRequiredService<ICardDisputeStore>();
        var orders = new List<PaymentOrder>();
        for (var count = 0; count < 6; count++)
        {
            orders.Add(await CompletedCardOrderAsync(services));
        }

        var soonest = await DisputeAsync(services, orders[0], 1_000m); // due on 8 January
        var answered = await DisputeAsync(services, orders[1], 1_000m);
        var accepted = await DisputeAsync(services, orders[2], 1_000m);
        var ruled = await DisputeAsync(services, orders[3], 1_000m);
        time.Advance(TimeSpan.FromHours(1));
        await service.AnswerAsync(orders[1].ClientId, answered.DisputeId, "Delivered.", None);
        await service.AcceptAsync(orders[2].ClientId, accepted.DisputeId, None);
        await simulator.DecideAsync(orders[3].ClientId, ruled.DisputeId, CardDisputeOutcome.Lost, None);
        time.Advance(TimeSpan.FromDays(2) - TimeSpan.FromHours(1));
        var later = await DisputeAsync(services, orders[4], 1_000m); // due on 10 January
        time.Advance(TimeSpan.FromDays(6));
        var notDue = await DisputeAsync(services, orders[5], 1_000m); // due on 15 January
        time.Advance(TimeSpan.FromDays(1)); // 10 January: `later` is due at this very moment

        var now = time.GetUtcNow();
        Assert.Equal(later.RespondBy, now);
        Assert.Equal([soonest.DisputeId, later.DisputeId], Ids(await store.ListOpenPastDeadlineAsync(now, 10, None)));
        Assert.Equal([soonest.DisputeId], Ids(await store.ListOpenPastDeadlineAsync(now, 1, None)));
        Assert.Equal([soonest.DisputeId], Ids(await store.ListOpenPastDeadlineAsync(now.AddTicks(-10), 10, None))); // not before the moment
        Assert.Empty(await store.ListOpenPastDeadlineAsync(soonest.RespondBy.AddTicks(-10), 10, None));
        Assert.Equal([ruled.DisputeId], Ids(await store.ListDecidedBetweenAsync(new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero), now.AddDays(30), None))); // lost any other way, no ruling

        Assert.Equal(2, await service.CloseExpiredAsync(10, None));
        Assert.Equal(0, await service.CloseExpiredAsync(10, None));

        await using var other = fixture.BuildServices(time, Processor);
        var read = other.GetRequiredService<ICardDisputeStore>();
        foreach (var closed in new[] { soonest, later })
        {
            var stored = (await read.FindAsync(closed.DisputeId, None))!;
            Assert.Equal((CardDisputeStatus.Lost, 2, now, null), (stored.Status, stored.Version, stored.UpdatedAt, stored.DecidedAt));
            Assert.Equal((2, (CardDisputeStatus?)CardDisputeStatus.Open, CardDisputeStatus.Lost, now, "DEADLINE_PASSED"),
                (stored.Events[1].Sequence, stored.Events[1].From, stored.Events[1].To, stored.Events[1].OccurredAt, stored.Events[1].Reason));
            Assert.Equal([1, 2], await NotificationSequencesAsync(other, closed.DisputeId));
        }

        Assert.Equal((CardDisputeStatus.Open, 1), ((await read.FindAsync(notDue.DisputeId, None))!.Status, (await read.FindAsync(notDue.DisputeId, None))!.Version));
        Assert.Equal((CardDisputeStatus.UnderReview, 2), ((await read.FindAsync(answered.DisputeId, None))!.Status, (await read.FindAsync(answered.DisputeId, None))!.Version));
        Assert.Equal(CardDisputeStatus.Lost, (await read.FindAsync(accepted.DisputeId, None))!.Status);
        Assert.Null((await read.FindAsync(accepted.DisputeId, None))!.DecidedAt);
        Assert.DoesNotContain( // lost for its deadline, the merchant keeps owing: nothing booked
            await other.GetRequiredService<ILedgerStore>().ListAsync(orders[0].OrderId, None), entry => entry.Kind == EntryKinds.ChargebackReversed);
    }

    [Fact]
    public async Task ASaveOverANewerVersion_IsRefused_AndChangesNothing_WhetherItComesLaterOrAtTheSameTime()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 3, 20, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedCardOrderAsync(services);
        var dispute = await DisputeAsync(services, order, 4_000m);
        var store = services.GetRequiredService<ICardDisputeStore>();
        var answering = (await store.FindAsync(dispute.DisputeId, None))!;
        var accepting = (await store.FindAsync(dispute.DisputeId, None))!;
        time.Advance(TimeSpan.FromHours(1));
        answering.Answer("Delivered.", time.GetUtcNow());
        accepting.Accept(time.GetUtcNow());

        await store.SaveAsync(answering, [], None);

        Assert.Equal(2, answering.Version);
        await Assert.ThrowsAsync<CardDisputeConcurrencyException>(() => store.SaveAsync(accepting, [], None));
        Assert.Equal(1, accepting.Version); // a refused save leaves the copy as it was
        await using var other = fixture.BuildServices(time, Processor);
        var stored = (await other.GetRequiredService<ICardDisputeStore>().FindAsync(dispute.DisputeId, None))!;
        Assert.Equal((CardDisputeStatus.UnderReview, 2, 2), (stored.Status, stored.Version, stored.Events.Count));
        Assert.Equal([1, 2], await NotificationSequencesAsync(other, dispute.DisputeId));

        // Two instances saving different changes of one version at the same moment: one wins, the other is refused.
        var secondTime = new ManualTimeProvider(new DateTimeOffset(2036, 3, 21, 9, 0, 0, TimeSpan.Zero));
        await using var racing = fixture.BuildServices(secondTime, Processor);
        var secondOrder = await CompletedCardOrderAsync(racing);
        var secondDispute = await DisputeAsync(racing, secondOrder, 4_000m);
        var racingStore = racing.GetRequiredService<ICardDisputeStore>();
        var first = (await racingStore.FindAsync(secondDispute.DisputeId, None))!;
        var second = (await racingStore.FindAsync(secondDispute.DisputeId, None))!;
        first.Answer("Delivered.", secondTime.GetUtcNow().AddMinutes(1));
        second.Accept(secondTime.GetUtcNow().AddMinutes(1));

        var outcomes = await Task.WhenAll(TrySaveAsync(racingStore, first), TrySaveAsync(racingStore, second));

        Assert.Equal(1, outcomes.Count(saved => saved));
        var raced = (await racingStore.FindAsync(secondDispute.DisputeId, None))!;
        Assert.Equal((2, 2), (raced.Version, raced.Events.Count));
        Assert.True(raced is { Status: CardDisputeStatus.UnderReview, Evidence: not null } or { Status: CardDisputeStatus.Lost, Evidence: null });
        Assert.Equal([1, 2], await NotificationSequencesAsync(racing, secondDispute.DisputeId));
        Assert.Equal(raced.Evidence is null ? 0 : 1, await EvidenceRowsAsync(racing, secondDispute.DisputeId));

        static async Task<bool> TrySaveAsync(ICardDisputeStore store, CardDispute dispute)
        {
            try
            {
                await store.SaveAsync(dispute, [], None);
                return true;
            }
            catch (CardDisputeConcurrencyException)
            {
                return false;
            }
        }
    }

    [Fact]
    public async Task ADisputeNeverAdded_CannotBeSaved()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedCardOrderAsync(services);
        var payment = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var neverAdded = CardDispute.Open(Guid.NewGuid(), payment, Notice($"sbx_cbk_{Guid.NewGuid():N}", payment, TimeProvider.System), DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<CardDisputeConcurrencyException>(() => services.GetRequiredService<ICardDisputeStore>().SaveAsync(neverAdded, [], None));

        Assert.Null(await services.GetRequiredService<ICardDisputeStore>().FindAsync(neverAdded.DisputeId, None));
    }

    [Fact]
    public async Task ADisputeStillGoing_IsListedForAReviewer_NearestDeadlineFirst_WhicheverMerchant_AndOneThatEnded_IsNot()
    {
        // The shared database holds every other test's disputes too, so this reads the whole list and looks only at its own.
        var time = new ManualTimeProvider(new DateTimeOffset(2044, 3, 1, 12, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var disputes = services.GetRequiredService<CardDisputeService>();
        var store = services.GetRequiredService<ICardDisputeStore>();
        var orders = new List<PaymentOrder>();
        for (var count = 0; count < 6; count++)
        {
            orders.Add(await CompletedCardOrderAsync(services)); // each of a merchant of its own
        }

        var now = time.GetUtcNow();
        var twins = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        var late = await OpenAtAsync(services, orders[0], Guid.NewGuid(), now.AddDays(9)); // stored first, due last
        var twinHigh = await OpenAtAsync(services, orders[1], twins[1], now.AddDays(5)); // the same deadline: told apart by identifier
        var twinLow = await OpenAtAsync(services, orders[2], twins[0], now.AddDays(5));
        var answered = await OpenAtAsync(services, orders[3], Guid.NewGuid(), now.AddDays(7));
        var accepted = await OpenAtAsync(services, orders[4], Guid.NewGuid(), now.AddDays(6));
        var won = await OpenAtAsync(services, orders[5], Guid.NewGuid(), now.AddDays(8));
        await disputes.AnswerAsync(orders[3].ClientId, answered.DisputeId, "Delivered.", None);
        await disputes.AcceptAsync(orders[4].ClientId, accepted.DisputeId, None);
        await disputes.AnswerAsync(orders[5].ClientId, won.DisputeId, "Delivered.", None);
        await disputes.ReceiveRulingAsync(new CardDisputeRuling(won.NetworkCaseId, CardDisputeOutcome.Won, now), None);

        var everyone = await store.ListOngoingAsync(10_000, None);

        var mine = new[] { late, twinHigh, twinLow, answered, accepted, won }.Select(dispute => dispute.DisputeId).ToHashSet();
        Assert.Equal(
            [twinLow.DisputeId, twinHigh.DisputeId, answered.DisputeId, late.DisputeId], // answered ones still wait for the network; ended ones do not
            Ids(everyone).Where(mine.Contains));
        Assert.Equal(Ids(everyone).Take(3), Ids(await store.ListOngoingAsync(3, None)));
        Assert.Equal(Ids(everyone).Take(1), Ids(await store.ListOngoingAsync(1, None)));
        var read = everyone.Single(dispute => dispute.DisputeId == answered.DisputeId);
        Assert.Equal(
            (CardDisputeStatus.UnderReview, "Delivered.", 2, orders[3].ClientId, now.AddDays(7)),
            (read.Status, read.Evidence!.Text, read.Events.Count, read.ClientId, read.RespondBy)); // the whole dispute, as the merchant sees it
    }

    [Fact]
    public async Task ADisputeThatEnded_IsListedForAReviewer_TheOneThatEndedLastFirst_WhicheverMerchant_AndOneStillGoing_IsNot()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2045, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var disputes = services.GetRequiredService<CardDisputeService>();
        var store = services.GetRequiredService<ICardDisputeStore>();
        var orders = new List<PaymentOrder>();
        for (var count = 0; count < 7; count++)
        {
            orders.Add(await CompletedCardOrderAsync(services));
        }

        var deadline = time.GetUtcNow().AddDays(7);
        var twins = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        var acceptedFirst = await OpenAtAsync(services, orders[0], Guid.NewGuid(), deadline);
        var lostByRuling = await OpenAtAsync(services, orders[1], Guid.NewGuid(), deadline);
        var twinLow = await OpenAtAsync(services, orders[2], twins[0], deadline); // ended at one moment: told apart by identifier
        var twinHigh = await OpenAtAsync(services, orders[3], twins[1], deadline);
        var wonLast = await OpenAtAsync(services, orders[4], Guid.NewGuid(), deadline);
        var going = await OpenAtAsync(services, orders[5], Guid.NewGuid(), deadline);
        var answered = await OpenAtAsync(services, orders[6], Guid.NewGuid(), deadline);

        await disputes.AcceptAsync(orders[0].ClientId, acceptedFirst.DisputeId, None); // 12:00
        time.Advance(TimeSpan.FromMinutes(5));
        await disputes.AnswerAsync(orders[4].ClientId, wonLast.DisputeId, "Delivered.", None);
        time.Advance(TimeSpan.FromMinutes(5));
        await disputes.ReceiveRulingAsync(new CardDisputeRuling(lostByRuling.NetworkCaseId, CardDisputeOutcome.Lost, time.GetUtcNow()), None); // 12:10
        time.Advance(TimeSpan.FromMinutes(10));
        await disputes.AcceptAsync(orders[2].ClientId, twinLow.DisputeId, None); // 12:20, both
        await disputes.AcceptAsync(orders[3].ClientId, twinHigh.DisputeId, None);
        time.Advance(TimeSpan.FromMinutes(10));
        var ruledAt = time.GetUtcNow(); // 12:30
        await disputes.ReceiveRulingAsync(new CardDisputeRuling(wonLast.NetworkCaseId, CardDisputeOutcome.Won, ruledAt), None);
        time.Advance(TimeSpan.FromMinutes(10));
        await disputes.AnswerAsync(orders[6].ClientId, answered.DisputeId, "Delivered.", None); // changed last, but not ended

        var everyone = await store.ListEndedAsync(10_000, None);

        var mine = new[] { acceptedFirst, lostByRuling, twinLow, twinHigh, wonLast, going, answered }.Select(dispute => dispute.DisputeId).ToHashSet();
        Assert.Equal(
            [wonLast.DisputeId, twinHigh.DisputeId, twinLow.DisputeId, lostByRuling.DisputeId, acceptedFirst.DisputeId],
            Ids(everyone).Where(mine.Contains));
        Assert.Equal(Ids(everyone).Take(2), Ids(await store.ListEndedAsync(2, None)));
        Assert.Equal(Ids(everyone).Take(1), Ids(await store.ListEndedAsync(1, None)));
        var read = everyone.Single(dispute => dispute.DisputeId == wonLast.DisputeId);
        Assert.Equal(
            (CardDisputeStatus.Won, "Delivered.", 3, (DateTimeOffset?)ruledAt, orders[4].ClientId),
            (read.Status, read.Evidence!.Text, read.Events.Count, read.DecidedAt, read.ClientId));
    }

    private static async Task<long> EvidenceRowsAsync(ServiceProvider services, Guid disputeId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM gateway.card_dispute_evidence WHERE dispute_id = @id", connection);
        command.Parameters.AddWithValue("id", disputeId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static CardInput Card(TimeProvider time) => new("4111 1111 1111 1111", 12, time.GetUtcNow().Year + 2, "737", "Asha Verma");

    /// <summary>A new merchant's 10,000 INR order, paid by card through the processor, with its crypto confirmed.</summary>
    private static async Task<PaymentOrder> CompletedCardOrderAsync(ServiceProvider services) =>
        await CompleteAsync(services, await PostgresOrders.CreateAsync(services));

    private static async Task<PaymentOrder> CompletedCardOrderForAsync(ServiceProvider services, string merchant) =>
        await CompleteAsync(services, await PostgresOrders.CreateForAsync(services, merchant));

    private static async Task<PaymentOrder> CompleteAsync(ServiceProvider services, PaymentOrder order)
    {
        var paid = await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(services.GetRequiredService<TimeProvider>()), None);
        Assert.True(paid.IsPaid);
        var sent = (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        if (sent.Status == OrderStatus.Completed)
        {
            return sent; // what the merchant owed for earlier disputes took the whole settlement: nothing was sent
        }

        var completed = await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(
            order.ClientId, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(OrderStatus.Completed, completed.Status);
        return completed;
    }

    /// <summary>The sandbox card network disputes the order's payment, and the gateway records it.</summary>
    private static Task<CardDispute> DisputeAsync(ServiceProvider services, PaymentOrder order, decimal? amount) =>
        services.GetRequiredService<SandboxDisputeSimulator>().OpenAsync(order.ClientId, order.OrderId, amount, CardDisputeReason.Fraud, None);

    private static CardDisputeNotice Notice(string caseId, PaymentAttempt payment, TimeProvider time) =>
        new(caseId, payment.RailReference!, new Money(1_000m, payment.Amount.Asset), CardDisputeReason.Fraud, time.GetUtcNow(), time.GetUtcNow().AddDays(7));

    /// <summary>A dispute of the order's card payment, put straight into the store with the identifier and deadline given.</summary>
    private static async Task<CardDispute> OpenAtAsync(ServiceProvider services, PaymentOrder order, Guid disputeId, DateTimeOffset respondBy)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var payment = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var notice = new CardDisputeNotice(
            $"sbx_cbk_{Guid.NewGuid():N}", payment.RailReference!, new Money(1_000m, payment.Amount.Asset), CardDisputeReason.Fraud, now, respondBy);
        var dispute = CardDispute.Open(disputeId, payment, notice, now);
        await AddAsync(services.GetRequiredService<ICardDisputeStore>(), dispute);
        return dispute;
    }

    private static Task AddAsync(ICardDisputeStore store, CardDispute dispute) =>
        store.AddAsync(dispute, [CardDisputePostings.Opened(dispute, GatewayProcessorProvider.ProviderName, dispute.CreatedAt)], None);

    private static Guid[] Ids(IEnumerable<CardDispute> disputes) => [.. disputes.Select(dispute => dispute.DisputeId)];

    /// <summary>A payment of a new order of the merchant, approved by the network under <paramref name="reference"/> and left as <paramref name="finish"/> says.</summary>
    private static async Task<PaymentAttempt> SeedAsync(
        ServiceProvider services, string merchant, PaymentMethod method, string reference, DateTimeOffset at, string finish)
    {
        var order = await PostgresOrders.CreateForAsync(services, merchant);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var attempt = PaymentAttempt.Start(
            Guid.NewGuid(),
            order.OrderId,
            order.ClientId,
            order.Quote.SourceAmount,
            method == PaymentMethod.Card
                ? new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", "IN")
                : new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"),
            at,
            TimeSpan.FromMinutes(10));
        await store.AddAsync(attempt, None);
        attempt.Authorize(reference, at);
        if (finish != "authorized")
        {
            attempt.Capture($"gp_pay_{Guid.NewGuid():N}", at);
            if (finish == "refunded")
            {
                attempt.MarkRecordedOnOrder(at);
                attempt.Refund($"gp_rfd_{Guid.NewGuid():N}", at);
            }
        }

        await store.SaveAsync(attempt, None);
        return attempt;
    }

    /// <summary>A refund of the payment straight to the store, past the service: "added", or the database's refusal code.</summary>
    private static async Task<string> TryRefundAsync(ServiceProvider services, PaymentOrder order, PaymentAttempt payment, decimal amount)
    {
        var refundId = Guid.NewGuid();
        var refund = MerchantRefund.Request(
            refundId, order.OrderId, payment.AttemptId, order.ClientId, new Money(amount, payment.Amount.Asset), "Returned.",
            PaymentIdentifiers.MerchantRefund(refundId), DateTimeOffset.UtcNow);
        try
        {
            await services.GetRequiredService<IMerchantRefundStore>().AddAsync(refund, None);
            return "added";
        }
        catch (PostgresException refused)
        {
            return refused.SqlState;
        }
    }

    private static async Task InsertUncommittedDisputeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PaymentOrder order, PaymentAttempt payment)
    {
        var disputeId = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.card_dispute (
                dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
                created_at, updated_at, row_version)
            VALUES (@dispute, @order, @attempt, @client, @case, @asset, 4000, 'FRAUD', 'OPEN', now(), now() + interval '7 days', now(), now(), 1)
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("dispute", disputeId);
            insert.Parameters.AddWithValue("order", order.OrderId);
            insert.Parameters.AddWithValue("attempt", payment.AttemptId);
            insert.Parameters.AddWithValue("client", order.ClientId);
            insert.Parameters.AddWithValue("case", $"sbx_cbk_{disputeId:N}");
            insert.Parameters.AddWithValue("asset", payment.Amount.Asset.Id.ToString());
            await insert.ExecuteNonQueryAsync();
        }

        await using var history = new NpgsqlCommand(
            """
            INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
            VALUES (@dispute, 1, NULL, 'OPEN', now(), 'DISPUTE_OPENED')
            """,
            connection,
            transaction);
        history.Parameters.AddWithValue("dispute", disputeId);
        await history.ExecuteNonQueryAsync();
    }

    /// <summary>The payment given back in full on <paramref name="connection"/>, as the attempt store does it, left uncommitted.</summary>
    private static async Task GiveBackUncommittedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PaymentAttempt payment)
    {
        var at = DateTimeOffset.UtcNow;
        await using (var update = new NpgsqlCommand(
            """
            UPDATE gateway.payment_attempt
               SET status = 'REFUNDED', refund_id = @refund, refunded_at = @at, updated_at = @at, row_version = row_version + 1
             WHERE attempt_id = @attempt AND status = 'CAPTURED'
            """,
            connection,
            transaction))
        {
            update.Parameters.AddWithValue("refund", $"gp_rfd_{Guid.NewGuid():N}");
            update.Parameters.AddWithValue("at", at);
            update.Parameters.AddWithValue("attempt", payment.AttemptId);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        await using var history = new NpgsqlCommand(
            """
            INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
            SELECT @attempt, max(sequence) + 1, 'CAPTURED', 'REFUNDED', @at, 'REFUNDED' FROM gateway.payment_attempt_event WHERE attempt_id = @attempt
            """,
            connection,
            transaction);
        history.Parameters.AddWithValue("attempt", payment.AttemptId);
        history.Parameters.AddWithValue("at", at);
        Assert.Equal(1, await history.ExecuteNonQueryAsync());
    }

    /// <summary>Whether a statement starting as <paramref name="statement"/> (a LIKE pattern) waits for a lock another transaction holds.</summary>
    private static async Task<bool> IsWaitingForALockAsync(NpgsqlDataSource dataSource, string statement)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND ltrim(query) LIKE @statement)", connection);
        command.Parameters.AddWithValue("statement", statement);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<int>> NotificationSequencesAsync(ServiceProvider services, Guid disputeId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT event_sequence FROM ops.outbox_message WHERE aggregate_type = @type AND aggregate_id = @id ORDER BY event_sequence", connection);
        command.Parameters.AddWithValue("type", CardDisputeNotifications.DisputeAggregate);
        command.Parameters.AddWithValue("id", disputeId);
        var sequences = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sequences.Add(reader.GetInt32(0));
        }

        return sequences;
    }
}
