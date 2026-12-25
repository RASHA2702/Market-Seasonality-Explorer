using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>Merchants refunding paid orders through the real services, the gateway's processor and the sandbox card and UPI networks.</summary>
public sealed class MerchantRefundServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Evidence = "Delivered on 12 December by courier; signed for by the customer. Tracking AB123.";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateOnly Day = new(2026, 11, 24); // the harness clock starts at 17:30 IST on this day

    private readonly ProcessorHarness _h = new(Settings());

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task APartRefund_GoesBackToTheCardAtOnce_AndIsBookedListedAndNotified()
    {
        var order = await _h.CompletedOrderAsync();
        var taken = (await _h.Attempts.FindCapturedForOrderAsync(order.OrderId, None))!;
        await DrainRefundMessagesAsync();

        var refund = await Refund(order, 2_500m);

        Assert.Equal((MerchantRefundStatus.Succeeded, 2_500m, taken.AttemptId), (refund.Status, refund.Amount.Amount, refund.AttemptId));
        Assert.Equal(_h.Time.GetUtcNow(), refund.RefundedAt); // the sandbox network returns the money at once
        Assert.Equal(1, _h.CardRail.RefundCalls);
        var booked = Assert.Single(await _h.Ledger.ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.FiatRefunded);
        Assert.Equal((refund.ProviderRefundId, 2_500m), (booked.External!.Id, booked.External.Amount.Amount));
        Assert.Equal([refund.RefundId], (await _h.Refunds.ListAsync(Client, order.OrderId, None)).Select(listed => listed.RefundId));
        Assert.Equal(
            [(1, "Pending"), (2, "Succeeded")],
            (await DrainRefundMessagesAsync()).Select(message => (message.Sequence, StatusOf(message))));
    }

    [Fact]
    public async Task AUpiPayment_IsRefundedInFullInTwoParts_AndNotAPaisaMore()
    {
        var order = await _h.CompletedOrderAsync(method: PaymentMethod.Upi);

        var first = await Refund(order, 6_000m);
        var second = await Refund(order, 4_000m);

        Assert.Equal((MerchantRefundStatus.Succeeded, MerchantRefundStatus.Succeeded), (first.Status, second.Status));
        Assert.Equal("REFUND_EXCEEDS_PAYMENT", await RefusedAsync(() => Refund(order, 0.01m)));
        Assert.Equal(2, (await _h.Refunds.ListAsync(Client, order.OrderId, None)).Count);
        Assert.Equal(2, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
        Assert.Equal(2, _h.UpiRail.RefundCalls);
    }

    [Fact]
    public async Task ANetbankingPayment_IsRefundedBackThroughItsBank_AndNotAPaisaMore()
    {
        var order = await _h.CompletedOrderAsync(method: PaymentMethod.Netbanking);

        var first = await Refund(order, 2_500m);
        var rest = await Refund(order, 7_500m);

        Assert.Equal((MerchantRefundStatus.Succeeded, MerchantRefundStatus.Succeeded), (first.Status, rest.Status));
        Assert.Equal("REFUND_EXCEEDS_PAYMENT", await RefusedAsync(() => Refund(order, 0.01m)));
        Assert.Equal(2, _h.NetbankingRail.RefundCalls);
        Assert.Equal(0, _h.CardRail.RefundCalls + _h.UpiRail.RefundCalls);
        Assert.Equal(2, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
    }

    [Fact]
    public async Task AnOrderTheMerchantWasNotPaidFor_IsNotRefundedByTheMerchant()
    {
        var unpaid = await _h.CreateOrderAsync();
        var paidNotSettled = await _h.CreateOrderAsync();
        await _h.StartCardAsync(paidNotSettled, "4111 1111 1111 1111"); // the crypto is sent but not yet confirmed

        Assert.Equal("REFUND_NOT_ALLOWED", await RefusedAsync(() => Refund(unpaid, 1m)));
        Assert.Equal("REFUND_NOT_ALLOWED", await RefusedAsync(() => Refund(paidNotSettled, 1m)));
        Assert.Equal(OrderStatus.CryptoSent, (await _h.Orders.FindAsync(paidNotSettled.OrderId, None))!.Status);
        Assert.Empty(await _h.RefundStore.ListForOrderAsync(paidNotSettled.OrderId, None));
        Assert.Equal(0, _h.CardRail.RefundCalls);
    }

    [Fact]
    public async Task AnotherMerchantsOrder_OrNoOrder_IsNotFound()
    {
        var order = await _h.CompletedOrderAsync();

        var other = await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _h.Refunds.RefundAsync("client-b", order.OrderId, new RefundCommand(1m, "INR", "Returned."), None));
        var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _h.Refunds.RefundAsync(Client, Guid.NewGuid(), new RefundCommand(1m, "INR", "Returned."), None));
        var listed = await Assert.ThrowsAsync<ResourceNotFoundException>(() => _h.Refunds.ListAsync("client-b", order.OrderId, None));

        Assert.Equal(["ORDER_NOT_FOUND", "ORDER_NOT_FOUND", "ORDER_NOT_FOUND"], new[] { other.Code, missing.Code, listed.Code });
        Assert.Empty(await _h.RefundStore.ListForOrderAsync(order.OrderId, None));
    }

    /// <summary>
    /// The gateway sends a payment back whole only when its order never completes, so the two do not meet. Should they ever disagree, the
    /// money must still not leave twice.
    /// </summary>
    [Fact]
    public async Task APaymentTheGatewayHasSentBackItself_IsNotRefundedAgain_WhateverItsOrderSays()
    {
        var order = await _h.CompletedOrderAsync();
        var taken = (await _h.Attempts.FindCapturedForOrderAsync(order.OrderId, None))!;
        taken.Refund("sbx_rfd_whole", _h.Time.GetUtcNow());
        await _h.Attempts.SaveAsync(taken, None);

        var answer = await Allowance(order);

        Assert.Equal((null, "REFUND_NOT_SUPPORTED"), (answer.Allowance, answer.Refusal!.Code));
        Assert.Equal("REFUND_NOT_SUPPORTED", await RefusedAsync(() => Refund(order, 1m)));
        Assert.Equal(0, _h.CardRail.RefundCalls);
    }

    [Fact]
    public async Task APaymentThePartnerTook_IsNotRefundedThroughTheProcessor()
    {
        var order = await _h.CreateOrderAsync();
        await _h.OnRamp.RecordFiatPaymentAsync(
            new FiatPaymentConfirmation("sandbox-fiat", "sbx_pay_1", order.OrderId, order.Quote.SourceAmount, _h.Time.GetUtcNow()), None);
        var sent = (await _h.Orders.FindAsync(order.OrderId, None))!;
        await _h.OnRamp.RecordConfirmationsAsync(Client, order.OrderId, sent.Transfer!.TransactionHash, 100, None);

        Assert.Equal("REFUND_NOT_SUPPORTED", await RefusedAsync(() => Refund(order, 1m)));
    }

    [Theory]
    [InlineData("USDC@ethereum", "REFUND_CURRENCY_MISMATCH")]
    [InlineData("USD", "REFUND_CURRENCY_MISMATCH")]
    [InlineData("XYZ", "UNSUPPORTED_ASSET")]
    [InlineData("rupees", "INVALID_ASSET")]
    [InlineData(" ", "INVALID_REQUEST")]
    public async Task ARefund_IsInTheCurrencyTheCustomerPaidIn(string currency, string code)
    {
        var order = await _h.CompletedOrderAsync();

        Assert.Equal(code, await RefusedAsync(() => _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(1m, currency, "Returned."), None)));
    }

    [Fact]
    public async Task AnAmountWithMoreDecimalsThanTheCurrencyHas_IsRefused()
    {
        var order = await _h.CompletedOrderAsync();

        Assert.Equal("AMOUNT_PRECISION", await RefusedAsync(() => Refund(order, 1.001m)));
    }

    [Fact]
    public async Task TheWindow_ClosesAMomentAfterTheLastAllowedDay()
    {
        var order = await _h.CompletedOrderAsync();

        _h.Time.Advance(TimeSpan.FromDays(180));
        var lastDay = await Refund(order, 1_000m);
        _h.Time.Advance(TimeSpan.FromTicks(1));

        Assert.Equal(MerchantRefundStatus.Succeeded, lastDay.Status);
        Assert.Equal("REFUND_WINDOW_CLOSED", await RefusedAsync(() => Refund(order, 1_000m)));
    }

    [Fact]
    public async Task WhatAMerchantMayOwe_CountsEveryRefund_PendingOnesToo()
    {
        using var h = new ProcessorHarness(Settings(new() { ["Gateway:Refunds:MaxOwedByMerchant"] = "15000" }));
        var first = await h.CompletedOrderAsync();
        var second = await h.CompletedOrderAsync();
        h.CardRail.FailRefunds = 1;

        var waiting = await h.Refunds.RefundAsync(Client, first.OrderId, new RefundCommand(10_000m, "INR", "Returned."), None);

        Assert.Equal(MerchantRefundStatus.Pending, waiting.Status); // not yet sent, but already owed
        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(5_000.01m, "INR", "Returned."), None)));
        var upToTheLimit = await h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(5_000m, "INR", "Returned."), None);
        Assert.Equal(MerchantRefundStatus.Succeeded, upToTheLimit.Status);
        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(0.01m, "INR", "Returned."), None)));
    }

    [Fact]
    public async Task HowMuchCanBeRefunded_FollowsWhatWasRefunded_AndEndsWhenNothingIsLeft()
    {
        var order = await _h.CompletedOrderAsync();

        var fresh = await Allowance(order);
        await Refund(order, 2_500m);
        var afterOne = await Allowance(order);
        await Refund(order, afterOne.Allowance!.Most.Amount); // as much as it says goes through
        var done = await Allowance(order);

        Assert.Equal(("10000.00 INR", "10000.00 INR"), (fresh.Allowance!.Left.ToString(), fresh.Allowance.Most.ToString()));
        Assert.Equal(_h.Time.GetUtcNow().AddDays(180), fresh.Allowance.Until);
        Assert.Equal(("7500.00 INR", "7500.00 INR"), (afterOne.Allowance.Left.ToString(), afterOne.Allowance.Most.ToString()));
        Assert.Null(fresh.Refusal);
        Assert.Null(afterOne.Refusal);
        Assert.Equal(("0.00 INR", "0.00 INR"), (done.Allowance!.Left.ToString(), done.Allowance.Most.ToString()));
        Assert.Equal(new RuleRefusal("REFUND_EXCEEDS_PAYMENT", "All of this payment has been refunded."), done.Refusal);
    }

    [Fact]
    public async Task HowMuchCanBeRefunded_CountsWhatTheMerchantOwes_WaitingRefundsToo()
    {
        var disputed = await _h.CompletedOrderAsync(18_000m);
        var refunded = await _h.CompletedOrderAsync(18_000m);
        var waiting = await _h.CompletedOrderAsync(18_000m);
        var asked = await _h.CompletedOrderAsync(18_000m);
        await _h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, null, CardDisputeReason.Fraud, None);
        await Refund(refunded, 15_000m);
        _h.CardRail.FailRefunds = 1;
        await Refund(waiting, 9_000m); // recorded, and not yet with the customer

        var some = await Allowance(asked);
        await Refund(asked, some.Allowance!.Most.Amount);
        var none = await Allowance(asked);

        Assert.Equal((18_000m, 8_000m), (some.Allowance.Left.Amount, some.Allowance.Most.Amount)); // 50,000 less the 18,000, 15,000 and 9,000
        Assert.Null(some.Refusal);
        Assert.Equal((10_000m, 0m), (none.Allowance!.Left.Amount, none.Allowance.Most.Amount));
        Assert.Equal("MERCHANT_REFUND_LIMIT", none.Refusal!.Code);
        Assert.Equal(none.Refusal.Message, (await Assert.ThrowsAsync<GatewayRuleException>(() => Refund(asked, 0.01m))).Message); // the refusal a refund gets
    }

    [Fact]
    public async Task HowMuchCanBeRefunded_IsNothingOnceTheTimeHasPassed_AndTheReasonSaysSo()
    {
        var order = await _h.CompletedOrderAsync();
        _h.Time.Advance(TimeSpan.FromDays(180));
        var lastMoment = await Allowance(order);
        _h.Time.Advance(TimeSpan.FromTicks(1));

        var late = await Allowance(order);

        Assert.Equal((10_000m, null), (lastMoment.Allowance!.Most.Amount, lastMoment.Refusal));
        Assert.Equal((10_000m, 0m), (late.Allowance!.Left.Amount, late.Allowance.Most.Amount));
        Assert.Equal("REFUND_WINDOW_CLOSED", late.Refusal!.Code);
    }

    [Fact]
    public async Task APaymentItsMerchantDoesNotRefundAtAll_SaysWhy_WithNoAmounts()
    {
        var unpaid = await _h.CreateOrderAsync();
        var disputed = await _h.CompletedOrderAsync();
        await _h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, 1_000m, CardDisputeReason.Fraud, None);
        var byPartner = await _h.CreateOrderAsync();
        await _h.OnRamp.RecordFiatPaymentAsync(
            new FiatPaymentConfirmation("sandbox-fiat", "sbx_pay_1", byPartner.OrderId, byPartner.Quote.SourceAmount, _h.Time.GetUtcNow()), None);
        var sent = (await _h.Orders.FindAsync(byPartner.OrderId, None))!;
        await _h.OnRamp.RecordConfirmationsAsync(Client, byPartner.OrderId, sent.Transfer!.TransactionHash, 100, None);

        var answers = new[] { await Allowance(unpaid), await Allowance(disputed), await Allowance(byPartner) };

        Assert.Equal(["REFUND_NOT_ALLOWED", "PAYMENT_DISPUTED", "REFUND_NOT_SUPPORTED"], answers.Select(answer => answer.Refusal!.Code));
        Assert.All(answers, answer => Assert.Null(answer.Allowance));
        Assert.Equal(answers.Select(answer => answer.Refusal!.Message), new[]
        {
            (await Assert.ThrowsAsync<GatewayRuleException>(() => Refund(unpaid, 1m))).Message,
            (await Assert.ThrowsAsync<GatewayRuleException>(() => Refund(disputed, 1m))).Message,
            (await Assert.ThrowsAsync<GatewayRuleException>(() => Refund(byPartner, 1m))).Message,
        });
    }

    [Fact]
    public async Task HowMuchCanBeRefunded_IsForTheMerchantWhosePaymentItIs()
    {
        var order = await _h.CompletedOrderAsync();

        var other = await Assert.ThrowsAsync<ResourceNotFoundException>(() => _h.Refunds.GetAllowanceAsync("client-b", order.OrderId, None));
        var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(() => _h.Refunds.GetAllowanceAsync(Client, Guid.NewGuid(), None));

        Assert.Equal(("ORDER_NOT_FOUND", "ORDER_NOT_FOUND"), (other.Code, missing.Code));
    }

    [Fact]
    public async Task ADisputeOpen_CountsAgainstWhatAMerchantMayOwe_UntilTheMerchantWinsIt()
    {
        using var h = new ProcessorHarness(Settings(new() { ["Gateway:Refunds:MaxOwedByMerchant"] = "15000" }));
        var disputed = await h.CompletedOrderAsync();
        var other = await h.CompletedOrderAsync();
        var third = await h.CompletedOrderAsync();
        var dispute = await h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, null, CardDisputeReason.NotReceived, None);
        await h.Disputes.AnswerAsync(Client, dispute.DisputeId, Evidence, None);

        // The network took 10,000 back from the gateway, so the merchant owes it: only 5,000 more may be refunded.
        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, other.OrderId, new RefundCommand(5_000.01m, "INR", "Returned."), None)));
        Assert.Equal(MerchantRefundStatus.Succeeded, (await h.Refunds.RefundAsync(Client, other.OrderId, new RefundCommand(5_000m, "INR", "Returned."), None)).Status);

        await h.DisputeSimulator.DecideAsync(Client, dispute.DisputeId, CardDisputeOutcome.Won, None);

        // The dispute was won, so its 10,000 is no longer owed: 5,000 of refunds are owed, and a whole payment of 10,000 fits under the limit.
        Assert.Equal(MerchantRefundStatus.Succeeded, (await h.Refunds.RefundAsync(Client, third.OrderId, new RefundCommand(10_000m, "INR", "Returned."), None)).Status);
        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, other.OrderId, new RefundCommand(0.01m, "INR", "Returned."), None)));
    }

    [Fact]
    public async Task ADisputeLost_KeepsCountingAgainstWhatAMerchantMayOwe()
    {
        using var h = new ProcessorHarness(Settings(new() { ["Gateway:Refunds:MaxOwedByMerchant"] = "15000" }));
        var disputed = await h.CompletedOrderAsync();
        var other = await h.CompletedOrderAsync();
        var dispute = await h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, null, CardDisputeReason.NotReceived, None);
        await h.Disputes.AnswerAsync(Client, dispute.DisputeId, Evidence, None);
        await h.DisputeSimulator.DecideAsync(Client, dispute.DisputeId, CardDisputeOutcome.Lost, None);

        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, other.OrderId, new RefundCommand(5_000.01m, "INR", "Returned."), None)));
        Assert.Equal(MerchantRefundStatus.Succeeded, (await h.Refunds.RefundAsync(Client, other.OrderId, new RefundCommand(5_000m, "INR", "Returned."), None)).Status);
    }

    [Fact]
    public async Task ARefundThatIsStillWaiting_AndADispute_AreBothCounted_ButNeitherTwice()
    {
        using var h = new ProcessorHarness(Settings(new() { ["Gateway:Refunds:MaxOwedByMerchant"] = "20000" }));
        var disputed = await h.CompletedOrderAsync();
        var first = await h.CompletedOrderAsync();
        var second = await h.CompletedOrderAsync();
        await h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, null, CardDisputeReason.NotReceived, None);   // 10,000 owed
        h.CardRail.FailRefunds = 1;
        var waiting = await h.Refunds.RefundAsync(Client, first.OrderId, new RefundCommand(6_000m, "INR", "Returned."), None);
        Assert.Equal(MerchantRefundStatus.Pending, waiting.Status);                                              // 6,000 more, not yet sent

        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(4_000.01m, "INR", "Returned."), None)));
        Assert.Equal(new RefundSweepResult(1, 0), await h.Refunds.SendPendingAsync(None));                       // the network takes it: booked, no longer pending

        // Counted once: 10,000 + 6,000 is what is owed now, so 4,000 more fit and not a paisa beyond.
        Assert.Equal(
            "MERCHANT_REFUND_LIMIT",
            await RefusedAsync(() => h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(4_000.01m, "INR", "Returned."), None)));
        Assert.Equal(MerchantRefundStatus.Succeeded, (await h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(4_000m, "INR", "Returned."), None)).Status);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task WhenTheNetworkIsDown_TheRefundWaits_AndTheSweepSendsItOnce(Type error)
    {
        var order = await _h.CompletedOrderAsync();
        await DrainRefundMessagesAsync();
        _h.CardRail.FailRefunds = 2;
        _h.CardRail.Failure = Failures.Of(error);

        var refund = await Refund(order, 2_500m);

        Assert.Equal(MerchantRefundStatus.Pending, refund.Status);
        Assert.Equal(0, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
        Assert.Contains(_h.Logs.Lines, line => line.Contains($"Refund {refund.RefundId}", StringComparison.Ordinal) && line.Contains("stays pending", StringComparison.Ordinal));
        Assert.Equal([(1, "Pending")], (await DrainRefundMessagesAsync()).Select(message => (message.Sequence, StatusOf(message))));

        Assert.Equal(new RefundSweepResult(0, 1), await _h.Refunds.SendPendingAsync(None)); // still down
        Assert.Equal(new RefundSweepResult(1, 0), await _h.Refunds.SendPendingAsync(None));
        Assert.Equal(new RefundSweepResult(0, 0), await _h.Refunds.SendPendingAsync(None));

        Assert.Equal(MerchantRefundStatus.Succeeded, (await _h.RefundStore.FindAsync(refund.RefundId, None))!.Status);
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
        Assert.Equal([(2, "Succeeded")], (await DrainRefundMessagesAsync()).Select(message => (message.Sequence, StatusOf(message))));
        Assert.Equal(3, _h.CardRail.RefundCalls);
    }

    [Fact]
    public async Task AMerchantWhoGivesUpWaiting_StillHasTheRefund_AndTheSweepSendsIt()
    {
        var order = await _h.CompletedOrderAsync();
        using var merchant = new CancellationTokenSource();
        _h.CardRail.FailRefunds = 1;
        _h.CardRail.Failure = Failures.GivenUpBy(merchant);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), merchant.Token));

        Assert.DoesNotContain(_h.Logs.Lines, line => line.Contains(nameof(OperationCanceledException), StringComparison.Ordinal));
        Assert.Equal(MerchantRefundStatus.Pending, Assert.Single(await _h.Refunds.ListAsync(Client, order.OrderId, None)).Status);
        Assert.Equal(new RefundSweepResult(1, 0), await _h.Refunds.SendPendingAsync(None));
    }

    [Fact]
    public async Task AReviewer_SeesTheRefundsTheNetworkHasNotConfirmed_OldestFirst_UpToTheLimit_UntilTheSweepSendsThem()
    {
        var first = await _h.CompletedOrderAsync();
        var second = await _h.CompletedOrderAsync();
        var third = await _h.CompletedOrderAsync();
        await Refund(third, 1_000m); // the network took this one at once
        _h.CardRail.FailRefunds = 2;
        var older = await Refund(first, 2_500m);
        _h.Time.Advance(TimeSpan.FromMinutes(3));
        var newer = await Refund(second, 3_500m);

        Assert.Equal([older.RefundId, newer.RefundId], (await _h.Refunds.ListPendingForReviewAsync(10, None)).Select(refund => refund.RefundId));
        Assert.Equal([older.RefundId], (await _h.Refunds.ListPendingForReviewAsync(1, None)).Select(refund => refund.RefundId));

        Assert.Equal(new RefundSweepResult(2, 0), await _h.Refunds.SendPendingAsync(None));
        Assert.Empty(await _h.Refunds.ListPendingForReviewAsync(10, None));
    }

    [Fact]
    public async Task WhenTheBooksCannotBeWritten_AfterTheNetworkReturnedTheMoney_TheSweepBooksItOnce_AndTheCustomerIsPaidOnce()
    {
        var order = await _h.CompletedOrderAsync();
        var networkTime = _h.Time.GetUtcNow();
        _h.RefundStore.FailNextSave = true;

        var refund = await Refund(order, 2_500m); // recorded, so the merchant's request succeeds; the sweep finishes it

        Assert.Equal(MerchantRefundStatus.Pending, refund.Status);
        Assert.Equal(0, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
        _h.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(new RefundSweepResult(1, 0), await _h.Refunds.SendPendingAsync(None));

        var done = (await _h.RefundStore.FindAsync(refund.RefundId, None))!;
        Assert.Equal((MerchantRefundStatus.Succeeded, networkTime), (done.Status, done.RefundedAt!.Value)); // the network's own record
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
        // The network gave back 2,500 once, not twice: the remaining 7,500 can still be refunded.
        Assert.Equal(MerchantRefundStatus.Succeeded, (await Refund(order, 7_500m)).Status);
    }

    [Fact]
    public async Task TwoRefundsAtOnce_ThatTogetherExceedThePayment_AreDecidedOneAtATime()
    {
        var order = await _h.CompletedOrderAsync();

        var outcomes = await Task.WhenAll(TryRefundAsync(order, 6_000m), TryRefundAsync(order, 6_000m));

        Assert.Equal(["REFUND_EXCEEDS_PAYMENT", "Succeeded"], outcomes.Order(StringComparer.Ordinal));
        Assert.Single(await _h.Refunds.ListAsync(Client, order.OrderId, None));
    }

    [Fact]
    public async Task TheMerchantsDecision_AndTheSending_EachTakeTheirOwnLock_AndReleaseIt()
    {
        var order = await _h.CompletedOrderAsync();
        var beforeRefund = _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)); // settling the order took it once, to see what the merchant owed

        var refund = await Refund(order, 1_000m);

        Assert.Equal(1, beforeRefund);
        Assert.Equal(beforeRefund + 1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
        Assert.Equal(1, _h.Locks.Acquisitions(OrderLockKeys.Refund(refund.RefundId)));
        Assert.False(_h.Locks.IsHeld(OrderLockKeys.Refunds(Client)));
        Assert.False(_h.Locks.IsHeld(OrderLockKeys.Refund(refund.RefundId)));
        Assert.NotEqual(OrderLockKeys.Refunds(Client), OrderLockKeys.Refunds("client-b"));
    }

    [Fact]
    public async Task TheDailyReport_ListsADoneRefund_AndTheBooksMatchIt()
    {
        var order = await _h.CompletedOrderAsync();
        var refund = await Refund(order, 2_500m);

        _h.Time.Advance(TimeSpan.FromHours(13)); // 06:30 IST the next day
        var run = Assert.Single(
            await _h.Services.GetRequiredService<ReconciliationService>().RunAsync(Day, None),
            entry => entry.Provider == GatewayProcessorProvider.ProviderName);

        Assert.Equal((2, 2, 2), (run.ReportLines, run.LedgerEntries, run.Matched));
        Assert.Empty(run.Discrepancies);
        var line = Assert.Single((await DayReportAsync()).Lines, line => line.Kind == EntryKinds.FiatRefunded);
        Assert.Equal((refund.ProviderRefundId, (Guid?)order.OrderId, 2_500m), (line.Reference, line.OrderId, line.Amount.Amount));
    }

    [Fact]
    public async Task APendingRefund_IsNotOnTheReport_UntilTheNetworkReturnsTheMoney_AndThenAtTheTimeItDid()
    {
        var order = await _h.CompletedOrderAsync();
        _h.CardRail.FailRefunds = 1;
        var asked = await Refund(order, 2_500m);

        Assert.DoesNotContain((await DayReportAsync()).Lines, line => line.Kind == EntryKinds.FiatRefunded);

        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.Refunds.SendPendingAsync(None);
        var line = Assert.Single((await DayReportAsync()).Lines, line => line.Kind == EntryKinds.FiatRefunded);
        Assert.Equal((asked.ProviderRefundId, asked.CreatedAt.AddHours(1)), (line.Reference, line.OccurredAt)); // when the money went back
    }

    private Task<SettlementReport> DayReportAsync() =>
        _h.Provider.GetReportAsync(
            Day, new DateTimeOffset(2026, 11, 23, 18, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 24, 18, 30, 0, TimeSpan.Zero), None);

    private static Dictionary<string, string?> Settings(Dictionary<string, string?>? more = null)
    {
        // These tests pay many orders of one merchant with one test card; the limits on that have their own tests.
        var settings = new Dictionary<string, string?>
        {
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
            ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
            ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
            ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
        };
        foreach (var (key, value) in more ?? [])
        {
            settings[key] = value;
        }

        return settings;
    }

    private Task<RefundAllowanceView> Allowance(PaymentOrder order) => _h.Refunds.GetAllowanceAsync(Client, order.OrderId, None);

    private Task<MerchantRefund> Refund(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    private async Task<string> TryRefundAsync(PaymentOrder order, decimal amount)
    {
        try
        {
            return (await Refund(order, amount)).Status.ToString();
        }
        catch (GatewayRuleException refused)
        {
            return refused.Code;
        }
    }

    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<GatewayRuleException>(action)).Code;

    /// <summary>The refund notifications waiting to be delivered, in order, marked delivered so the next call sees only newer ones.</summary>
    private async Task<List<OutboxMessage>> DrainRefundMessagesAsync()
    {
        var outbox = _h.Services.GetRequiredService<InMemoryOutbox>();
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

        return [.. drained.Where(message => message.AggregateType == MerchantRefundNotifications.RefundAggregate)];
    }

    private static string StatusOf(OutboxMessage message)
    {
        using var payload = System.Text.Json.JsonDocument.Parse(message.Payload);
        return payload.RootElement.GetProperty("data").GetProperty("status").GetString()!;
    }
}
