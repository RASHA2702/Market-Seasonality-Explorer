using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>Card disputes through the real services, the gateway's processor and the sandbox card network.</summary>
public sealed class CardDisputeServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateOnly Day = new(2026, 11, 24); // the harness clock starts at 17:30 IST on this day

    private readonly ProcessorHarness _h = new(Settings());

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ADisputedCardPayment_IsRecordedOpen_BookedAsOwedByTheMerchant_ListedLoggedAndNotified()
    {
        var order = await _h.CompletedOrderAsync();
        var taken = (await _h.Attempts.FindCapturedForOrderAsync(order.OrderId, None))!;
        await DrainDisputeMessagesAsync();
        _h.Time.Advance(TimeSpan.FromMinutes(3));

        var dispute = await Dispute(order, reason: CardDisputeReason.NotReceived);

        Assert.Equal(
            (CardDisputeStatus.Open, 10_000m, taken.AttemptId, order.OrderId, CardDisputeReason.NotReceived),
            (dispute.Status, dispute.Amount.Amount, dispute.AttemptId, dispute.OrderId, dispute.Reason));
        Assert.Equal((_h.Time.GetUtcNow(), _h.Time.GetUtcNow().AddDays(7)), (dispute.OpenedAt, dispute.RespondBy)); // taken at once
        var booked = Assert.Single(await _h.Ledger.ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.Chargeback);
        Assert.Equal((dispute.NetworkCaseId, 10_000m, dispute.OpenedAt), (booked.External!.Id, booked.External.Amount.Amount, booked.External.OccurredAt));
        Assert.Equal([dispute.DisputeId], (await _h.Disputes.ListForOrderAsync(Client, order.OrderId, None)).Select(listed => listed.DisputeId));
        Assert.Equal(dispute.NetworkCaseId, (await _h.Disputes.GetAsync(Client, dispute.DisputeId, None)).NetworkCaseId);
        Assert.Equal([(1, "Open")], (await DrainDisputeMessagesAsync()).Select(message => (message.Sequence, StatusOf(message))));
        Assert.Contains(_h.Logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal)
            && line.Contains(dispute.NetworkCaseId, StringComparison.Ordinal) && line.Contains("10000.00 INR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSameNotice_SentAgain_IsTheSameDispute_RecordedBookedAndNotifiedOnce()
    {
        var order = await _h.CompletedOrderAsync();
        var first = await Dispute(order);
        var reference = (await _h.Attempts.FindAsync(first.AttemptId, None))!.RailReference!;
        await DrainDisputeMessagesAsync();

        var askedAgain = await Dispute(order, amount: 1m); // the network sends the notice it already sent
        var resent = await _h.Disputes.ReceiveAsync(
            new CardDisputeNotice(first.NetworkCaseId, reference, first.Amount, first.Reason, first.OpenedAt, first.RespondBy), None);

        Assert.Equal((first.DisputeId, first.DisputeId), (askedAgain.DisputeId, resent.DisputeId));
        Assert.Single(await _h.DisputeStore.ListForOrderAsync(order.OrderId, None));
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.Chargeback));
        Assert.Empty(await DrainDisputeMessagesAsync());
    }

    [Fact]
    public async Task ASecondDispute_OfOnePayment_IsRefused()
    {
        var order = await _h.CompletedOrderAsync();
        var first = await Dispute(order, amount: 4_000m);
        var reference = (await _h.Attempts.FindAsync(first.AttemptId, None))!.RailReference!;

        var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => _h.Disputes.ReceiveAsync(Notice(reference, 1_000m, "sbx_cbk_another"), None));

        Assert.Equal("DISPUTE_ALREADY_OPEN", refused.Code);
        Assert.Contains(first.NetworkCaseId, refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.Chargeback));
    }

    [Fact]
    public async Task APartlyRefundedPayment_IsDisputedForWhatTheCustomerHasNotHadBack_AndThenNotRefundedAnyMore()
    {
        var order = await _h.CompletedOrderAsync();
        await _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(2_500m, "INR", "Item returned."), None);

        Assert.Equal("DISPUTE_EXCEEDS_PAYMENT", await RefusedAsync(() => Dispute(order, amount: 7_500.01m)));
        var dispute = await Dispute(order);

        Assert.Equal(7_500m, dispute.Amount.Amount);
        var sentBefore = _h.CardRail.RefundCalls;
        Assert.Equal("PAYMENT_DISPUTED", await RefusedAsync(() => Refund(order, 1m)));
        Assert.Single(await _h.Refunds.ListAsync(Client, order.OrderId, None));
        Assert.Equal(sentBefore, _h.CardRail.RefundCalls);
    }

    [Fact]
    public async Task APaymentDisputedInPart_IsNotRefunded_EvenWhereMoneyIsLeft()
    {
        var order = await _h.CompletedOrderAsync();
        await Dispute(order, amount: 4_000m);

        Assert.Equal("PAYMENT_DISPUTED", await RefusedAsync(() => Refund(order, 1m)));
        Assert.Empty(await _h.Refunds.ListAsync(Client, order.OrderId, None));
    }

    [Fact]
    public async Task ARefundStillWaitingForTheNetwork_WhenThePaymentIsDisputed_StaysPending()
    {
        var order = await _h.CompletedOrderAsync();
        _h.CardRail.FailRefunds = 1;
        var waiting = await Refund(order, 2_500m);

        var dispute = await Dispute(order); // the network has given nothing back yet, so the customer's bank disputes all of it

        Assert.Equal((MerchantRefundStatus.Pending, 10_000m), (waiting.Status, dispute.Amount.Amount));
        Assert.Equal(new RefundSweepResult(0, 1), await _h.Refunds.SendPendingAsync(None)); // the network refuses to give back more than it took
        Assert.Equal(0, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
    }

    [Fact]
    public async Task OnlyACardPayment_OfACompletedOrder_IsDisputedInTheSandbox_AndARefusalLeavesTheNetworkAsItWas()
    {
        var upi = await _h.CompletedOrderAsync(method: PaymentMethod.Upi);
        var netbanking = await _h.CompletedOrderAsync(method: PaymentMethod.Netbanking);
        var unpaid = await _h.CreateOrderAsync();
        var onItsWay = await _h.CreateOrderAsync();
        await _h.StartCardAsync(onItsWay, "4111 1111 1111 1111"); // paid; the crypto is sent but not yet confirmed

        // Each refusal gives the reason that applies (not, say, that the card network has forgotten a UPI payment).
        Assert.Equal("DISPUTE_NOT_SUPPORTED", await RefusedForAsync(() => Dispute(upi), "Only a card payment"));
        Assert.Equal("DISPUTE_NOT_SUPPORTED", await RefusedForAsync(() => Dispute(netbanking), "Only a card payment"));
        Assert.Equal("DISPUTE_NOT_SUPPORTED", await RefusedForAsync(() => Dispute(unpaid), "Only a card payment"));
        Assert.Equal(
            "DISPUTE_NOT_SUPPORTED",
            await RefusedForAsync(() => Dispute(onItsWay, amount: 4_000m), "In the sandbox a payment is disputed once its order is completed"));

        // The network was never asked: once the order completes, the dispute is the one asked for now, not the 4,000 refused.
        var sent = (await _h.Orders.FindAsync(onItsWay.OrderId, None))!;
        await _h.OnRamp.RecordConfirmationsAsync(Client, onItsWay.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(6_000m, (await Dispute(onItsWay, amount: 6_000m)).Amount.Amount);
        Assert.Empty(await _h.DisputeStore.ListForOrderAsync(upi.OrderId, None));
        Assert.Empty(await _h.DisputeStore.ListForOrderAsync(netbanking.OrderId, None));
    }

    [Fact]
    public async Task APaymentTheSandboxNetworkForgot_IsNotDisputed_AndNothingIsRecorded()
    {
        // As after a restart: the gateway still has the payment, but the simulated network, kept in memory, no longer does.
        var order = await _h.CompletedOrderAsync();
        var restarted = new SandboxDisputeSimulator(_h.Orders, _h.Attempts, new SandboxCardRail(_h.Time), _h.Disputes);

        var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => restarted.OpenAsync(Client, order.OrderId, null, CardDisputeReason.Fraud, None));
        Assert.Equal("DISPUTE_NOT_SUPPORTED", refused.Code);
        Assert.Contains("restarts", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await _h.DisputeStore.ListForOrderAsync(order.OrderId, None));
        Assert.Equal(10_000m, (await Dispute(order)).Amount.Amount); // the network that took it still can
    }

    [Fact]
    public async Task AnotherMerchantsOrderOrDispute_OrNone_IsNotFound()
    {
        var order = await _h.CompletedOrderAsync();
        var dispute = await Dispute(order);

        Assert.Equal("ORDER_NOT_FOUND", await NotFoundAsync(() => _h.DisputeSimulator.OpenAsync("client-b", order.OrderId, null, CardDisputeReason.Fraud, None)));
        Assert.Equal("ORDER_NOT_FOUND", await NotFoundAsync(() => _h.DisputeSimulator.OpenAsync(Client, Guid.NewGuid(), null, CardDisputeReason.Fraud, None)));
        Assert.Equal("ORDER_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.ListForOrderAsync("client-b", order.OrderId, None)));
        Assert.Equal("ORDER_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.ListForOrderAsync(Client, Guid.NewGuid(), None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.GetAsync("client-b", dispute.DisputeId, None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.GetAsync(Client, Guid.NewGuid(), None)));
        Assert.Empty(await _h.Disputes.ListAsync("client-b", 50, None));
    }

    [Fact]
    public async Task TheMerchantsDisputes_AreListedNewestFirst_UpToTheLimit()
    {
        var first = await Dispute(await _h.CompletedOrderAsync());
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await Dispute(await _h.CompletedOrderAsync());

        Assert.Equal([second.DisputeId, first.DisputeId], (await _h.Disputes.ListAsync(Client, 50, None)).Select(listed => listed.DisputeId));
        Assert.Equal([second.DisputeId], (await _h.Disputes.ListAsync(Client, 1, None)).Select(listed => listed.DisputeId));
    }

    [Fact]
    public async Task ANoticeMatchingNoCardPaymentTaken_IsRefused_AndOneMatchingTwo_IsLeftForAPerson()
    {
        var upi = await _h.CompletedOrderAsync(method: PaymentMethod.Upi);
        var upiReference = (await _h.Attempts.FindCapturedForOrderAsync(upi.OrderId, None))!.RailReference!;
        var waiting = await _h.StartCardAsync(await _h.CreateOrderAsync(), "4242 4242 4242 4242"); // waiting for the customer's code
        var notTaken = (await _h.StoredAsync(waiting)).RailReference!;
        var card = await _h.CompletedOrderAsync();
        var cardReference = (await _h.Attempts.FindCapturedForOrderAsync(card.OrderId, None))!.RailReference!;

        Assert.Equal("DISPUTE_PAYMENT_UNKNOWN", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice("card_unknown", 1m), None)));
        Assert.NotEqual(cardReference, cardReference.ToUpperInvariant()); // a network's references are matched exactly, case and all
        Assert.Equal("DISPUTE_PAYMENT_UNKNOWN", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice(cardReference.ToUpperInvariant(), 1m), None)));
        Assert.Equal("DISPUTE_PAYMENT_UNKNOWN", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice(upiReference, 1m), None)));
        Assert.Equal("DISPUTE_PAYMENT_UNKNOWN", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice(notTaken, 1m), None)));

        // Two card payments the network gave one reference (it never should): the gateway does not guess which was disputed.
        await _h.SeedCapturedCardAsync(await _h.CreateOrderAsync(), "card_shared");
        await _h.SeedCapturedCardAsync(await _h.CreateOrderAsync(), "card_shared");
        var ambiguous = await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Disputes.ReceiveAsync(Notice("card_shared", 1m), None));
        Assert.Contains("2 card payments", ambiguous.Message, StringComparison.Ordinal);
        Assert.Empty(await _h.Disputes.ListAsync(Client, 50, None));
    }

    [Fact]
    public async Task ANoticeOutsideTheRules_IsRefused_AndNothingIsRecorded()
    {
        var order = await _h.CompletedOrderAsync();
        var reference = (await _h.Attempts.FindCapturedForOrderAsync(order.OrderId, None))!.RailReference!;
        await _h.SeedCapturedCardAsync(await _h.CreateOrderAsync(), "card_seeded"); // taken, but its order is not completed

        Assert.Equal("DISPUTE_CURRENCY_MISMATCH", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice(reference, new Money(1m, Fixtures.Usd)), None)));
        Assert.Equal("DISPUTE_EXCEEDS_PAYMENT", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice(reference, 10_000.01m), None)));
        Assert.Equal("DISPUTE_NOT_SUPPORTED", await RefusedAsync(() => _h.Disputes.ReceiveAsync(Notice("card_seeded", 1m), None)));

        Assert.Empty(await _h.Disputes.ListAsync(Client, 50, None));
        Assert.Equal(0, await _h.LedgerEntriesAsync(order, EntryKinds.Chargeback));
        Assert.Equal(10_000m, (await _h.Disputes.ReceiveAsync(Notice(reference, 10_000m), None)).Amount.Amount); // all of it is fine
    }

    [Fact]
    public async Task ADispute_IsDecidedUnderTheMerchantsRefundsLock_AndReleasesIt()
    {
        var order = await _h.CompletedOrderAsync();
        var before = _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client));

        await Dispute(order);

        Assert.Equal(before + 1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
        Assert.False(_h.Locks.IsHeld(OrderLockKeys.Refunds(Client)));
    }

    [Fact]
    public async Task TheDailyReport_ListsTheChargeback_WhenTheNetworkTookIt_AndTheBooksMatchIt()
    {
        var order = await _h.CompletedOrderAsync();
        _h.Time.Advance(TimeSpan.FromMinutes(30));
        var reference = (await _h.Attempts.FindCapturedForOrderAsync(order.OrderId, None))!.RailReference!;
        var notice = await _h.CardNetwork.OpenDisputeAsync(reference, new Money(4_000m, Fixtures.Inr), CardDisputeReason.Fraud, None);
        _h.Time.Advance(TimeSpan.FromMinutes(5)); // the network tells the gateway a little after it took the money
        var dispute = await _h.Disputes.ReceiveAsync(notice, None);

        var line = Assert.Single((await DayReportAsync()).Lines, line => line.Kind == EntryKinds.Chargeback);
        Assert.Equal(
            (dispute.NetworkCaseId, (Guid?)order.OrderId, 4_000m, notice.OpenedAt), // the network's time, not when the gateway heard
            (line.Reference, line.OrderId, line.Amount.Amount, line.OccurredAt));
        Assert.Equal(notice.OpenedAt.AddMinutes(5), dispute.CreatedAt);

        _h.Time.Advance(TimeSpan.FromHours(13)); // 06:30 IST the next day
        var run = Assert.Single(
            await _h.Services.GetRequiredService<ReconciliationService>().RunAsync(Day, None),
            entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((2, 2, 2), (run.ReportLines, run.LedgerEntries, run.Matched)); // the payment and the chargeback
        Assert.Empty(run.Discrepancies);
    }

    [Fact]
    public async Task ADispute_IsOnTheReportOfTheDayTheNetworkOpenedIt_FromThatDaysFirstMoment()
    {
        var order = await _h.CompletedOrderAsync();
        _h.Time.Advance(TimeSpan.FromHours(6.5)); // 18:30 UTC: midnight in India, the first moment of 25 November

        var dispute = await Dispute(order);

        Assert.DoesNotContain((await DayReportAsync()).Lines, line => line.Kind == EntryKinds.Chargeback);
        var nextDay = await _h.Provider.GetReportAsync(
            Day.AddDays(1), new DateTimeOffset(2026, 11, 24, 18, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 25, 18, 30, 0, TimeSpan.Zero), None);
        Assert.Equal(dispute.NetworkCaseId, Assert.Single(nextDay.Lines, line => line.Kind == EntryKinds.Chargeback).Reference);
    }

    private Task<CardDispute> Dispute(PaymentOrder order, decimal? amount = null, CardDisputeReason reason = CardDisputeReason.Fraud) =>
        _h.DisputeSimulator.OpenAsync(Client, order.OrderId, amount, reason, None);

    private Task<MerchantRefund> Refund(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    private CardDisputeNotice Notice(string reference, decimal amount, string caseId = "sbx_cbk_test") =>
        Notice(reference, new Money(amount, Fixtures.Inr), caseId);

    private CardDisputeNotice Notice(string reference, Money amount, string caseId = "sbx_cbk_test") =>
        new(caseId, reference, amount, CardDisputeReason.Fraud, _h.Time.GetUtcNow(), _h.Time.GetUtcNow().AddDays(7));

    private Task<SettlementReport> DayReportAsync() =>
        _h.Provider.GetReportAsync(
            Day, new DateTimeOffset(2026, 11, 23, 18, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 24, 18, 30, 0, TimeSpan.Zero), None);

    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<GatewayRuleException>(action)).Code;

    /// <summary>The refusal's code, once its message is seen to start with the <paramref name="reason"/> expected.</summary>
    private static async Task<string> RefusedForAsync(Func<Task> action, string reason)
    {
        var refused = await Assert.ThrowsAsync<GatewayRuleException>(action);
        Assert.StartsWith(reason, refused.Message, StringComparison.Ordinal);
        return refused.Code;
    }

    private static async Task<string> NotFoundAsync(Func<Task> action) => (await Assert.ThrowsAsync<ResourceNotFoundException>(action)).Code;

    /// <summary>The dispute notifications waiting to be delivered, in order, marked delivered so the next call sees only newer ones.</summary>
    private async Task<List<OutboxMessage>> DrainDisputeMessagesAsync()
    {
        var outbox = _h.Services.GetRequiredService<Sandbox.InMemoryOutbox>();
        var at = _h.Time.GetUtcNow().AddDays(1);
        var drained = new List<OutboxMessage>();
        for (var claimed = await outbox.ClaimDueAsync(at, TimeSpan.FromSeconds(1), 100, None); claimed.Count > 0; claimed = await outbox.ClaimDueAsync(at, TimeSpan.FromSeconds(1), 100, None))
        {
            foreach (var message in claimed)
            {
                drained.Add(message);
                await outbox.MarkDeliveredAsync(message.MessageId, at, None);
            }
        }

        return [.. drained.Where(message => message.AggregateType == CardDisputeNotifications.DisputeAggregate)];
    }

    private static string StatusOf(OutboxMessage message)
    {
        using var payload = System.Text.Json.JsonDocument.Parse(message.Payload);
        return payload.RootElement.GetProperty("data").GetProperty("status").GetString()!;
    }

    private static Dictionary<string, string?> Settings() => new()
    {
        // These tests pay many orders of one merchant with one test card; the limits on that have their own tests.
        ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
        ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
        ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
    };
}
