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

/// <summary>Merchants' refunds on the real database: stored with their history, books and notifications, and held to the money's rules.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantRefundTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ARefund_IsStoredWithItsHistory_BookedAndNotified_AndReadBackByAnotherInstance()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2033, 4, 7, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedOrderAsync(services);

        var refund = await services.GetRequiredService<MerchantRefundService>().RefundAsync(
            order.ClientId, order.OrderId, new RefundCommand(2_500m, "INR", "  Item returned by the customer. "), None);

        Assert.Equal(MerchantRefundStatus.Succeeded, refund.Status);
        await using var other = fixture.BuildServices(time, Processor);
        var store = other.GetRequiredService<IMerchantRefundStore>();
        var stored = (await store.FindAsync(refund.RefundId, None))!;
        Assert.Equal(
            (order.OrderId, refund.AttemptId, order.ClientId, 2_500m, "INR", "Item returned by the customer.", refund.ProviderRefundId),
            (stored.OrderId, stored.AttemptId, stored.ClientId, stored.Amount.Amount, stored.Amount.Asset.Id.ToString(), stored.Reason, stored.ProviderRefundId));
        Assert.Equal((MerchantRefundStatus.Succeeded, time.GetUtcNow(), 2), (stored.Status, stored.RefundedAt!.Value, stored.Version));
        Assert.Equal(
            [(1, (MerchantRefundStatus?)null, MerchantRefundStatus.Pending, "REFUND_REQUESTED"), (2, MerchantRefundStatus.Pending, MerchantRefundStatus.Succeeded, "REFUNDED")],
            stored.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.Reason)));
        Assert.Equal([refund.RefundId], (await store.ListForOrderAsync(order.OrderId, None)).Select(listed => listed.RefundId));
        Assert.DoesNotContain(await store.ListPendingAsync(10_000, None), pending => pending.RefundId == refund.RefundId);
        Assert.Contains(await store.ListRefundedBetweenAsync(time.GetUtcNow(), time.GetUtcNow().AddSeconds(1), None), done => done.RefundId == refund.RefundId);
        Assert.Empty(await store.ListRefundedBetweenAsync(time.GetUtcNow().AddSeconds(1), time.GetUtcNow().AddDays(1), None));
        Assert.DoesNotContain( // a window ends just before its end: a refund at that moment is the next window's
            await store.ListRefundedBetweenAsync(time.GetUtcNow().AddDays(-1), time.GetUtcNow(), None), done => done.RefundId == refund.RefundId);
        Assert.Equal(0m, await store.GetPendingAmountAsync(order.ClientId, AssetId.Fiat("INR"), None)); // a refund the network confirmed is in the books, not pending
        Assert.Equal(0m, await store.GetPendingAmountAsync(order.ClientId, AssetId.Fiat("USD"), None));

        var booked = Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.FiatRefunded);
        Assert.Equal((GatewayProcessorProvider.ProviderName, refund.ProviderRefundId, 2_500m), (booked.External!.Provider, booked.External.Id, booked.External.Amount.Amount));
        Assert.Equal([1, 2], await NotificationSequencesAsync(other, refund.RefundId));
    }

    [Fact]
    public async Task ASaveFromAStaleCopy_IsRefused_AndChangesNothing()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedOrderAsync(services);
        var store = services.GetRequiredService<IMerchantRefundStore>();
        var refund = await AddPendingAsync(services, order, 1_000m);
        var stale = (await store.FindAsync(refund.RefundId, None))!;

        await CompleteAsync(store, refund); // the refund just added is at the stored version, so it saves as it is

        await Assert.ThrowsAsync<RefundConcurrencyException>(() => CompleteAsync(store, stale));
        Assert.Equal(2, (await store.FindAsync(refund.RefundId, None))!.Version);
        Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.FiatRefunded);
        Assert.Equal([1, 2], await NotificationSequencesAsync(services, refund.RefundId));
    }

    [Fact]
    public async Task AReusedIdentifier_IsAProgrammingError_NotARace()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedOrderAsync(services);
        var store = services.GetRequiredService<IMerchantRefundStore>();
        var refund = await AddPendingAsync(services, order, 1_000m);
        var attempt = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;

        var sameProviderId = MerchantRefund.Request(
            Guid.NewGuid(), order.OrderId, attempt.AttemptId, order.ClientId, new Money(1m, attempt.Amount.Asset), "Returned.", refund.ProviderRefundId, DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync(sameProviderId, None));
        Assert.Single(await store.ListForOrderAsync(order.OrderId, None));
    }

    [Fact]
    public async Task TwoInstancesAddingRefundsAtOnce_ThatTogetherExceedThePayment_OneIsRefusedByTheDatabase()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        await using var second = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedOrderAsync(services);
        var attempt = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;

        // Straight to the stores, past the service and its lock: the database alone keeps the total within what was taken.
        var outcomes = await Task.WhenAll(
            TryAddAsync(services, order, attempt, 6_000m),
            TryAddAsync(second, order, attempt, 6_000m));

        Assert.Equal(["RF003", "added"], outcomes.Order(StringComparer.Ordinal));
        Assert.Single(await services.GetRequiredService<IMerchantRefundStore>().ListForOrderAsync(order.OrderId, None));
    }

    [Fact]
    public async Task ARefundOfAPaymentBeingRefundedElsewhere_WaitsForIt_AndIsThenJudgedWithIt()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await CompletedOrderAsync(services);
        var attempt = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        // Another instance is adding a refund of 6,000 and has not committed yet.
        await using var other = await dataSource.OpenConnectionAsync();
        await using var open = await other.BeginTransactionAsync();
        await InsertUncommittedAsync(other, open, order, attempt, 6_000m);

        var second = TryAddAsync(services, order, attempt, 6_000m);
        var giveUpAt = DateTime.UtcNow.AddSeconds(30);
        while (!second.IsCompleted && !await IsWaitingForALockAsync(dataSource) && DateTime.UtcNow < giveUpAt)
        {
            await Task.Delay(20);
        }

        Assert.False(second.IsCompleted, "the second refund was judged without waiting for the first to commit");
        await open.CommitAsync();
        Assert.Equal("RF003", await second); // judged with the first one counted: 12,000 is more than the 10,000 taken
    }

    [Fact]
    public async Task ThePendingRefunds_AreListedOldestFirst_AndLeaveTheListOnceDone()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero)); // before every other test's refunds
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedOrderAsync(services);
        var store = services.GetRequiredService<IMerchantRefundStore>();
        var older = await AddPendingAsync(services, order, 1_000m);
        time.Advance(TimeSpan.FromMinutes(1));
        var newer = await AddPendingAsync(services, order, 2_000m);

        Assert.Equal([older.RefundId, newer.RefundId], Mine(await store.ListPendingAsync(10_000, None)));
        Assert.Equal(3_000m, await store.GetPendingAmountAsync(order.ClientId, AssetId.Fiat("INR"), None)); // both are still waiting for the network
        Assert.Equal(0m, await store.GetPendingAmountAsync(order.ClientId, AssetId.Fiat("USD"), None)); // and both are in rupees: none in dollars

        await CompleteAsync(store, (await store.FindAsync(older.RefundId, None))!);
        Assert.Equal(2_000m, await store.GetPendingAmountAsync(order.ClientId, AssetId.Fiat("INR"), None)); // the confirmed one has left

        Assert.Equal([newer.RefundId], Mine(await store.ListPendingAsync(10_000, None)));
        Assert.Equal([older.RefundId, newer.RefundId], (await store.ListForOrderAsync(order.OrderId, None)).Select(refund => refund.RefundId));

        IEnumerable<Guid> Mine(IEnumerable<MerchantRefund> refunds) =>
            refunds.Where(refund => refund.OrderId == order.OrderId).Select(refund => refund.RefundId);
    }

    [Fact]
    public async Task ADayWithARefund_ReconcilesCleanly_AgainstTheRealLedger()
    {
        // A day far from every other test's, so only this test's payments are in its report and its books.
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 5, 12, 12, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedOrderAsync(services);
        await services.GetRequiredService<MerchantRefundService>().RefundAsync(
            order.ClientId, order.OrderId, new RefundCommand(2_500m, "INR", "Item returned."), None);

        time.Advance(TimeSpan.FromHours(13)); // 06:30 IST the next day
        var runs = await services.GetRequiredService<ReconciliationService>().RunAsync(new DateOnly(2034, 5, 12), None);

        var run = Assert.Single(runs, entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((2, 2, 2), (run.ReportLines, run.LedgerEntries, run.Matched)); // the payment and the refund
        Assert.Empty(run.Discrepancies);
    }

    /// <summary>A new merchant's 10,000 INR order, paid by UPI through the processor, with its crypto confirmed.</summary>
    private static async Task<PaymentOrder> CompletedOrderAsync(ServiceProvider services)
    {
        var order = await PostgresOrders.CreateAsync(services);
        Assert.True((await services.GetRequiredService<PaymentProcessor>().PayWithTestUpiAsync(order.OrderId, None)).IsPaid);
        var sent = (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        var completed = await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(
            order.ClientId, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(OrderStatus.Completed, completed.Status);
        return completed;
    }

    private static async Task<MerchantRefund> AddPendingAsync(ServiceProvider services, PaymentOrder order, decimal amount)
    {
        var attempt = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var refundId = Guid.NewGuid();
        var refund = MerchantRefund.Request(
            refundId, order.OrderId, attempt.AttemptId, order.ClientId, new Money(amount, attempt.Amount.Asset), "Returned.",
            PaymentIdentifiers.MerchantRefund(refundId), services.GetRequiredService<TimeProvider>().GetUtcNow());
        await services.GetRequiredService<IMerchantRefundStore>().AddAsync(refund, None);
        return refund;
    }

    private static Task CompleteAsync(IMerchantRefundStore store, MerchantRefund refund)
    {
        var now = DateTimeOffset.UtcNow;
        refund.Complete(now, now);
        return store.SaveAsync(refund, [MerchantRefundPostings.Refunded(refund, GatewayProcessorProvider.ProviderName, now)], None);
    }

    private static async Task<string> TryAddAsync(ServiceProvider services, PaymentOrder order, PaymentAttempt attempt, decimal amount)
    {
        var refundId = Guid.NewGuid();
        var refund = MerchantRefund.Request(
            refundId, order.OrderId, attempt.AttemptId, order.ClientId, new Money(amount, attempt.Amount.Asset), "Returned.",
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

    private static async Task InsertUncommittedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, PaymentOrder order, PaymentAttempt attempt, decimal amount)
    {
        var refundId = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.merchant_refund (
                refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at,
                updated_at, refunded_at, row_version)
            VALUES (@refund, @order, @attempt, @client, @asset, @amount, 'Returned.', @provider, 'PENDING', now(), now(), NULL, 1)
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("refund", refundId);
            insert.Parameters.AddWithValue("order", order.OrderId);
            insert.Parameters.AddWithValue("attempt", attempt.AttemptId);
            insert.Parameters.AddWithValue("client", order.ClientId);
            insert.Parameters.AddWithValue("asset", attempt.Amount.Asset.Id.ToString());
            insert.Parameters.AddWithValue("amount", amount);
            insert.Parameters.AddWithValue("provider", PaymentIdentifiers.MerchantRefund(refundId));
            await insert.ExecuteNonQueryAsync();
        }

        await using var history = new NpgsqlCommand(
            """
            INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
            VALUES (@refund, 1, NULL, 'PENDING', now(), 'REFUND_REQUESTED')
            """,
            connection,
            transaction);
        history.Parameters.AddWithValue("refund", refundId);
        await history.ExecuteNonQueryAsync();
    }

    /// <summary>Whether a refund being added is waiting for a lock another transaction holds.</summary>
    private static async Task<bool> IsWaitingForALockAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE 'INSERT INTO gateway.merchant_refund (%')",
            connection);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<int>> NotificationSequencesAsync(ServiceProvider services, Guid refundId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT event_sequence FROM ops.outbox_message WHERE aggregate_type = @type AND aggregate_id = @id ORDER BY event_sequence", connection);
        command.Parameters.AddWithValue("type", MerchantRefundNotifications.RefundAggregate);
        command.Parameters.AddWithValue("id", refundId);
        var sequences = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sequences.Add(reader.GetInt32(0));
        }

        return sequences;
    }
}
