using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// A card payment on a payout schedule, on the real database: the time its merchant falls due to be paid is written down when the
/// crypto is bought, is the same when any instance reads it back, and decides which instance sends the crypto, and when. A payment
/// bought before schedules existed has no time and is sent at once.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresSettlementDueTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    // Every day at 18:00 UTC, and a day later: a payment taken at 09:00 on 10 March 2036 falls due at 18:00 on the 11th.
    private static readonly Dictionary<string, string?> DailyAtSixPlusOneDay = new()
    {
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = "18:00",
        ["Gateway:Settlement:Schedule:DelayDays"] = "1",
    };

    [Fact]
    public async Task APaymentOnADailySchedule_WaitsInTheDatabase_AndIsSentByAnotherInstanceWhenItFallsDue()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 3, 10, 9, 0, 0, TimeSpan.Zero));
        var due = new DateTimeOffset(2036, 3, 11, 18, 0, 0, TimeSpan.Zero);
        await using var taker = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var order = await PostgresOrders.CreateAsync(taker);

        var paid = await taker.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(time), None);
        Assert.True(paid.IsPaid);

        // Another instance finds the crypto bought and the merchant waiting, with the time it falls due exactly as it was written.
        await using var sender = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var waiting = await FindAsync(sender, order);
        Assert.Equal(OrderStatus.CryptoPurchased, waiting.Status);
        Assert.Equal(due, waiting.SettlementDueAt);
        Assert.Null(waiting.Transfer);
        Assert.Equal(
            [OrderStatus.AwaitingFiatPayment, OrderStatus.FiatReceived, OrderStatus.ReadyToSettle, OrderStatus.CryptoPurchased],
            waiting.Events.Select(step => step.To));
        var kinds = (await sender.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None)).Select(entry => entry.Kind).ToList();
        Assert.Contains(EntryKinds.CryptoPurchased, kinds);
        Assert.DoesNotContain(EntryKinds.CryptoSent, kinds);

        // It is found for the worker's sweep, and the sweep leaves it alone until the last second before it is due.
        Assert.Contains(order.OrderId, await sender.GetRequiredService<IOrderStore>().FindByStatusAsync([OrderStatus.CryptoPurchased], None));
        time.Advance(due - time.GetUtcNow() - TimeSpan.FromSeconds(1));
        var early = await sender.GetRequiredService<OnRampService>().ProcessAsync(order.OrderId, None);
        Assert.Equal((OrderStatus.CryptoPurchased, null), (early.Status, early.Transfer));
        await using var beforeDue = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var stillWaiting = await FindAsync(beforeDue, order);
        Assert.Equal((OrderStatus.CryptoPurchased, due), (stillWaiting.Status, stillWaiting.SettlementDueAt));

        // At the moment it falls due, an instance that never saw it bought sends the crypto.
        time.Advance(TimeSpan.FromSeconds(1));
        var sent = await sender.GetRequiredService<OnRampService>().ProcessAsync(order.OrderId, None);
        Assert.Equal(OrderStatus.CryptoSent, sent.Status);

        await using var reader = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var stored = await FindAsync(reader, order);
        Assert.Equal((OrderStatus.CryptoSent, due), (stored.Status, stored.SettlementDueAt));
        Assert.NotNull(stored.Transfer);
        Assert.Equal(due, stored.Events[^1].OccurredAt);
        var entries = await reader.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None);
        Assert.Single(entries, entry => entry.Kind == EntryKinds.CryptoPurchased);
        Assert.Single(entries, entry => entry.Kind == EntryKinds.CryptoSent);
    }

    [Fact]
    public async Task APaymentOnTheStandardSchedule_FallsDueTheMomentItsCryptoIsBought_AndIsSentAtOnce()
    {
        await using var taker = fixture.BuildServices(time: null, Processor);
        var order = await PostgresOrders.CreateAsync(taker);

        var paid = await taker.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(taker.GetRequiredService<TimeProvider>()), None);
        Assert.True(paid.IsPaid);

        await using var reader = fixture.BuildServices(time: null, Processor);
        var stored = await FindAsync(reader, order);
        var bought = Assert.Single(stored.Events, step => step.To == OrderStatus.CryptoPurchased);
        Assert.Equal(OrderStatus.CryptoSent, stored.Status);
        Assert.Equal(bought.OccurredAt, stored.SettlementDueAt); // as written: the gateway's clock takes no finer time than the database keeps
        Assert.NotNull(stored.Transfer);
    }

    [Fact]
    public async Task APaymentBoughtBeforeSchedulesExisted_HasNoTime_AndIsSentAtOnceWhateverTheScheduleIsNow()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 4, 7, 9, 0, 0, TimeSpan.Zero));
        await using var taker = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var order = await PostgresOrders.CreateAsync(taker);
        Assert.True((await taker.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(time), None)).IsPaid);
        Assert.NotNull((await FindAsync(taker, order)).SettlementDueAt);

        await ForgetTheTimeAsync(taker, order); // the row of an order bought by the gateway before it knew schedules, waiting to be sent

        await using var sender = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var legacy = await FindAsync(sender, order);
        Assert.Equal(OrderStatus.CryptoPurchased, legacy.Status);
        Assert.Null(legacy.SettlementDueAt);
        Assert.True(legacy.IsSettlementDue(time.GetUtcNow()));

        var sent = await sender.GetRequiredService<OnRampService>().ProcessAsync(order.OrderId, None);

        Assert.Equal(OrderStatus.CryptoSent, sent.Status);
        await using var reader = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var stored = await FindAsync(reader, order);
        Assert.Equal(OrderStatus.CryptoSent, stored.Status);
        Assert.Null(stored.SettlementDueAt); // an order is never given a time after it was bought
        Assert.NotNull(stored.Transfer);
    }

    [Fact]
    public async Task TheDatabaseRefusesToSendTheCryptoBeforeItsMerchantFallsDue_WhateverTheCodeDoes()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 5, 12, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var order = await PostgresOrders.CreateAsync(services);
        Assert.True((await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(time), None)).IsPaid);

        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason) " +
            "VALUES (@order, 5, 'CRYPTO_PURCHASED', 'CRYPTO_SENT', @at, 'CRYPTO_SENT')", connection);
        command.Parameters.AddWithValue("order", order.OrderId);
        command.Parameters.AddWithValue("at", time.GetUtcNow().AddHours(1)); // 10:00 on the 12th, the day before it falls due

        var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal("OR005", refused.SqlState);
    }

    private static CardInput Card(TimeProvider time) => new("4111 1111 1111 1111", 12, time.GetUtcNow().Year + 2, "737", "Asha Verma");

    private static async Task<PaymentOrder> FindAsync(ServiceProvider services, PaymentOrder order) =>
        (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;

    /// <summary>
    /// Makes the order's row as it was before the migration that added the time: with none. The database's own guards (which are
    /// proved in the SQL tests) would refuse this to any session that applies them, so this one steps outside them.
    /// </summary>
    private static async Task ForgetTheTimeAsync(ServiceProvider services, PaymentOrder order)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(None);
        await using (var disable = new NpgsqlCommand("SET LOCAL session_replication_role = replica", connection, transaction))
        {
            await disable.ExecuteNonQueryAsync(None);
        }

        await using (var forget = new NpgsqlCommand("UPDATE gateway.payment_order SET settlement_due_at = NULL WHERE order_id = @order", connection, transaction))
        {
            forget.Parameters.AddWithValue("order", order.OrderId);
            Assert.Equal(1, await forget.ExecuteNonQueryAsync(None));
        }

        await transaction.CommitAsync(None);
    }
}
