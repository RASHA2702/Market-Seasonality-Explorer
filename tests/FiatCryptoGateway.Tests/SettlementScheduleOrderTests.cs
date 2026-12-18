using System.Globalization;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Application.Settlement;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// A card payment on a payout schedule waits, through the real services: the crypto is bought when the payment is taken, the merchant
/// is paid when it falls due, and until then the books show the money as waiting to settle.
/// </summary>
public sealed class SettlementScheduleOrderTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string OtherClient = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    // Paid at 12:00 on 24 November, before the 18:00 cut-off, so it falls due at the 24th's cut-off plus a day.
    private static readonly DateTimeOffset Due = new(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);

    private readonly ProcessorHarness _h = new(Daily("18:00", 1));

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ACardPayment_OnADailySchedule_WaitsAfterTheCryptoIsBought_AndIsNotSentBeforeItFallsDue()
    {
        var order = await _h.CreateOrderAsync();

        var paid = await _h.StartCardAsync(order, "4111 1111 1111 1111");

        Assert.True(paid.IsPaid);
        var waiting = await StoredAsync(order);
        Assert.Equal((OrderStatus.CryptoPurchased, Due), (waiting.Status, waiting.SettlementDueAt));
        Assert.Null(waiting.Transfer);
        Assert.Equal(1, await _h.LedgerEntriesAsync(waiting, EntryKinds.CryptoPurchased));
        Assert.Equal(0, await _h.LedgerEntriesAsync(waiting, EntryKinds.CryptoSent));

        // The sweep finds it every time it runs, and leaves it alone, without a word in the log.
        await _h.OnRamp.ProcessPendingOrdersAsync(None);
        _h.Time.Advance(Due - _h.Time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await _h.OnRamp.ProcessPendingOrdersAsync(None);
        await _h.OnRamp.ProcessAsync(order.OrderId, None);

        var stillWaiting = await StoredAsync(order);
        Assert.Equal((OrderStatus.CryptoPurchased, null, Due), (stillWaiting.Status, stillWaiting.Transfer, stillWaiting.SettlementDueAt));
        Assert.Equal(0, await _h.LedgerEntriesAsync(stillWaiting, EntryKinds.CryptoSent));
        Assert.DoesNotContain(_h.Logs.Lines, line => line.Contains("failed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, stillWaiting.Events.Count(e => e.To is OrderStatus.ReadyToSettle or OrderStatus.CryptoPurchased));
    }

    [Fact]
    public async Task TheMerchantIsSentItsCrypto_TheMomentItFallsDue_AndTheDueTimeDoesNotChange()
    {
        var order = await _h.CreateOrderAsync();
        await _h.StartCardAsync(order, "4111 1111 1111 1111");

        _h.Time.Advance(Due - _h.Time.GetUtcNow());
        await _h.OnRamp.ProcessPendingOrdersAsync(None);

        var sent = await StoredAsync(order);
        Assert.Equal((OrderStatus.CryptoSent, Due), (sent.Status, sent.SettlementDueAt));
        Assert.NotNull(sent.Transfer);
        Assert.Equal(1, await _h.LedgerEntriesAsync(sent, EntryKinds.CryptoSent));
        Assert.Equal(Due, sent.Events[^1].OccurredAt);

        var completed = await _h.OnRamp.RecordConfirmationsAsync(Client, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(OrderStatus.Completed, completed.Status);
        Assert.Equal(Due, completed.SettlementDueAt);
    }

    [Fact]
    public async Task WhileItWaits_TheBooksShowTheMoneyAsWaitingToSettle_AndWhenItIsSentTheyShowNone()
    {
        var accounts = _h.Services.GetRequiredService<MerchantAccountService>();
        var order = await _h.CreateOrderAsync();
        await _h.StartCardAsync(order, "4111 1111 1111 1111");

        var view = await accounts.GetBalanceAsync(Client, None);
        var waiting = view.Balance;

        var held = Assert.Single(waiting.WaitingToSettle);
        Assert.Equal(order.Quote.DestinationAmount.Asset.Id, held.Asset.Id);
        Assert.True(held.IsPositive);
        Assert.Empty(waiting.OwedToGateway);
        Assert.Equal(Due, view.NextSettlementAt);                                           // and the balance says when the merchant is next paid

        _h.Time.Advance(Due - _h.Time.GetUtcNow());
        await _h.OnRamp.ProcessPendingOrdersAsync(None);

        var settled = await accounts.GetBalanceAsync(Client, None);
        Assert.Empty(settled.Balance.WaitingToSettle);
        Assert.Null(settled.NextSettlementAt);
    }

    [Fact]
    public async Task TheNextSettlement_IsTheEarliestDueTimeAmongTheMerchantsWaitingOrders_AndMovesOnAsEachIsSent()
    {
        var accounts = _h.Services.GetRequiredService<MerchantAccountService>();
        Assert.Null((await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);       // nothing is waiting yet
        var first = await _h.CreateOrderAsync();
        await _h.StartCardAsync(first, "4111 1111 1111 1111");                              // 12:00 on the 24th: falls due at 18:00 on the 25th
        _h.Time.Advance(TimeSpan.FromHours(7));                                             // 19:00, after the cut-off
        var second = await _h.CreateOrderAsync();
        await _h.StartCardAsync(second, "4111 1111 1111 1111");                             // a day later: 18:00 on the 26th

        Assert.Equal(Due, (await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);

        _h.Time.Advance(Due - _h.Time.GetUtcNow());
        await _h.OnRamp.ProcessPendingOrdersAsync(None);
        Assert.Equal(Due.AddDays(1), (await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);

        _h.Time.Advance(TimeSpan.FromDays(1));
        await _h.OnRamp.ProcessPendingOrdersAsync(None);
        Assert.Null((await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);
    }

    [Fact]
    public async Task EachMerchantsNextSettlement_IsItsOwn_WhateverOtherMerchantsAreWaitingFor()
    {
        var terms = new ScheduleTerms(new Dictionary<string, MerchantScheduleTerms>
        {
            [Client] = new(SettlementMode.Daily, new TimeOnly(18, 0), 2),
            [OtherClient] = new(SettlementMode.Daily, new TimeOnly(18, 0), 0),
        });
        using var h = new ProcessorHarness(terms: terms);
        var slow = await h.CreateOrderAsync(client: Client);
        var quick = await h.CreateOrderAsync(client: OtherClient, address: ProcessorHarness.OtherAddress);
        await h.StartCardAsync(slow, "4111 1111 1111 1111");
        await h.StartCardAsync(quick, "4111 1111 1111 1111");
        var accounts = h.Services.GetRequiredService<MerchantAccountService>();

        Assert.Equal(new DateTimeOffset(2026, 11, 26, 18, 0, 0, TimeSpan.Zero), (await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 18, 0, 0, TimeSpan.Zero), (await accounts.GetBalanceAsync(OtherClient, None)).NextSettlementAt);
    }

    [Fact]
    public async Task APaymentBoughtAfterTheCutOff_FallsDueAtTheNextDaysCutOff()
    {
        var late = new ProcessorHarness(Daily("11:00", 0));
        try
        {
            var order = await late.CreateOrderAsync();
            await late.StartCardAsync(order, "4111 1111 1111 1111");

            var stored = await late.Orders.FindAsync(order.OrderId, None);

            Assert.Equal(new DateTimeOffset(2026, 11, 25, 11, 0, 0, TimeSpan.Zero), stored!.SettlementDueAt);   // bought at 12:00, after the 11:00 cut-off
            Assert.Equal(OrderStatus.CryptoPurchased, stored.Status);
        }
        finally
        {
            late.Dispose();
        }
    }

    [Fact]
    public async Task TheDueTimeIsCountedFromThePurchase_NotFromWhenTheOrderWasCreated()
    {
        // The order is created at 12:00 and the card is charged, and the crypto bought, at 12:05: after the 12:02 cut-off, which
        // came between the two.
        var slow = new ProcessorHarness(Daily("12:02", 0));
        try
        {
            var order = await slow.CreateOrderAsync();
            slow.Time.Advance(TimeSpan.FromMinutes(5));
            await slow.StartCardAsync(order, "4111 1111 1111 1111");

            var stored = await slow.Orders.FindAsync(order.OrderId, None);

            Assert.Equal(new DateTimeOffset(2026, 11, 25, 12, 2, 0, TimeSpan.Zero), stored!.SettlementDueAt);
            Assert.Equal(OrderStatus.CryptoPurchased, stored.Status);
        }
        finally
        {
            slow.Dispose();
        }
    }

    [Fact]
    public async Task WithNoScheduleSet_ThePaymentIsSentAtOnce_AsItAlwaysWas_AndTheDueTimeIsThePurchaseTime()
    {
        using var standard = new ProcessorHarness();
        var order = await standard.CreateOrderAsync();

        await standard.StartCardAsync(order, "4111 1111 1111 1111");

        var sent = (await standard.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.CryptoSent, sent.Status);
        Assert.Equal(sent.Events.Single(e => e.To == OrderStatus.CryptoPurchased).OccurredAt, sent.SettlementDueAt);
        Assert.NotNull(sent.Transfer);
    }

    [Fact]
    public async Task TwoMerchantsOnDifferentSchedules_PaidAtTheSameMoment_AreEachPaidOnTheirOwn()
    {
        var terms = new ScheduleTerms(new Dictionary<string, MerchantScheduleTerms>
        {
            [Client] = new(SettlementMode.Daily, new TimeOnly(18, 0), 2),
            [OtherClient] = new(SettlementMode.Immediate),
        });
        using var h = new ProcessorHarness(terms: terms);
        var slow = await h.CreateOrderAsync(client: Client);
        var quick = await h.CreateOrderAsync(client: OtherClient, address: ProcessorHarness.OtherAddress);

        await h.StartCardAsync(slow, "4111 1111 1111 1111");
        await h.StartCardAsync(quick, "4111 1111 1111 1111");

        var waiting = (await h.Orders.FindAsync(slow.OrderId, None))!;
        var sent = (await h.Orders.FindAsync(quick.OrderId, None))!;
        Assert.Equal((OrderStatus.CryptoPurchased, new DateTimeOffset(2026, 11, 26, 18, 0, 0, TimeSpan.Zero)), (waiting.Status, waiting.SettlementDueAt));
        Assert.Equal(OrderStatus.CryptoSent, sent.Status);
    }

    [Fact]
    public async Task ADueTimeIsFixedWhenTheCryptoIsBought_AChangeOfTheMerchantsScheduleDoesNotMoveIt()
    {
        var terms = new ScheduleTerms(new Dictionary<string, MerchantScheduleTerms> { [Client] = new(SettlementMode.Daily, new TimeOnly(18, 0), 1) });
        using var h = new ProcessorHarness(terms: terms);
        var order = await h.CreateOrderAsync();
        await h.StartCardAsync(order, "4111 1111 1111 1111");

        terms.Set(Client, new MerchantScheduleTerms(SettlementMode.Immediate));
        await h.OnRamp.ProcessPendingOrdersAsync(None);

        var stored = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal((OrderStatus.CryptoPurchased, Due), (stored.Status, stored.SettlementDueAt));

        h.Time.Advance(Due - h.Time.GetUtcNow());
        await h.OnRamp.ProcessPendingOrdersAsync(None);

        Assert.Equal(OrderStatus.CryptoSent, (await h.Orders.FindAsync(order.OrderId, None))!.Status);
    }

    [Fact]
    public async Task AWaitingPayment_IsNotRefundedByTheMerchantOrDisputedYet_BecauseTheMerchantHasNotBeenPaidForIt()
    {
        var order = await _h.CreateOrderAsync();
        await _h.StartCardAsync(order, "4111 1111 1111 1111");

        var refund = await Assert.ThrowsAsync<GatewayRuleException>(
            () => _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(2_500m, "INR", "Item returned."), None));
        var dispute = await Assert.ThrowsAsync<GatewayRuleException>(
            () => _h.DisputeSimulator.OpenAsync(Client, order.OrderId, null, CardDisputeReason.NotReceived, None));

        Assert.Equal("REFUND_NOT_ALLOWED", refund.Code);
        Assert.Equal("DISPUTE_NOT_SUPPORTED", dispute.Code);
    }

    private async Task<PaymentOrder> StoredAsync(PaymentOrder order) =>
        await _h.Orders.FindAsync(order.OrderId, None) ?? throw new InvalidOperationException("The order is not stored.");

    private static Dictionary<string, string?> Daily(string cutOff, int delayDays) => new()
    {
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = cutOff,
        ["Gateway:Settlement:Schedule:DelayDays"] = delayDays.ToString(CultureInfo.InvariantCulture),
    };
}
