using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// A payment made in a stablecoin on a payout schedule, on the real database: the time its merchant falls due to be paid is written
/// down when the gateway first finds the payment ready to settle, is the same when any instance reads it back, and decides which
/// instance sends the stablecoin, and when. A payment approved before schedules existed has no time, and is given one on the
/// gateway's first look at it, before anything is sent.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresCryptoSettlementDueTests(PostgresFixture fixture)
{
    private const string Payer = "0x2222222222222222222222222222222222222222";
    private const int Required = 12;
    private static readonly CancellationToken None = CancellationToken.None;

    // Every day at 18:00 UTC, and a day later: a payment approved at 09:00 on 10 March 2036 falls due at 18:00 on the 11th.
    private static readonly Dictionary<string, string?> DailyAtSixPlusOneDay = new()
    {
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = "18:00",
        ["Gateway:Settlement:Schedule:DelayDays"] = "1",
    };

    [Fact]
    public async Task APaymentOnADailySchedule_WaitsInTheDatabase_AndIsSentByAnotherInstanceWhenItsMerchantFallsDue()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 3, 10, 9, 0, 0, TimeSpan.Zero));
        var due = new DateTimeOffset(2036, 3, 11, 18, 0, 0, TimeSpan.Zero);
        await using var taker = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var merchant = await PostgresOrders.NewMerchantAsync(taker);
        var service = taker.GetRequiredService<CryptoPaymentService>();
        var created = await service.CreateAsync(merchant, Command(), None);
        var chain = taker.GetRequiredService<SandboxChain>();
        chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);

        var approved = await service.ProcessAsync(created.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, due), (approved.Status, approved.SettlementDueAt));

        // Another instance finds the payment approved and the merchant waiting, with the time it falls due exactly as it was written.
        await using var sender = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var waiting = await FindAsync(sender, created);
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, due), (waiting.Status, waiting.SettlementDueAt));
        Assert.Null(waiting.SettlementTransfer);
        Assert.Equal(
            [CryptoPaymentStatus.AwaitingDeposit, CryptoPaymentStatus.Confirming, CryptoPaymentStatus.Received, CryptoPaymentStatus.ReadyToSettle],
            waiting.Events.Select(step => step.To));
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE"], await KindsAsync(sender, created));
        Assert.Contains(created.PaymentId, await sender.GetRequiredService<ICryptoPaymentStore>().FindByStatusAsync([CryptoPaymentStatus.ReadyToSettle], None));

        // The sweep finds it every time and leaves it alone, writing nothing, until the last second before it is due.
        time.Advance(due - time.GetUtcNow() - TimeSpan.FromSeconds(1));
        var early = await sender.GetRequiredService<CryptoPaymentService>().ProcessAsync(created.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, null), (early.Status, early.SettlementTransfer));
        await using var beforeDue = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var stillWaiting = await FindAsync(beforeDue, created);
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, due, waiting.Version, waiting.UpdatedAt), (stillWaiting.Status, stillWaiting.SettlementDueAt, stillWaiting.Version, stillWaiting.UpdatedAt));

        // At the moment it falls due, an instance that never saw it approved sends the stablecoin.
        time.Advance(TimeSpan.FromSeconds(1));
        var sent = await sender.GetRequiredService<CryptoPaymentService>().ProcessAsync(created.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, sent.Status);

        await using var reader = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var stored = await FindAsync(reader, created);
        Assert.Equal((CryptoPaymentStatus.SettlementSent, due), (stored.Status, stored.SettlementDueAt));
        Assert.NotNull(stored.SettlementTransfer);
        Assert.Equal(due, stored.Events[^1].OccurredAt);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], await KindsAsync(reader, created));
    }

    [Fact]
    public async Task APaymentOnTheStandardSchedule_IsSentAtOnce_AndItsTimeIsReadBackAsItWasWritten()
    {
        await using var taker = fixture.BuildServices(time: null);
        var merchant = await PostgresOrders.NewMerchantAsync(taker);
        var service = taker.GetRequiredService<CryptoPaymentService>();
        var created = await service.CreateAsync(merchant, Command(), None);
        var chain = taker.GetRequiredService<SandboxChain>();
        chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);

        var sent = await service.ProcessAsync(created.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, sent.Status);
        await using var reader = fixture.BuildServices(time: null);
        var stored = await FindAsync(reader, created);
        var approvedAt = Assert.Single(stored.Events, step => step.To == CryptoPaymentStatus.ReadyToSettle).OccurredAt;
        var sentAt = Assert.Single(stored.Events, step => step.To == CryptoPaymentStatus.SettlementSent).OccurredAt;
        Assert.Equal(sent.SettlementDueAt, stored.SettlementDueAt);          // as written: the gateway's clock takes no finer time than the database keeps
        Assert.InRange(stored.SettlementDueAt!.Value, approvedAt, sentAt);   // fixed after the approval, and the merchant is sent no earlier
        Assert.NotNull(stored.SettlementTransfer);
    }

    [Fact]
    public async Task APaymentApprovedBeforeSchedulesExisted_IsGivenItsTimeOnTheGatewaysFirstLook_AndIsSentOnlyWhenItComes()
    {
        var time = new ManualTimeProvider(Start);
        await using var taker = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var merchant = await PostgresOrders.NewMerchantAsync(taker);
        var legacy = await ReadyToSettleAsync(taker, merchant);                          // approved at 09:05, with no time fixed for its merchant
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null((await FindAsync(taker, legacy)).SettlementDueAt);
        var due = new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

        await using var looker = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var looked = await looker.GetRequiredService<CryptoPaymentService>().ProcessAsync(legacy.PaymentId, None);

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, due, null), (looked.Status, looked.SettlementDueAt, looked.SettlementTransfer));
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE"], await KindsAsync(looker, legacy));

        time.Advance(due - time.GetUtcNow());
        await using var sender = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var sent = await sender.GetRequiredService<CryptoPaymentService>().ProcessAsync(legacy.PaymentId, None);

        Assert.Equal((CryptoPaymentStatus.SettlementSent, due), (sent.Status, sent.SettlementDueAt));
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], await KindsAsync(sender, legacy));
    }

    [Fact]
    public async Task TheDatabaseRefusesToSendTheStablecoinBeforeItsMerchantFallsDue_WhateverTheCodeDoes()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = fixture.BuildServices(time, settings: DailyAtSixPlusOneDay);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await ReadyToSettleAsync(services, merchant);
        time.Advance(TimeSpan.FromMinutes(5));
        var waiting = await services.GetRequiredService<CryptoPaymentService>().ProcessAsync(payment.PaymentId, None);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero), waiting.SettlementDueAt);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => InsertSentEventAsync(services, payment, Start.AddHours(1)));      // 10:00 on the 1st, the day before

        Assert.Equal("OR008", refused.SqlState);
        Assert.Contains("before its merchant falls due to be paid", refused.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDatabaseRefusesToSendTheStablecoinOfAPaymentWithNoTimeFixed_WhateverTheCodeDoes()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await ReadyToSettleAsync(services, merchant);                      // approved, and not looked at since

        var refused = await Assert.ThrowsAsync<PostgresException>(() => InsertSentEventAsync(services, payment, Start.AddHours(1)));

        Assert.Equal("OR008", refused.SqlState);
        Assert.Contains("no time is fixed", refused.MessageText, StringComparison.Ordinal);
    }

    // ---- helpers ----

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static CreateCryptoPaymentCommand Command() => new("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified);

    private static async Task<CryptoPaymentOrder> FindAsync(ServiceProvider services, CryptoPaymentOrder payment) =>
        (await services.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;

    private static async Task<List<string>> KindsAsync(ServiceProvider services, CryptoPaymentOrder payment) =>
        [.. (await services.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None)).Select(entry => entry.Kind)];

    /// <summary>
    /// A payment whose exact deposit is confirmed and approved at 09:05, saved with its deposit entry, as the gateway left it before it
    /// knew schedules: no time is fixed for its merchant, and the sweep has not looked at it.
    /// </summary>
    private static async Task<CryptoPaymentOrder> ReadyToSettleAsync(ServiceProvider services, string merchant)
    {
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var payment = (await store.FindAsync(
            (await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None)).PaymentId, None))!;
        var now = Start.AddMinutes(5);
        payment.RecordDeposit(new CryptoDeposit($"0xdeposit{payment.PaymentId:N}", Payer, payment.Quote.PayAmount, Start.AddMinutes(1), Required, null), now);
        payment.RecordConfirmations($"0xdeposit{payment.PaymentId:N}", Required, Required, now);
        payment.ApplyCompliance(new ComplianceDecision(payment.PaymentId, ComplianceOutcome.Approved, [], "test", now), now);
        await store.SaveAsync(payment, [CryptoPaymentPostings.DepositReceived(payment, "sandbox-custody", now)], None);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        return payment;
    }

    /// <summary>The step that sends the stablecoin, written straight to the history at the time given.</summary>
    private static async Task InsertSentEventAsync(ServiceProvider services, CryptoPaymentOrder payment, DateTimeOffset at)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason) " +
            "VALUES (@payment, 5, 'READY_TO_SETTLE', 'SETTLEMENT_SENT', @at, 'SETTLEMENT_BROADCAST')", connection);
        command.Parameters.AddWithValue("payment", payment.PaymentId);
        command.Parameters.AddWithValue("at", at);
        await command.ExecuteNonQueryAsync(None);
    }
}
