using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Payments the processor took that look risky wait for a reviewer before the merchant is settled: a large one, or one taken after
/// several declines on its card or UPI address. Through the real processor, order flow and review service.
/// </summary>
public sealed class RiskHoldTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ALargePayment_IsTaken_ThenWaitsForAReviewer_AndIsSettledOnceApproved()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(20_000m);

        var paid = await h.ApproveAsync(order, await h.StartUpiAsync(order));

        Assert.Equal(PaymentAttemptStatus.Captured, paid.Status);
        var held = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);
        var decision = held.ComplianceHistory[^1];
        Assert.Equal(ComplianceOutcome.ManualReview, decision.Outcome);
        Assert.Equal([RiskHoldReasons.LargePayment], decision.Reasons);
        Assert.EndsWith("+" + PaymentRiskHolds.Screener, decision.Screener, StringComparison.Ordinal);
        Assert.Equal(2, held.ComplianceHistory.Count);                                  // the check when the order was made, then one after the payment
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));     // the money is in, and booked
        Assert.Equal(0, await h.LedgerEntriesAsync(order, EntryKinds.CryptoPurchased));  // but nothing is bought for the merchant yet
        Assert.Contains(await Reviews(h).GetQueueAsync(None), item => item.Order.OrderId == order.OrderId);

        var approved = await Reviews(h).ReviewAsync(order.OrderId, ReviewActionKind.Approve, "officer", "A regular customer's large order.", null, None);

        Assert.Equal(OrderStatus.CryptoSent, approved.Status);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.CryptoPurchased));
    }

    [Fact]
    public async Task APaymentHeldForRisk_IsRefundedThroughTheProcessor_WhenTheReviewerDecidesSo()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(20_000m);
        var paid = await h.ApproveAsync(order, await h.StartUpiAsync(order));

        var refunded = await Reviews(h).ReviewAsync(order.OrderId, ReviewActionKind.RefundRiskHold, "officer", "The customer says it was not them.", null, None);

        Assert.Equal(OrderStatus.Refunded, refunded.Status);
        Assert.Equal(
            ["COMPLIANCE_REVIEW_REQUIRED", "REFUNDED_AFTER_RISK_REVIEW", "FIAT_REFUNDED"],
            refunded.Events.Skip(2).Select(step => step.Reason));
        Assert.Equal(PaymentAttemptStatus.Refunded, (await h.StoredAsync(paid)).Status);   // sent back over the network it came by
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatRefunded));
        Assert.Equal(0, await h.LedgerEntriesAsync(order, EntryKinds.CryptoPurchased));
        Assert.Equal(ReviewActionKind.RefundRiskHold, Assert.Single(refunded.ReviewActions).Kind);
        Assert.DoesNotContain(await Reviews(h).GetQueueAsync(None), item => item.Order.OrderId == order.OrderId);
    }

    [Fact]
    public async Task APaymentTheScreeningHeldToo_IsNotRefundedWithoutAReport()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(20_000m, address: SandboxWalletScreening.HighRiskAddress);
        var paid = await h.ApproveAsync(order, await h.StartUpiAsync(order));

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(
            () => Reviews(h).ReviewAsync(order.OrderId, ReviewActionKind.RefundRiskHold, "officer", "Refund.", null, None));

        Assert.Equal("REFUND_NOT_ALLOWED", refusal.Code);
        var held = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal((OrderStatus.ComplianceReview, 0), (held.Status, held.ReviewActions.Count));
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(paid)).Status);
    }

    [Fact]
    public async Task APaymentJustBelowTheHoldAmount_GoesStraightOn()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(19_999.99m);

        await h.ApproveAsync(order, await h.StartUpiAsync(order));

        var settled = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.CryptoSent, settled.Status);
        Assert.Equal(ComplianceOutcome.Approved, settled.ComplianceHistory[^1].Outcome);
        Assert.DoesNotContain(PaymentRiskHolds.Screener, settled.ComplianceHistory[^1].Screener, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVerifiedMerchant_IsHeldOnlyFromItsOwnHigherAmount()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:VerifiedMerchants"] = ProcessorHarness.Client });
        var ordinary = await h.CreateOrderAsync(74_999.99m);
        var large = await h.CreateOrderAsync(75_000m);

        await h.ApproveAsync(ordinary, await h.StartUpiAsync(ordinary));
        await h.ApproveAsync(large, await h.StartUpiAsync(large));

        Assert.Equal(OrderStatus.CryptoSent, (await h.Orders.FindAsync(ordinary.OrderId, None))!.Status);
        Assert.Equal(OrderStatus.ComplianceReview, (await h.Orders.FindAsync(large.OrderId, None))!.Status);
    }

    [Fact]
    public async Task APaymentTakenAfterTwoFailedChecksOnItsCard_WaitsForAReviewer()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        await FailTheBanksCheckAsync(h, order);
        await FailTheBanksCheckAsync(h, order);

        var paid = await h.EnterCodeAsync(order, await h.StartCardAsync(order, "4242 4242 4242 4242"));

        Assert.Equal(PaymentAttemptStatus.Captured, paid.Status);
        var held = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);
        Assert.Equal([RiskHoldReasons.AfterDeclines], held.ComplianceHistory[^1].Reasons);
    }

    [Fact]
    public async Task DeclinesOnAnotherOrder_Count_ForTheSameCard()
    {
        using var h = new ProcessorHarness();
        var first = await h.CreateOrderAsync();
        await FailTheBanksCheckAsync(h, first);
        await FailTheBanksCheckAsync(h, first);
        var second = await h.CreateOrderAsync();

        await h.EnterCodeAsync(second, await h.StartCardAsync(second, "4242 4242 4242 4242"));

        Assert.Equal(OrderStatus.ComplianceReview, (await h.Orders.FindAsync(second.OrderId, None))!.Status);
    }

    [Fact]
    public async Task OneDecline_OrAnotherCardsDeclines_OrDeclinesLongBefore_DoNotHoldAPayment()
    {
        using var h = new ProcessorHarness();
        var once = await h.CreateOrderAsync();
        await FailTheBanksCheckAsync(h, once);
        await h.EnterCodeAsync(once, await h.StartCardAsync(once, "4242 4242 4242 4242"));      // one failed check: not enough

        var otherCard = await h.CreateOrderAsync();
        await FailTheBanksCheckAsync(h, otherCard, "5555 5555 5555 4444");
        await FailTheBanksCheckAsync(h, otherCard, "5555 5555 5555 4444");
        await h.ApproveAsync(otherCard, await h.StartUpiAsync(otherCard));                       // two failed checks, but on another card

        var longBefore = await h.CreateOrderAsync();
        await FailTheBanksCheckAsync(h, longBefore);                                              // the first card's second failed check
        h.Time.Advance(TimeSpan.FromMinutes(61));                                                // and both are now out of the window
        var later = await h.CreateOrderAsync();
        await h.EnterCodeAsync(later, await h.StartCardAsync(later, "4242 4242 4242 4242"));

        Assert.Equal(
            [OrderStatus.CryptoSent, OrderStatus.CryptoSent, OrderStatus.CryptoSent],
            await Task.WhenAll(new[] { once, otherCard, later }.Select(async order => (await h.Orders.FindAsync(order.OrderId, None))!.Status)));
    }

    [Fact]
    public async Task DeclinesJustInsideTheWindow_StillCount()
    {
        using var h = new ProcessorHarness();
        var first = await h.CreateOrderAsync();
        await FailTheBanksCheckAsync(h, first);
        await FailTheBanksCheckAsync(h, first);
        h.Time.Advance(TimeSpan.FromMinutes(59));
        var second = await h.CreateOrderAsync();

        await h.EnterCodeAsync(second, await h.StartCardAsync(second, "4242 4242 4242 4242"));

        Assert.Equal(OrderStatus.ComplianceReview, (await h.Orders.FindAsync(second.OrderId, None))!.Status);
    }

    [Fact]
    public async Task ACustomerRefusingTheirOwnUpiRequest_IsNotADecline()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        for (var refused = 0; refused < 3; refused++)
        {
            var asked = await h.StartUpiAsync(order);
            Assert.Equal(DeclineCodes.CustomerDeclined, (await h.AnswerAsync(order, asked, new ApprovalResponse(approved: false))).DeclineCode);
        }

        await h.ApproveAsync(order, await h.StartUpiAsync(order));

        Assert.Equal(OrderStatus.CryptoSent, (await h.Orders.FindAsync(order.OrderId, None))!.Status);
    }

    [Fact]
    public async Task AScreeningReason_AndARiskReason_AreShownTogether()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(20_000m, address: SandboxWalletScreening.HighRiskAddress);

        await h.ApproveAsync(order, await h.StartUpiAsync(order));

        var held = (await h.Orders.FindAsync(order.OrderId, None))!;
        var decision = held.ComplianceHistory[^1];
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);
        Assert.Equal(["WALLET_HIGH_RISK", RiskHoldReasons.LargePayment], decision.Reasons);
        Assert.Equal("sandbox-wallet-screening+" + PaymentRiskHolds.Screener, decision.Screener);
    }

    [Fact]
    public void ARejectionStaysARejection_WithTheRiskReasonsAdded()
    {
        var rejected = new ComplianceDecision(Guid.NewGuid(), ComplianceOutcome.Rejected, ["CUSTOMER_SANCTIONED"], "screening", Fixtures.Start);
        var approved = rejected with { Outcome = ComplianceOutcome.Approved, Reasons = [] };

        var stillRejected = PaymentRiskHolds.Combine(rejected, [RiskHoldReasons.LargePayment]);
        var nowHeld = PaymentRiskHolds.Combine(approved, [RiskHoldReasons.AfterDeclines]);

        Assert.Equal((ComplianceOutcome.Rejected, "screening+risk-rules"), (stillRejected.Outcome, stillRejected.Screener));
        Assert.Equal(["CUSTOMER_SANCTIONED", RiskHoldReasons.LargePayment], stillRejected.Reasons);
        Assert.Equal(ComplianceOutcome.ManualReview, nowHeld.Outcome);
        Assert.Equal([RiskHoldReasons.AfterDeclines], nowHeld.Reasons);
        Assert.Same(approved, PaymentRiskHolds.Combine(approved, []));                  // nothing risky: the screening's own decision, untouched
    }

    [Fact]
    public async Task AnOrderNotPaidThroughTheProcessor_IsNeverHeldByItsRules()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(50_000m);                                      // above the hold amount, but never paid through the processor

        Assert.Empty(await h.Services.GetRequiredService<PaymentRiskHolds>().ReasonsAsync(order, None));
    }

    // ---- helpers ----

    private static ComplianceReviewService Reviews(ProcessorHarness h) => h.Services.GetRequiredService<ComplianceReviewService>();

    /// <summary>A card payment whose one-time password is typed wrong until the bank gives up.</summary>
    private static async Task FailTheBanksCheckAsync(ProcessorHarness h, PaymentOrder order, string card = "4242 4242 4242 4242")
    {
        var attempt = await h.StartCardAsync(order, card);
        while (attempt.Status == PaymentAttemptStatus.AwaitingAuthentication)
        {
            attempt = await h.EnterCodeAsync(order, attempt, "000000");
        }

        Assert.Equal((PaymentAttemptStatus.AuthenticationFailed, DeclineCodes.AuthenticationFailed), (attempt.Status, attempt.DeclineCode));
    }
}
