using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// What a merchant owes taken out of its payments in a stablecoin, on the real database: the decision is kept and read back the same
/// by another instance, even when the send that follows it fails, the debt read from the books goes down, and the database holds the
/// rules whatever the code does.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresCryptoPaymentSetOffTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private const string Payer = "0x5555555555555555555555555555555555555555";
    private const int Required = 12;
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task PartOfASettlement_IsTakenForARefund_KeptOnThePayment_AndReadBackTheSameByAnotherInstance()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2038, 1, 12, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var first = await CompletedOrderAsync(services, await PostgresOrders.CreateAsync(services));
        await RefundAsync(services, first, 2_500m);
        Assert.Equal(2_500m, await services.GetRequiredService<IMerchantLedger>().OwedAsync(first.ClientId, AssetId.Fiat("INR"), None));

        var payment = await PayAsync(services, first.ClientId);

        await using var other = fixture.BuildServices(time, Processor);
        var stored = await FindAsync(other, payment);
        var terms = (StablecoinTerms)stored.Quote.Settlement;
        var taken = Money.RoundDown(2_500m * stored.Quote.MarketRate, terms.Amount.Asset);
        Assert.Equal(CryptoPaymentStatus.Completed, stored.Status);
        Assert.Equal((2_500m, taken.Amount, stored.Quote.MarketRate), (stored.SetOff!.Repaid.Amount, stored.SetOff.Taken.Amount, stored.SetOff.Rate));
        Assert.Equal(payment.SetOff, stored.SetOff);
        Assert.Equal(terms.Amount.Subtract(taken), stored.SettlementTransfer!.Amount);
        Assert.Equal(stored.SettlementTransfer.Amount, stored.AmountToSend);
        Assert.Equal(0m, await other.GetRequiredService<IMerchantLedger>().OwedAsync(first.ClientId, AssetId.Fiat("INR"), None));
        var entries = await other.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None);
        Assert.Equal(
            [EntryKinds.CryptoReceived, EntryKinds.CryptoSettlementDue, EntryKinds.SettlementSetOff, EntryKinds.CryptoSent],
            entries.Select(entry => entry.Kind));
        Assert.Equal(4, entries.Single(entry => entry.Kind == EntryKinds.SettlementSetOff).Lines.Count);
    }

    [Fact]
    public async Task ASettlementTakenWhole_CompletesThePaymentWithNothingSent_OnTheRealDatabase()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2038, 3, 16, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var first = await CompletedOrderAsync(services, await PostgresOrders.CreateAsync(services));
        await RefundAsync(services, first, 10_000m);

        var payment = await PayAsync(services, first.ClientId, 5_000m);

        await using var other = fixture.BuildServices(time, Processor);
        var stored = await FindAsync(other, payment);
        Assert.Equal((CryptoPaymentStatus.Completed, null, "SETTLED_BY_SET_OFF"), (stored.Status, stored.SettlementTransfer, stored.Events[^1].Reason));
        Assert.Equal(((StablecoinTerms)stored.Quote.Settlement).Amount, stored.SetOff!.Taken);
        Assert.Equal(10_000m - stored.SetOff.Repaid.Amount, await other.GetRequiredService<IMerchantLedger>().OwedAsync(first.ClientId, AssetId.Fiat("INR"), None));
        Assert.Equal(
            [EntryKinds.CryptoReceived, EntryKinds.CryptoSettlementDue, EntryKinds.SettlementSetOff, EntryKinds.SettlementClosed],
            (await other.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None)).Select(entry => entry.Kind));
    }

    [Fact]
    public async Task ADecisionIsKeptWhenTheSendFails_AndAnotherInstanceSendsTheSameAmountWithoutDecidingAgain()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2038, 5, 18, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(
            time, Processor, configure: collection => collection.AddSingleton<ICryptoPaymentProvider>(provider =>
                new SettlementOutage(provider.GetRequiredService<SandboxCryptoPaymentProvider>())));
        var first = await CompletedOrderAsync(services, await PostgresOrders.CreateAsync(services));
        await RefundAsync(services, first, 2_500m);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var created = await service.CreateAsync(first.ClientId, Command(5_000m), None);
        var chain = services.GetRequiredService<SandboxChain>();
        chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);

        ((SettlementOutage)services.GetRequiredService<ICryptoPaymentProvider>()).Down = true;
        await Assert.ThrowsAsync<TimeoutException>(() => service.ProcessAsync(created.PaymentId, None)); // set off, then the partner does not answer

        await using var other = fixture.BuildServices(time, Processor);
        var waiting = await FindAsync(other, created);
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, null), (waiting.Status, waiting.SettlementTransfer));
        var decided = waiting.SetOff!;
        Assert.Equal(2_500m, decided.Repaid.Amount);
        Assert.Equal(0m, await other.GetRequiredService<IMerchantLedger>().OwedAsync(first.ClientId, AssetId.Fiat("INR"), None)); // already counted as repaid

        var sent = await other.GetRequiredService<CryptoPaymentService>().ProcessAsync(created.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, sent.Status);
        Assert.Equal(decided, sent.SetOff);
        Assert.Equal(((StablecoinTerms)sent.Quote.Settlement).Amount.Subtract(decided.Taken), sent.SettlementTransfer!.Amount);
        Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(created.PaymentId, None), entry => entry.Kind == EntryKinds.SettlementSetOff);
    }

    [Fact]
    public async Task TheDatabaseRefusesToChangeADecidedSetOff_WhateverTheCodeDoes()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2038, 7, 20, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await PayAsync(services, merchant);
        Assert.NotNull(payment.SetOff); // decided, taking nothing

        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var change = new NpgsqlCommand("UPDATE gateway.crypto_payment SET set_off = NULL WHERE payment_id = @payment", connection);
        change.Parameters.AddWithValue("payment", payment.PaymentId);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => change.ExecuteNonQueryAsync());

        Assert.Equal("OR011", refused.SqlState);
    }

    // ---- helpers ----

    private static CreateCryptoPaymentCommand Command(decimal inr = 10_000m) => new("INR", inr, "USDC@ethereum", SandboxCustomerDirectory.Verified);

    private static async Task<CryptoPaymentOrder> FindAsync(ServiceProvider services, CryptoPaymentOrder payment) =>
        (await services.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;

    /// <summary>A payment taken all the way: deposited, confirmed, approved, set off, sent and confirmed (or closed, with nothing to send).</summary>
    private static async Task<CryptoPaymentOrder> PayAsync(ServiceProvider services, string merchant, decimal inr = 10_000m)
    {
        var service = services.GetRequiredService<CryptoPaymentService>();
        var created = await service.CreateAsync(merchant, Command(inr), None);
        var chain = services.GetRequiredService<SandboxChain>();
        chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);
        await service.ProcessAsync(created.PaymentId, None);
        chain.Mine(Required);
        return await service.ProcessAsync(created.PaymentId, None);
    }

    private static async Task<PaymentOrder> CompletedOrderAsync(ServiceProvider services, PaymentOrder order)
    {
        var card = new CardInput("4111 1111 1111 1111", 12, services.GetRequiredService<TimeProvider>().GetUtcNow().Year + 2, "737", "Asha Verma");
        Assert.True((await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, card, None)).IsPaid);
        var settled = (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        if (settled.Status == OrderStatus.Completed)
        {
            return settled;
        }

        return await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(
            order.ClientId, order.OrderId, settled.Transfer!.TransactionHash, 100, None);
    }

    private static Task<MerchantRefund> RefundAsync(ServiceProvider services, PaymentOrder order, decimal amount) =>
        services.GetRequiredService<MerchantRefundService>().RefundAsync(
            order.ClientId, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    /// <summary>The sandbox custody partner, which can be made to fail to send the merchant its payout, as a real one sometimes does.</summary>
    private sealed class SettlementOutage(ICryptoPaymentProvider inner) : ICryptoPaymentProvider
    {
        public bool Down { get; set; }

        public string Name => inner.Name;

        public Task<string> AllocateDepositAddressAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) =>
            inner.AllocateDepositAddressAsync(payment, cancellationToken);

        public Task<IReadOnlyList<ObservedDeposit>> ListDepositsAsync(string address, Asset asset, CancellationToken cancellationToken) =>
            inner.ListDepositsAsync(address, asset, cancellationToken);

        public Task<int> GetConfirmationsAsync(string transactionHash, CancellationToken cancellationToken) =>
            inner.GetConfirmationsAsync(transactionHash, cancellationToken);

        public Task<CryptoTransfer> SettleAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) =>
            Down ? throw new TimeoutException("The custody partner did not answer.") : inner.SettleAsync(payment, cancellationToken);

        public Task<CryptoRefund> RefundAsync(CryptoPaymentOrder payment, Money feeKept, CancellationToken cancellationToken) =>
            inner.RefundAsync(payment, feeKept, cancellationToken);
    }
}
