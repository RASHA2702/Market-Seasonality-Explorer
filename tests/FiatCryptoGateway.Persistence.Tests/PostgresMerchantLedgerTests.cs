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

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// A merchant's slice of the books on the real database: its entries are found through the order or the payment in crypto they
/// belong to, no other merchant's are, and what a merchant reads is worked out from them the same way as in memory.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantLedgerTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private const string Payer = "0x2222222222222222222222222222222222222222";
    private const int Required = 12;
    private static readonly CancellationToken None = CancellationToken.None;

    // Every day at 18:00 UTC, and a day later: a payment taken at 09:00 on 2 June 2036 falls due at 18:00 on the 3rd.
    private static readonly Dictionary<string, string?> DailyAtSixPlusOneDay = new()
    {
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = "18:00",
        ["Gateway:Settlement:Schedule:DelayDays"] = "1",
    };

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
    public async Task WhatAMerchantOwes_IsAddedUpInTheDatabase_FromItsOwnOrdersAndPaymentsAndOneAsset_LikeInMemory()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var ledger = services.GetRequiredService<ILedgerStore>();
        var merchantLedger = services.GetRequiredService<IMerchantLedger>();
        var catalog = services.GetRequiredService<AssetCatalog>();
        var inr = catalog.Get(AssetId.Parse("INR"));
        var usdc = catalog.Get(AssetId.Parse("USDC@ethereum"));
        var orderA = await PostgresOrders.CreateAsync(services);
        var orderB = await PostgresOrders.CreateAsync(services);
        var paymentA = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(
            orderA.ClientId, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);
        var owedInr = LedgerAccount.ReceivableFromMerchants(inr.Id);
        _ = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orderA.OrderId, (owedInr, EntrySide.Debit, 2_500m));
        _ = await AppendAsync(ledger, inr, EntryKinds.Chargeback, orderA.OrderId, (owedInr, EntrySide.Debit, 7_500.25m));
        _ = await AppendAsync(ledger, inr, EntryKinds.ChargebackReversed, paymentA.PaymentId, (owedInr, EntrySide.Credit, 1_000m)); // a payment in crypto of the same merchant
        _ = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orderB.OrderId, (owedInr, EntrySide.Debit, 40m));
        _ = await AppendAsync(ledger, usdc, EntryKinds.FiatRefunded, orderA.OrderId, (LedgerAccount.ReceivableFromMerchants(usdc.Id), EntrySide.Debit, 5m));
        _ = await AppendAsync(ledger, inr, EntryKinds.CryptoSent, orderA.OrderId, (LedgerAccount.PayableToMerchants(inr.Id), EntrySide.Debit, 99m)); // not what is owed

        Assert.Equal(9_000.25m, await merchantLedger.OwedAsync(orderA.ClientId, inr.Id, None)); // 2,500 + 7,500.25 less the 1,000 given back
        Assert.Equal(40m, await merchantLedger.OwedAsync(orderB.ClientId, inr.Id, None));
        Assert.Equal(5m, await merchantLedger.OwedAsync(orderA.ClientId, usdc.Id, None));
        Assert.Equal(0m, await merchantLedger.OwedAsync(orderB.ClientId, usdc.Id, None));
        Assert.Equal(0m, await merchantLedger.OwedAsync($"merchant-{Guid.NewGuid():N}", inr.Id, None));
        foreach (var (client, asset) in new[] { (orderA.ClientId, inr), (orderB.ClientId, inr), (orderA.ClientId, usdc) })
        {
            // The database adds it up the way the books do in memory.
            Assert.Equal(MerchantBooks.Owed(await merchantLedger.ListEntriesAsync(client, None), asset.Id), await merchantLedger.OwedAsync(client, asset.Id, None));
        }
    }

    [Fact]
    public async Task TheMerchantsThatOwe_AreAddedUpInTheDatabaseByMerchantAndAsset_AndOnlyThoseThatOweSomethingAreListed()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var ledger = services.GetRequiredService<ILedgerStore>();
        var merchantLedger = services.GetRequiredService<IMerchantLedger>();
        var catalog = services.GetRequiredService<AssetCatalog>();
        var inr = catalog.Get(AssetId.Parse("INR"));
        var usdc = catalog.Get(AssetId.Parse("USDC@ethereum"));
        var orderA = await PostgresOrders.CreateAsync(services);
        var orderB = await PostgresOrders.CreateAsync(services);
        var orderC = await PostgresOrders.CreateAsync(services);
        var orderD = await PostgresOrders.CreateAsync(services);
        var paymentA = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(
            orderA.ClientId, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);
        var owedInr = LedgerAccount.ReceivableFromMerchants(inr.Id);
        _ = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orderA.OrderId, (owedInr, EntrySide.Debit, 2_500m));
        _ = await AppendAsync(ledger, inr, EntryKinds.Chargeback, orderA.OrderId, (owedInr, EntrySide.Debit, 7_500.25m));
        _ = await AppendAsync(ledger, inr, EntryKinds.ChargebackReversed, paymentA.PaymentId, (owedInr, EntrySide.Credit, 1_000m)); // a payment in crypto of the same merchant
        _ = await AppendAsync(ledger, usdc, EntryKinds.FiatRefunded, orderA.OrderId, (LedgerAccount.ReceivableFromMerchants(usdc.Id), EntrySide.Debit, 5m));
        _ = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orderB.OrderId, (owedInr, EntrySide.Debit, 40m));
        _ = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orderC.OrderId, (owedInr, EntrySide.Debit, 600m));
        _ = await AppendAsync(ledger, inr, EntryKinds.SettlementSetOff, orderC.OrderId, (owedInr, EntrySide.Credit, 600m));   // repaid in full
        _ = await AppendAsync(ledger, inr, EntryKinds.ChargebackReversed, orderD.OrderId, (owedInr, EntrySide.Credit, 10m)); // owes nothing, is only owed
        _ = await AppendAsync(ledger, inr, EntryKinds.CryptoSent, orderB.OrderId, (LedgerAccount.PayableToMerchants(inr.Id), EntrySide.Debit, 99m)); // not what is owed
        string[] ours = [orderA.ClientId, orderB.ClientId, orderC.ClientId, orderD.ClientId]; // the database is shared with other tests' merchants

        var listed = (await merchantLedger.ListOwingAsync(None)).Where(row => ours.Contains(row.ClientId)).ToList();

        Assert.Equal(
            new (string ClientId, string Asset, decimal Amount)[]
            {
                (orderA.ClientId, inr.Id.ToString(), 9_000.25m), // 2,500 + 7,500.25 less the 1,000 given back
                (orderA.ClientId, usdc.Id.ToString(), 5m),
                (orderB.ClientId, inr.Id.ToString(), 40m),
            }.OrderBy(row => row.ClientId, StringComparer.Ordinal).ThenBy(row => row.Asset, StringComparer.Ordinal),
            listed.Select(row => (row.ClientId, Asset: row.Owed.Asset.Id.ToString(), row.Owed.Amount))
                .OrderBy(row => row.ClientId, StringComparer.Ordinal).ThenBy(row => row.Asset, StringComparer.Ordinal));
        foreach (var row in listed)
        {
            // The database adds it up the way it does for one merchant, and the way the books do in memory.
            Assert.Equal(await merchantLedger.OwedAsync(row.ClientId, row.Owed.Asset.Id, None), row.Owed.Amount);
            Assert.Equal(MerchantBooks.Owed(await merchantLedger.ListEntriesAsync(row.ClientId, None), row.Owed.Asset.Id), row.Owed.Amount);
        }

        // What a reviewer is shown: merchant A owes in two assets from the day of its first refund; none of the others has anything waiting.
        var firstRefundAt = (await merchantLedger.ListEntriesAsync(orderA.ClientId, None))[0].PostedAt;
        var view = (await services.GetRequiredService<MerchantAccountService>().ListOwingAsync(nothingWaitingOnly: false, None)).Single(merchant => merchant.ClientId == orderA.ClientId);
        Assert.Equal(2, view.Debts.Count);
        Assert.Equal(firstRefundAt, view.OwingSince);
        Assert.Null(view.NextSettlementAt);
    }

    [Fact]
    public async Task TheMerchantsThatOwe_AreListedByMerchantFirstAndThenByAsset_NotByAssetFirst()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var ledger = services.GetRequiredService<ILedgerStore>();
        var merchantLedger = services.GetRequiredService<IMerchantLedger>();
        var catalog = services.GetRequiredService<AssetCatalog>();
        var inr = catalog.Get(AssetId.Parse("INR"));
        var usdc = catalog.Get(AssetId.Parse("USDC@ethereum"));
        var orders = new[] { await PostgresOrders.CreateAsync(services), await PostgresOrders.CreateAsync(services) }
            .OrderBy(order => order.ClientId, StringComparer.Ordinal).ToList();
        // The merchant that sorts first owes in USDC and the one that sorts second owes in rupees, which sort before USDC: a list by
        // merchant keeps them in that order, a list by asset would swap them.
        _ = await AppendAsync(ledger, usdc, EntryKinds.FiatRefunded, orders[0].OrderId, (LedgerAccount.ReceivableFromMerchants(usdc.Id), EntrySide.Debit, 5m));
        _ = await AppendAsync(ledger, inr, EntryKinds.FiatRefunded, orders[1].OrderId, (LedgerAccount.ReceivableFromMerchants(inr.Id), EntrySide.Debit, 40m));

        var listed = (await merchantLedger.ListOwingAsync(None)).Where(row => row.ClientId == orders[0].ClientId || row.ClientId == orders[1].ClientId).ToList();

        Assert.Equal(
            [(orders[0].ClientId, usdc.Id.ToString()), (orders[1].ClientId, inr.Id.ToString())],
            listed.Select(row => (row.ClientId, row.Owed.Asset.Id.ToString())));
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

    [Fact]
    public async Task TheMerchantsNextSettlement_IsTheEarliestTimeAmongItsWaitingOrdersAndPayments_AndNoOtherMerchantCounts()
    {
        // On a daily schedule with a cut-off at 18:00 and a day's delay, a payment bought up to 18:00 on a day falls due at 18:00 the
        // next day, and one bought after it a day later: so one bought on the 2nd at 09:00 falls due on the 3rd at 18:00, at 19:00
        // on the 2nd on the 4th at 18:00, and so on.
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 6, 2, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor, DailyAtSixPlusOneDay);
        var ledger = services.GetRequiredService<IMerchantLedger>();
        var processor = services.GetRequiredService<PaymentProcessor>();
        var onRamp = services.GetRequiredService<OnRampService>();
        var payments = services.GetRequiredService<CryptoPaymentService>();
        var chain = services.GetRequiredService<SandboxChain>();
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var other = await PostgresOrders.NewMerchantAsync(services);
        DateTimeOffset Day(int day) => new(2036, 6, day, 18, 0, 0, TimeSpan.Zero);
        Assert.Null(await ledger.NextSettlementDueAsync(merchant, None));                              // nothing waits yet

        async Task<PaymentOrder> BuyByCardAsync(string client)
        {
            var order = await PostgresOrders.CreateForAsync(services, client);
            Assert.True((await processor.StartAsync(order.OrderId, Card(time), None)).IsPaid);
            return order;
        }

        async Task<CryptoPaymentOrder> ReceiveCryptoAsync(string client)
        {
            var created = await payments.CreateAsync(client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);
            chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
            chain.Mine(Required);
            return await payments.ProcessAsync(created.PaymentId, None);
        }

        // The other merchant's card payment and stablecoin payment, bought first: both fall due at 18:00 on the 3rd, earlier than
        // anything of this merchant's, and they must not be taken for its own.
        await BuyByCardAsync(other);
        Assert.Equal(Day(3), (await ReceiveCryptoAsync(other)).SettlementDueAt);

        // The merchant's first card payment, bought after the cut-off: due at 18:00 on the 4th.
        time.Advance(TimeSpan.FromHours(10));
        var firstOrder = await BuyByCardAsync(merchant);

        // A day later, after that day's cut-off: another card payment and a stablecoin payment, both due at 18:00 on the 5th.
        time.Advance(TimeSpan.FromDays(1));
        var secondOrder = await BuyByCardAsync(merchant);
        var firstPayment = await ReceiveCryptoAsync(merchant);
        Assert.Equal(Day(5), firstPayment.SettlementDueAt);

        Assert.Equal(Day(4), await ledger.NextSettlementDueAsync(merchant, None));                     // the first card payment falls due first, not the last
        Assert.Equal(Day(3), await ledger.NextSettlementDueAsync(other, None));                        // and the other merchant's earlier ones are not this merchant's

        // The first card payment is sent when it falls due and gives way to the two that fall due a day later. A second stablecoin
        // payment, approved the evening after, falls due a day after those.
        time.Advance(Day(4) - time.GetUtcNow());
        await onRamp.ProcessAsync(firstOrder.OrderId, None);
        Assert.Equal(Day(5), await ledger.NextSettlementDueAsync(merchant, None));
        time.Advance(TimeSpan.FromHours(1));
        var secondPayment = await ReceiveCryptoAsync(merchant);
        Assert.Equal(Day(6), secondPayment.SettlementDueAt);
        Assert.Equal(Day(5), await ledger.NextSettlementDueAsync(merchant, None));

        // With the second card payment sent too, the first stablecoin payment is the earliest of the two that remain, and then the second.
        time.Advance(Day(5) - time.GetUtcNow());
        await onRamp.ProcessAsync(secondOrder.OrderId, None);
        Assert.Equal(Day(5), await ledger.NextSettlementDueAsync(merchant, None));
        await payments.ProcessAsync(firstPayment.PaymentId, None);
        Assert.Equal(Day(6), await ledger.NextSettlementDueAsync(merchant, None));
        time.Advance(Day(6) - time.GetUtcNow());
        await payments.ProcessAsync(secondPayment.PaymentId, None);
        Assert.Null(await ledger.NextSettlementDueAsync(merchant, None));
        Assert.Equal(Day(3), await ledger.NextSettlementDueAsync(other, None));                        // due since the 3rd, and still waiting
    }

    private static CardInput Card(TimeProvider time) => new("4111 1111 1111 1111", 12, time.GetUtcNow().Year + 2, "737", "Asha Verma");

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
