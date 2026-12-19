using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// What a merchant owes taken out of its card or UPI settlements, on the real database: the decision is kept and read back the same by
/// another instance, the debt read from the books goes down, and the database holds the rules whatever the code does.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresSettlementSetOffTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task PartOfASettlement_IsTakenForARefund_KeptOnTheOrder_AndReadBackTheSameByAnotherInstance()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2037, 3, 9, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var first = await CompletedOrderAsync(services, await PostgresOrders.CreateAsync(services));
        await RefundAsync(services, first, 2_500m);
        var ledger = services.GetRequiredService<IMerchantLedger>();
        Assert.Equal(2_500m, await ledger.OwedAsync(first.ClientId, AssetId.Fiat("INR"), None));

        var order = await CompletedOrderAsync(services, await PostgresOrders.CreateForAsync(services, first.ClientId));

        await using var other = fixture.BuildServices(time, Processor);
        var stored = (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        var taken = Money.RoundDown(2_500m * stored.Quote.MarketRate, stored.Quote.DestinationAmount.Asset);
        Assert.Equal((2_500m, taken.Amount, stored.Quote.MarketRate), (stored.SetOff!.Repaid.Amount, stored.SetOff.Taken.Amount, stored.SetOff.Rate));
        Assert.Equal(order.SetOff, stored.SetOff);
        Assert.Equal(stored.Quote.DestinationAmount.Subtract(taken), stored.Transfer!.Amount);
        Assert.Equal(0m, await other.GetRequiredService<IMerchantLedger>().OwedAsync(first.ClientId, AssetId.Fiat("INR"), None));
        var setOff = Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.SettlementSetOff);
        Assert.Equal(4, setOff.Lines.Count);
    }

    [Fact]
    public async Task ASettlementTakenWhole_CompletesTheOrderWithNothingSent_OnTheRealDatabase()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2037, 3, 10, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var first = await CompletedOrderAsync(services, await PostgresOrders.CreateAsync(services));
        await RefundAsync(services, first, 10_000m);

        var order = await CompletedOrderAsync(services, await PostgresOrders.CreateForAsync(services, first.ClientId, amount: 5_000m));

        await using var other = fixture.BuildServices(time, Processor);
        var stored = (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        Assert.Equal((OrderStatus.Completed, null, "SETTLED_BY_SET_OFF"), (stored.Status, stored.Transfer, stored.Events[^1].Reason));
        Assert.Equal(stored.Quote.DestinationAmount, stored.SetOff!.Taken);
        Assert.Equal(10_000m - stored.SetOff.Repaid.Amount, await other.GetRequiredService<IMerchantLedger>().OwedAsync(first.ClientId, AssetId.Fiat("INR"), None));
        Assert.Contains(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.SettlementClosed);
    }

    [Fact]
    public async Task TheDatabaseRefusesToChangeADecidedSetOff_OrToSendAnOrderWhole_WhateverTheCodeDoes()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2037, 3, 11, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedOrderAsync(services, await PostgresOrders.CreateAsync(services));
        Assert.NotNull(order.SetOff); // decided, taking nothing

        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var change = new NpgsqlCommand("UPDATE gateway.payment_order SET set_off = NULL WHERE order_id = @order", connection);
        change.Parameters.AddWithValue("order", order.OrderId);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => change.ExecuteNonQueryAsync());

        Assert.Equal("OR009", refused.SqlState);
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
}
