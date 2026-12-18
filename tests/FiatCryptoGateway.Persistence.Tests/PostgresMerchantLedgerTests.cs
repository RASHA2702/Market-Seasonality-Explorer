using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// A merchant's slice of the books on the real database: its entries are found through the order or the payment in crypto they
/// belong to, no other merchant's are, and what a merchant reads is worked out from them the same way as in memory.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantLedgerTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task EachMerchantGetsTheEntriesOfItsOwnOrdersAndPayments_InTheOrderTheyWerePosted_AndNoOthers()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var ledger = services.GetRequiredService<ILedgerStore>();
        var merchantLedger = services.GetRequiredService<IMerchantLedger>();
        var inr = services.GetRequiredService<AssetCatalog>().Get(AssetId.Parse("INR"));
        var orderA = await PostgresOrders.CreateAsync(services);
        var orderB = await PostgresOrders.CreateAsync(services);
        var paymentA = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(
            orderA.ClientId, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);
        var first = await AppendAsync(ledger, inr, EntryKinds.CryptoPurchased, orderA.OrderId, (LedgerAccount.ServiceFees(inr.Id), EntrySide.Credit, 150m), (LedgerAccount.GstPayable(inr.Id), EntrySide.Credit, 27m));
        var other = await AppendAsync(ledger, inr, EntryKinds.CryptoPurchased, orderB.OrderId, (LedgerAccount.ServiceFees(inr.Id), EntrySide.Credit, 40m));
        var second = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orderA.OrderId, (LedgerAccount.ReceivableFromMerchants(inr.Id), EntrySide.Debit, 2_500m));
        var inCrypto = await AppendAsync(ledger, inr, EntryKinds.CryptoSent, paymentA.PaymentId, (LedgerAccount.NetworkFeeRecovery(inr.Id), EntrySide.Credit, 3m));

        var a = await merchantLedger.ListEntriesAsync(orderA.ClientId, None);
        var b = await merchantLedger.ListEntriesAsync(orderB.ClientId, None);
        var nobody = await merchantLedger.ListEntriesAsync($"merchant-{Guid.NewGuid():N}", None);

        Assert.Equal([first.EntryId, second.EntryId, inCrypto.EntryId], a.Select(entry => entry.EntryId));
        Assert.Equal([other.EntryId], b.Select(entry => entry.EntryId));
        Assert.Empty(nobody);
        Assert.Equal(
            first.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.ToString())),
            a[0].Lines.Select(line => (line.Account.Code, line.Side, line.Amount.ToString()))); // every line comes back, not only a merchant's
        Assert.Equal((EntryKinds.FiatRefunded, orderA.OrderId, 2), (a[1].Kind, a[1].OrderId, a[1].Lines.Count));
        Assert.Equal((EntryKinds.CryptoSent, paymentA.PaymentId), (a[2].Kind, a[2].OrderId));
        var stray = (await merchantLedger.ListUnattributedAsync(None)).Select(entry => entry.EntryId).ToList();
        Assert.DoesNotContain(stray, id => id == first.EntryId || id == second.EntryId || id == other.EntryId || id == inCrypto.EntryId); // each has its payment
    }

    [Fact]
    public async Task AnEntryOnAMerchantsAccountThatBelongsToNoPayment_IsListedAsUnattributed_AndNoOtherIs()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var ledger = services.GetRequiredService<ILedgerStore>();
        var merchantLedger = services.GetRequiredService<IMerchantLedger>();
        var inr = services.GetRequiredService<AssetCatalog>().Get(AssetId.Parse("INR"));
        var order = await PostgresOrders.CreateAsync(services);
        var attributed = await AppendAsync(ledger, inr, EntryKinds.CryptoPurchased, order.OrderId, (LedgerAccount.ServiceFees(inr.Id), EntrySide.Credit, 150m));
        var stray = await AppendAsync(ledger, inr, "TEST_ENTRY", null, (LedgerAccount.PayableToMerchants(inr.Id), EntrySide.Credit, 5m));
        var margin = await AppendAsync(ledger, inr, "TEST_ENTRY", null, (LedgerAccount.Spread(inr.Id), EntrySide.Credit, 1m)); // a merchant account for this purpose too
        var gatewayOwn = await AppendAsync(ledger, inr, "TEST_ENTRY", null, (LedgerAccount.OwnerFunding(inr.Id), EntrySide.Credit, 9m));

        var listed = (await merchantLedger.ListUnattributedAsync(None)).Select(entry => entry.EntryId).ToList();
        var check = await services.GetRequiredService<MerchantAccountService>().CheckAsync(None);

        Assert.Contains(stray.EntryId, listed);
        Assert.Contains(margin.EntryId, listed);
        Assert.DoesNotContain(attributed.EntryId, listed);
        Assert.DoesNotContain(gatewayOwn.EntryId, listed); // touches none of a merchant's accounts
        Assert.False(check.AddUp);
        Assert.Subset(check.UnattributedEntries.ToHashSet(), listed.ToHashSet());
        Assert.Contains(stray.EntryId, check.UnattributedEntries);
    }

    [Fact]
    public async Task ACardPayment_ARefundAndADispute_ReadBackAsTheSameBooksAsInMemory()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 5, 9, 9, 0, 0, TimeSpan.Zero)); // 14:30 in India
        await using var services = fixture.BuildServices(time, Processor);
        var order = await CompletedOrderAsync(services);
        var accounts = services.GetRequiredService<MerchantAccountService>();
        var quote = order.Quote;
        var day = new DateOnly(2034, 5, 9);
        Assert.Empty((await accounts.GetBalanceAsync(order.ClientId, None)).Balance.OwedToGateway);

        await services.GetRequiredService<MerchantRefundService>().RefundAsync(
            order.ClientId, order.OrderId, new RefundCommand(2_500m, "INR", "Item returned."), None);
        await services.GetRequiredService<SandboxDisputeSimulator>().OpenAsync(order.ClientId, order.OrderId, null, CardDisputeReason.NotReceived, None);

        var balance = await accounts.GetBalanceAsync(order.ClientId, None);
        var view = await accounts.GetStatementAsync(order.ClientId, day, day, null, null, None);

        Assert.Equal(["10000.00 INR"], balance.Balance.OwedToGateway.Select(amount => amount.ToString()));
        Assert.Empty(balance.Balance.WaitingToSettle);
        Assert.Equal(
            [
                (MerchantMovementType.ServiceFee, quote.ServiceFee.ToString()),
                (MerchantMovementType.Gst, quote.Gst.ToString()),
                (MerchantMovementType.SettlementDue, quote.GrossDestinationAmount.ToString()),
                (MerchantMovementType.SettlementSent, quote.GrossDestinationAmount.ToString()),
                (MerchantMovementType.NetworkFee, quote.NetworkFee.ToString()),
                (MerchantMovementType.Refund, "2500.00 INR"),
                (MerchantMovementType.Chargeback, "7500.00 INR"),
            ],
            view.Statement.Movements.Select(movement => (movement.Type, movement.Amount.ToString())));
        Assert.All(view.Statement.Movements, movement => Assert.Equal((order.OrderId, time.GetUtcNow()), (movement.OrderId, movement.At)));
        Assert.Empty(view.Statement.Opening.OwedToGateway);
        Assert.Equal(["10000.00 INR"], view.Statement.Closing.OwedToGateway.Select(amount => amount.ToString()));

        // Another instance on the same database reads the same books.
        await using var other = fixture.BuildServices(time, Processor);
        var again = await other.GetRequiredService<MerchantAccountService>().GetStatementAsync(order.ClientId, day, day, null, null, None);
        Assert.Equal(
            view.Statement.Movements.Select(movement => (movement.EntryId, movement.Type, movement.Amount.ToString())),
            again.Statement.Movements.Select(movement => (movement.EntryId, movement.Type, movement.Amount.ToString())));
        Assert.DoesNotContain(
            (await other.GetRequiredService<MerchantAccountService>().CheckAsync(None)).UnattributedEntries,
            id => view.Statement.Movements.Any(movement => movement.EntryId == id));
    }

    /// <summary>An entry with the lines given, in one asset, and a line on a clearing account that makes it balance.</summary>
    private static async Task<JournalEntry> AppendAsync(
        ILedgerStore ledger, Asset asset, string kind, Guid? orderId, params (LedgerAccount Account, EntrySide Side, decimal Amount)[] lines)
    {
        var builder = new JournalEntryBuilder();
        var net = 0m;
        foreach (var (account, side, amount) in lines)
        {
            _ = side == EntrySide.Debit ? builder.Debit(account, new Money(amount, asset)) : builder.Credit(account, new Money(amount, asset));
            net += side == EntrySide.Debit ? amount : -amount;
        }

        var clearing = LedgerAccount.PspClearing("test", asset.Id);
        _ = net > 0 ? builder.Credit(clearing, new Money(net, asset)) : builder.Debit(clearing, new Money(-net, asset));
        var entry = builder.Build(kind, orderId, DateTimeOffset.UtcNow);
        await ledger.AppendAsync(entry, None);
        return entry;
    }

    /// <summary>A new merchant's 10,000 INR order, paid by card through the processor (a dispute needs a card), with its crypto confirmed.</summary>
    private static async Task<PaymentOrder> CompletedOrderAsync(ServiceProvider services)
    {
        var order = await PostgresOrders.CreateAsync(services);
        var card = new CardInput("4111 1111 1111 1111", 12, services.GetRequiredService<TimeProvider>().GetUtcNow().Year + 2, "737", "Asha Verma");
        Assert.True((await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, card, None)).IsPaid);
        var sent = (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        var completed = await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(
            order.ClientId, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(OrderStatus.Completed, completed.Status);
        return completed;
    }
}
