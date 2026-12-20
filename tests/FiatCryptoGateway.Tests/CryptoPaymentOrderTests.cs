using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Tests;

public sealed class CryptoPaymentOrderTests
{
    private const int Required = CryptoFixtures.RequiredConfirmations;
    private const string Hash = CryptoFixtures.DepositHash;
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(5);

    // ---- the whole journey ----

    [Fact]
    public void HappyPath_RecordsEveryTransitionInOrder()
    {
        var payment = CryptoFixtures.Payment();

        payment.AttachDepositAddress("test-custody", CryptoFixtures.DepositAddress);
        payment.RecordDeposit(CryptoFixtures.Deposit(payment), Later);
        payment.RecordConfirmations(Hash, Required, Required, Later);
        payment.ApplyCompliance(CryptoFixtures.Decision(payment), Later);
        payment.ScheduleSettlement(Later, Later); // due the moment it is approved: scheduling is no step of the payment's history
        payment.RecordSettlementTransfer(CryptoFixtures.Settlement(payment), Later);
        payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, Required, Required, Later);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "SETTLEMENT_BROADCAST", "SETTLEMENT_CONFIRMED"],
            payment.Events.Select(step => step.Reason));
        Assert.Equal([1, 2, 3, 4, 5, 6], payment.Events.Select(step => step.Sequence));
        Assert.Null(payment.Events[0].From);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Events[0].To);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Events[^1].From);
        Assert.Equal(Later, payment.UpdatedAt);
    }

    [Fact]
    public void ANewPayment_IsAwaitingItsDeposit_AndKnowsWhoItIsFor()
    {
        var quote = CryptoFixtures.Quote();

        var payment = CryptoFixtures.Payment(quote);

        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        Assert.Equal((Fixtures.ClientId, "cust_verified", Fixtures.Address), (payment.ClientId, payment.CustomerId, payment.MerchantAddress));
        Assert.Equal(quote.PayBy, payment.PayBy);
        Assert.Equal(Fixtures.Start, payment.CreatedAt);
        Assert.Null(payment.Deposit);
        Assert.Null(payment.DepositAddress);
        Assert.Null(payment.Compliance);
        Assert.Empty(payment.ReviewActions);
    }

    [Fact]
    public void ACrossClientOrExpiredQuote_CannotStartAPayment()
    {
        var quote = CryptoFixtures.Quote();

        var other = Assert.Throws<GatewayRuleException>(() =>
            CryptoPaymentOrder.Create(Guid.NewGuid(), "client-b", "cust_verified", quote, Fixtures.Address, Fixtures.Start));
        var expired = Assert.Throws<GatewayRuleException>(() =>
            CryptoPaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", quote, Fixtures.Address, quote.PayBy));
        var otherCase = Assert.Throws<GatewayRuleException>(() =>
            CryptoPaymentOrder.Create(Guid.NewGuid(), "CLIENT-A", "cust_verified", quote, Fixtures.Address, Fixtures.Start));
        Assert.Throws<ArgumentException>(() =>
            CryptoPaymentOrder.Create(Guid.Empty, Fixtures.ClientId, "cust_verified", quote, Fixtures.Address, Fixtures.Start));

        Assert.Equal("QUOTE_NOT_FOUND", other.Code);
        Assert.Equal("QUOTE_NOT_FOUND", otherCase.Code);                       // client IDs are exact, not case-insensitive
        Assert.Equal("QUOTE_EXPIRED", expired.Code);
    }

    [Fact]
    public void ANewPayment_NeedsAClientACustomerAndAMerchantWallet()
    {
        var quote = CryptoFixtures.Quote();

        Assert.Throws<ArgumentException>(() => CryptoPaymentOrder.Create(Guid.NewGuid(), " ", "cust_verified", quote, Fixtures.Address, Fixtures.Start));
        Assert.Throws<ArgumentException>(() => CryptoPaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, " ", quote, Fixtures.Address, Fixtures.Start));
        Assert.Throws<ArgumentException>(() => CryptoPaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", quote, " ", Fixtures.Start));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", null!, Fixtures.Address, Fixtures.Start));
    }

    [Fact]
    public void TheDepositAddress_CanBeAttachedOnce()
    {
        var payment = CryptoFixtures.Payment();
        payment.AttachDepositAddress("test-custody", CryptoFixtures.DepositAddress);

        Assert.Equal(("test-custody", CryptoFixtures.DepositAddress), (payment.DepositProvider, payment.DepositAddress));
        Assert.Throws<InvalidOperationException>(() => payment.AttachDepositAddress("test-custody", "0x4444444444444444444444444444444444444444"));
        Assert.Equal(CryptoFixtures.DepositAddress, payment.DepositAddress);
    }

    // ---- the deposit decides the payment ----

    [Fact]
    public void ADeposit_IsConfirming_UntilItIsBuriedDeepEnough()
    {
        var payment = CryptoFixtures.WithDeposit();

        payment.RecordConfirmations(Hash, 5, Required, Later);

        Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);
        Assert.Equal(5, payment.Deposit!.Confirmations);
        Assert.Null(payment.Deposit.ConfirmedAt);

        payment.RecordConfirmations(Hash, 3, Required, Later);               // a lower count never moves it back
        Assert.Equal(5, payment.Deposit.Confirmations);

        payment.RecordConfirmations(Hash, Required - 1, Required, Later);
        Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);

        payment.RecordConfirmations(Hash, Required, Required, Later);

        Assert.Equal(CryptoPaymentStatus.Received, payment.Status);
        Assert.Equal((Required, Later), (payment.Deposit.Confirmations, payment.Deposit.ConfirmedAt));
        Assert.Equal("DEPOSIT_CONFIRMED", payment.Events[^1].Reason);
    }

    [Fact]
    public void ANewDeposit_IsNeverConfirmedYet_WhateverTheCallerSays()
    {
        var payment = CryptoFixtures.Payment();

        payment.RecordDeposit(CryptoFixtures.Deposit(payment) with { ConfirmedAt = Later, Confirmations = 99 }, Later);

        Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);
        Assert.Null(payment.Deposit!.ConfirmedAt);
        Assert.Equal(99, payment.Deposit.Confirmations);          // the depth is kept; judging it is a separate step
    }

    [Fact]
    public void ADepositOfTheWrongAmount_IsRefundedNotAccepted_OnlyOnceConfirmed()
    {
        foreach (var delta in new[] { -0.000001m, 0.000001m, 1m, -50m })
        {
            var payment = CryptoFixtures.Payment();
            var amount = new Money(payment.Quote.PayAmount.Amount + delta, Fixtures.Usdc);
            payment.RecordDeposit(CryptoFixtures.Deposit(payment, amount), Later);

            payment.RecordConfirmations(Hash, Required - 1, Required, Later);
            Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);

            payment.RecordConfirmations(Hash, Required, Required, Later);

            Assert.Equal(CryptoPaymentStatus.RefundPending, payment.Status);
            Assert.Equal("DEPOSIT_AMOUNT_MISMATCH", payment.Events[^1].Reason);
        }
    }

    [Fact]
    public void ADepositSeenAfterTheDeadline_IsRefunded_ButOneSeenAtTheDeadlineIsHonoured()
    {
        var late = CryptoFixtures.Payment();
        late.RecordDeposit(CryptoFixtures.Deposit(late, seenAt: late.PayBy.AddTicks(1)), Later);
        late.RecordConfirmations(Hash, Required, Required, Later);

        var onTime = CryptoFixtures.Payment();
        onTime.RecordDeposit(CryptoFixtures.Deposit(onTime, seenAt: onTime.PayBy), Later);
        onTime.RecordConfirmations(Hash, Required, Required, Later);

        Assert.Equal((CryptoPaymentStatus.RefundPending, "DEPOSIT_AFTER_DEADLINE"), (late.Status, late.Events[^1].Reason));
        Assert.Equal(CryptoPaymentStatus.Received, onTime.Status);
    }

    [Fact]
    public void WhenBothAreWrong_TheAmountIsTheReasonGiven()
    {
        var payment = CryptoFixtures.Payment();
        var amount = new Money(payment.Quote.PayAmount.Amount + 1m, Fixtures.Usdc);
        payment.RecordDeposit(CryptoFixtures.Deposit(payment, amount, seenAt: payment.PayBy.AddMinutes(1)), Later);

        payment.RecordConfirmations(Hash, Required, Required, Later);

        Assert.Equal("DEPOSIT_AMOUNT_MISMATCH", payment.Events[^1].Reason);
    }

    [Fact]
    public void ADepositInAnotherAsset_OrOfNothing_IsNotRecorded()
    {
        var payment = CryptoFixtures.Payment();

        var wrongAsset = Assert.Throws<GatewayRuleException>(() =>
            payment.RecordDeposit(CryptoFixtures.Deposit(payment, new Money(118m, CryptoFixtures.Usdt)), Later));
        var zero = Assert.Throws<GatewayRuleException>(() =>
            payment.RecordDeposit(CryptoFixtures.Deposit(payment, new Money(0m, Fixtures.Usdc)), Later));

        Assert.Equal("DEPOSIT_ASSET_MISMATCH", wrongAsset.Code);
        Assert.Equal("DEPOSIT_ASSET_MISMATCH", zero.Code);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        Assert.Null(payment.Deposit);
    }

    [Fact]
    public void TheDepositNeedsATransactionAndAPayingWallet()
    {
        var payment = CryptoFixtures.Payment();

        Assert.Throws<ArgumentException>(() =>
            payment.RecordDeposit(CryptoFixtures.Deposit(payment) with { TransactionHash = " " }, Later));
        Assert.Throws<ArgumentException>(() =>
            payment.RecordDeposit(CryptoFixtures.Deposit(payment) with { FromAddress = "" }, Later));
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
    }

    [Fact]
    public void OnlyTheFirstDepositDecidesThePayment()
    {
        var payment = CryptoFixtures.WithDeposit();
        var second = CryptoFixtures.Deposit(payment) with { TransactionHash = "0xdeposit0002" };

        var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordDeposit(second, Later));

        Assert.Equal("PAYMENT_STATE_CONFLICT", refusal.Code);
        Assert.Equal(Hash, payment.Deposit!.TransactionHash);
    }

    [Fact]
    public void AConfirmationForAnotherTransaction_IsRefused()
    {
        var payment = CryptoFixtures.WithDeposit();

        foreach (var hash in new[] { "0xother", Hash.ToUpperInvariant() })    // a hash is matched exactly, not loosely
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordConfirmations(hash, Required, Required, Later));

            Assert.Equal("TRANSACTION_MISMATCH", refusal.Code);
        }

        Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);
    }

    [Fact]
    public void ConfirmationsCannotBeRecordedBeforeADepositExists_OrAfterItIsJudged()
    {
        var waiting = CryptoFixtures.Payment();
        var received = CryptoFixtures.Received();

        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => waiting.RecordConfirmations(Hash, 1, Required, Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => received.RecordConfirmations(Hash, Required, Required, Later)).Code);
    }

    [Fact]
    public void ConfirmationCounts_MustBeSensible()
    {
        var payment = CryptoFixtures.WithDeposit();

        Assert.Throws<ArgumentOutOfRangeException>(() => payment.RecordConfirmations(Hash, -1, Required, Later));
        Assert.Throws<ArgumentOutOfRangeException>(() => payment.RecordConfirmations(Hash, 1, 0, Later));
    }

    // ---- expiry ----

    [Fact]
    public void AnUnpaidPayment_ExpiresOnlyAfterItsDeadline()
    {
        var payment = CryptoFixtures.Payment();

        Assert.False(payment.ExpireIfOverdue(payment.PayBy));
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);

        Assert.True(payment.ExpireIfOverdue(payment.PayBy.AddSeconds(1)));

        Assert.Equal((CryptoPaymentStatus.Expired, "PAYMENT_WINDOW_ELAPSED"), (payment.Status, payment.Events[^1].Reason));
        Assert.False(payment.ExpireIfOverdue(payment.PayBy.AddHours(1)));      // already expired: nothing more to do
    }

    [Fact]
    public void APaymentWithADepositSeen_DoesNotExpire()
    {
        var payment = CryptoFixtures.WithDeposit();

        Assert.False(payment.ExpireIfOverdue(payment.PayBy.AddHours(1)));
        Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);
    }

    [Fact]
    public void ADepositSeenInTime_ButNoticedAfterTheExpiry_IsStillHonoured()
    {
        var payment = CryptoFixtures.Payment();
        Assert.True(payment.ExpireIfOverdue(payment.PayBy.AddMinutes(1)));

        payment.RecordDeposit(CryptoFixtures.Deposit(payment, seenAt: payment.PayBy.AddSeconds(-30)), payment.PayBy.AddMinutes(2));
        payment.RecordConfirmations(Hash, Required, Required, payment.PayBy.AddMinutes(3));

        Assert.Equal(CryptoPaymentStatus.Received, payment.Status);
        Assert.Equal(
            ["PAYMENT_CREATED", "PAYMENT_WINDOW_ELAPSED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED"],
            payment.Events.Select(step => step.Reason));
    }

    [Fact]
    public void ADepositThatArrivesAfterTheExpiry_IsRefunded()
    {
        var payment = CryptoFixtures.Payment();
        Assert.True(payment.ExpireIfOverdue(payment.PayBy.AddMinutes(1)));

        payment.RecordDeposit(CryptoFixtures.Deposit(payment, seenAt: payment.PayBy.AddMinutes(2)), payment.PayBy.AddMinutes(3));
        payment.RecordConfirmations(Hash, Required, Required, payment.PayBy.AddMinutes(4));

        Assert.Equal((CryptoPaymentStatus.RefundPending, "DEPOSIT_AFTER_DEADLINE"), (payment.Status, payment.Events[^1].Reason));
    }

    // ---- compliance and review ----

    [Fact]
    public void Compliance_ApprovesRejectsOrHolds_AndKeepsEveryDecision()
    {
        var approved = CryptoFixtures.Received();
        approved.ApplyCompliance(CryptoFixtures.Decision(approved), Later);

        var rejected = CryptoFixtures.Received();
        rejected.ApplyCompliance(CryptoFixtures.Decision(rejected, ComplianceOutcome.Rejected), Later);

        var held = CryptoFixtures.Received();
        held.ApplyCompliance(CryptoFixtures.Decision(held, ComplianceOutcome.ManualReview), Later);

        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, approved.Status);
        Assert.Equal(CryptoPaymentStatus.ComplianceRejected, rejected.Status);
        Assert.Equal(CryptoPaymentStatus.ComplianceReview, held.Status);
        Assert.Equal("COMPLIANCE_REVIEW_REQUIRED", held.Events[^1].Reason);
        Assert.Equal(ComplianceOutcome.ManualReview, held.Compliance!.Outcome);
        Assert.Single(held.ComplianceHistory);
    }

    [Fact]
    public void AHeldPayment_ScreenedAgainWithTheSameResult_StaysHeldWithoutANewTransition()
    {
        var payment = CryptoFixtures.InReview();
        var events = payment.Events.Count;

        payment.ApplyCompliance(CryptoFixtures.Decision(payment, ComplianceOutcome.ManualReview), Later);

        Assert.Equal(CryptoPaymentStatus.ComplianceReview, payment.Status);
        Assert.Equal(events, payment.Events.Count);
        Assert.Equal(2, payment.ComplianceHistory.Count);
    }

    [Fact]
    public void ADecisionForAnotherPayment_OrAtTheWrongTime_IsRefused()
    {
        var payment = CryptoFixtures.Received();
        var other = CryptoFixtures.Received();
        var waiting = CryptoFixtures.Payment();

        var confirming = CryptoFixtures.WithDeposit();

        var mismatch = Assert.Throws<GatewayRuleException>(() => payment.ApplyCompliance(CryptoFixtures.Decision(other), Later));
        var early = Assert.Throws<GatewayRuleException>(() => waiting.ApplyCompliance(CryptoFixtures.Decision(waiting), Later));
        var unconfirmed = Assert.Throws<GatewayRuleException>(() => confirming.ApplyCompliance(CryptoFixtures.Decision(confirming), Later));

        Assert.Equal("PAYMENT_MISMATCH", mismatch.Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", early.Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", unconfirmed.Code);      // a deposit is judged only once it is confirmed
        Assert.Equal(CryptoPaymentStatus.Received, payment.Status);
        Assert.Empty(payment.ComplianceHistory);
    }

    [Fact]
    public void TheScreeningDoneBeforeAnyDeposit_IsKeptWithoutChangingState()
    {
        var payment = CryptoFixtures.Payment();
        var decision = CryptoFixtures.Decision(payment);

        payment.RecordPrePaymentScreening(decision);

        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        Assert.Equal(decision, payment.Compliance);
        Assert.Single(payment.Events);

        var received = CryptoFixtures.Received();
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => received.RecordPrePaymentScreening(CryptoFixtures.Decision(received))).Code);
        Assert.Equal("PAYMENT_MISMATCH", Assert.Throws<GatewayRuleException>(() => payment.RecordPrePaymentScreening(CryptoFixtures.Decision(received))).Code);
    }

    [Fact]
    public void AReviewer_CanApproveAHeldPayment_AndTheApprovalIsKept()
    {
        var payment = CryptoFixtures.InReview();

        payment.Review(ReviewActionKind.Approve, "reviewer-1", "Checked the payer's history.", null, Later);

        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        var action = Assert.Single(payment.ReviewActions);
        Assert.Equal((1, ReviewActionKind.Approve, "reviewer-1", "Checked the payer's history.", Later), (action.Sequence, action.Kind, action.Reviewer, action.Reason, action.OccurredAt));
        Assert.Equal(("reviewer:reviewer-1", ComplianceOutcome.Approved), (payment.Compliance!.Screener, payment.Compliance.Outcome));
        Assert.Equal(["REVIEWER_APPROVED"], payment.Compliance.Reasons);
    }

    [Fact]
    public void AReviewer_CanRejectAHeldPayment()
    {
        var payment = CryptoFixtures.InReview();

        payment.Review(ReviewActionKind.Reject, "reviewer-1", "Payer wallet is linked to fraud.", null, Later);

        Assert.Equal(CryptoPaymentStatus.ComplianceRejected, payment.Status);
        Assert.Equal(["REVIEWER_REJECTED"], payment.Compliance!.Reasons);
    }

    [Fact]
    public void RejectedCrypto_IsFrozenAndReported_ThenReleasedForRefund_ThenRefunded()
    {
        var payment = CryptoFixtures.Rejected();

        payment.Review(ReviewActionKind.FreezeAndReport, "reviewer-1", "Matches a known scam address.", "STR-2026-001", Later);
        Assert.Equal((CryptoPaymentStatus.Frozen, "STR-2026-001"), (payment.Status, payment.ReportReference));

        payment.Review(ReviewActionKind.ReleaseForRefund, "reviewer-2", "Police confirmed it may be returned.", "STRAY-REFERENCE", Later);
        Assert.Equal(CryptoPaymentStatus.RefundPending, payment.Status);

        payment.RecordRefund(CryptoFixtures.Refund(payment), Later);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
        Assert.Equal(["FROZEN_AND_REPORTED", "RELEASED_FOR_REFUND", "CRYPTO_REFUNDED"], payment.Events.TakeLast(3).Select(step => step.Reason));
        Assert.Equal([1, 2], payment.ReviewActions.Select(action => action.Sequence));
        Assert.Equal(["STR-2026-001", null], payment.ReviewActions.Select(action => action.ReportReference));
    }

    [Fact]
    public void EveryReviewAction_NeedsAReasonAndAReviewer()
    {
        var payment = CryptoFixtures.InReview();

        foreach (var reason in new[] { "", " ", null!, new string('x', 2001) })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => payment.Review(ReviewActionKind.Approve, "reviewer-1", reason, null, Later));
            Assert.Equal("REASON_REQUIRED", refusal.Code);
        }

        Assert.Throws<ArgumentException>(() => payment.Review(ReviewActionKind.Approve, " ", "ok", null, Later));
        Assert.Equal(CryptoPaymentStatus.ComplianceReview, payment.Status);
        Assert.Empty(payment.ReviewActions);

        payment.Review(ReviewActionKind.Approve, "reviewer-1", new string('x', 2000), null, Later);   // exactly the limit is fine
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
    }

    [Fact]
    public void FreezingNeedsTheReportReference_AndOnlyApplyToRejectedCrypto()
    {
        var rejected = CryptoFixtures.Rejected();

        foreach (var reference in new[] { null, "", "  " })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() =>
                rejected.Review(ReviewActionKind.FreezeAndReport, "reviewer-1", "Reason.", reference, Later));
            Assert.Equal("REPORT_REFERENCE_REQUIRED", refusal.Code);
        }

        Assert.Equal(CryptoPaymentStatus.ComplianceRejected, rejected.Status);

        var held = CryptoFixtures.InReview();
        var early = Assert.Throws<GatewayRuleException>(() => held.Review(ReviewActionKind.FreezeAndReport, "reviewer-1", "Reason.", "STR-1", Later));
        Assert.Equal("PAYMENT_STATE_CONFLICT", early.Code);
    }

    [Fact]
    public void ReviewActions_OnlyApplyInTheStateTheyAreFor()
    {
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => CryptoFixtures.Received().Review(ReviewActionKind.Approve, "r", "Reason.", null, Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => CryptoFixtures.Rejected().Review(ReviewActionKind.ReleaseForRefund, "r", "Reason.", null, Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => CryptoFixtures.Frozen().Review(ReviewActionKind.Reject, "r", "Reason.", null, Later)).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => CryptoFixtures.InReview().Review((ReviewActionKind)99, "r", "Reason.", null, Later));
    }

    // ---- settlement ----

    [Fact]
    public void TheMerchantIsPaidOnlyAfterComplianceApproves()
    {
        var payment = CryptoFixtures.Received();

        var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordSettlementTransfer(CryptoFixtures.Settlement(payment), Later));

        Assert.Equal("PAYMENT_STATE_CONFLICT", refusal.Code);
        Assert.Null(payment.SettlementTransfer);
    }

    [Fact]
    public void TheTimeTheMerchantFallsDue_IsFixedOnce_AndIsNotAChangeOfStatus()
    {
        var payment = CryptoFixtures.ReadyToSettle();
        var events = payment.Events.Count;
        Assert.Null(payment.SettlementDueAt);
        Assert.False(payment.IsSettlementDue(Fixtures.Start.AddYears(10)));         // a payment whose time is not fixed is never due

        var due = Later.AddDays(1);
        payment.ScheduleSettlement(due, Later);

        Assert.Equal((due, Later, CryptoPaymentStatus.ReadyToSettle), (payment.SettlementDueAt, payment.UpdatedAt, payment.Status));
        Assert.Equal(events, payment.Events.Count);

        foreach (var another in new[] { due.AddDays(1), due.AddSeconds(-1), Later })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => payment.ScheduleSettlement(another, Later));
            Assert.Equal("PAYMENT_STATE_CONFLICT", refusal.Code);
        }

        Assert.Equal(due, payment.SettlementDueAt);
    }

    [Fact]
    public void TheTimeTheMerchantFallsDue_IsNeverBeforeTheMomentItIsFixed_ButMayBeThatMoment()
    {
        var early = CryptoFixtures.ReadyToSettle();
        var updatedAt = early.UpdatedAt;

        Assert.Throws<ArgumentOutOfRangeException>(() => early.ScheduleSettlement(Later.AddTicks(-1), Later));

        Assert.Equal((null, updatedAt), (early.SettlementDueAt, early.UpdatedAt));        // nothing was changed

        var standard = CryptoFixtures.ReadyToSettle();
        standard.ScheduleSettlement(Later, Later);                                          // the standard schedule: due the moment it is fixed
        Assert.True(standard.IsSettlementDue(Later));
    }

    [Fact]
    public void TheTimeTheMerchantFallsDue_IsOnlyFixedForAPaymentReadyToSettleInAStablecoin()
    {
        foreach (var payment in new[] { CryptoFixtures.Payment(), CryptoFixtures.Received(), CryptoFixtures.InReview(), CryptoFixtures.SettlementSent(), CryptoFixtures.RefundPending() })
        {
            var before = payment.SettlementDueAt;

            var refusal = Assert.Throws<GatewayRuleException>(() => payment.ScheduleSettlement(Later.AddDays(1), Later));

            Assert.Equal("PAYMENT_STATE_CONFLICT", refusal.Code);
            Assert.Equal(before, payment.SettlementDueAt);
        }

        var rupees = CryptoFixtures.RupeeReadyToSell();
        Assert.Throws<InvalidOperationException>(() => rupees.ScheduleSettlement(Later.AddDays(1), Later));
        Assert.Null(rupees.SettlementDueAt);
    }

    [Fact]
    public void TheMerchantIsDue_FromTheMomentTheTimeComes_AndNotOneTickBefore()
    {
        var payment = CryptoFixtures.ReadyToSettle();
        var due = Later.AddHours(6);
        payment.ScheduleSettlement(due, Later);

        Assert.False(payment.IsSettlementDue(Later));
        Assert.False(payment.IsSettlementDue(due.AddTicks(-1)));
        Assert.True(payment.IsSettlementDue(due));
        Assert.True(payment.IsSettlementDue(due.AddTicks(1)));
    }

    [Fact]
    public void TheMerchantIsNotPaid_UntilItFallsDue()
    {
        var unscheduled = CryptoFixtures.ReadyToSettle();
        var refusal = Assert.Throws<GatewayRuleException>(() => unscheduled.RecordSettlementTransfer(CryptoFixtures.Settlement(unscheduled), Later));
        Assert.Equal("SETTLEMENT_NOT_DUE", refusal.Code);
        Assert.Null(unscheduled.SettlementTransfer);

        var waiting = CryptoFixtures.ReadyToSettle();
        var due = Later.AddDays(1);
        waiting.ScheduleSettlement(due, Later);
        var transfer = CryptoFixtures.Settlement(waiting);

        var early = Assert.Throws<GatewayRuleException>(() => waiting.RecordSettlementTransfer(transfer, due.AddTicks(-1)));

        Assert.Equal("SETTLEMENT_NOT_DUE", early.Code);
        Assert.Null(waiting.SettlementTransfer);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, waiting.Status);

        waiting.RecordSettlementTransfer(transfer, due);                                    // at the very moment it falls due

        Assert.Equal((CryptoPaymentStatus.SettlementSent, due), (waiting.Status, waiting.Events[^1].OccurredAt));
    }

    [Fact]
    public void TheSettlementTransfer_MustMatchTheQuoteTheMerchantAndTheFeeAsset()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var terms = CryptoFixtures.Terms(payment);

        var wrongAmount = CryptoFixtures.Settlement(payment, amount: terms.Amount.Add(new Money(0.000001m, Fixtures.Usdc)));
        var shortAmount = CryptoFixtures.Settlement(payment, amount: terms.Amount.Subtract(new Money(0.000001m, Fixtures.Usdc)));
        var wrongAddress = CryptoFixtures.Settlement(payment, address: "0x9999999999999999999999999999999999999999");
        var wrongFeeAsset = CryptoFixtures.Settlement(payment, networkFee: new Money(0.0004m, Fixtures.Usdc));

        foreach (var transfer in new[] { wrongAmount, shortAmount, wrongAddress, wrongFeeAsset })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordSettlementTransfer(transfer, Later));
            Assert.Equal("TRANSFER_MISMATCH", refusal.Code);
        }

        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
    }

    [Fact]
    public void ATransferForAnotherPayment_IsRefused()
    {
        var payment = CryptoFixtures.ReadyToSettle();
        var other = CryptoFixtures.ReadyToSettle();

        var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordSettlementTransfer(CryptoFixtures.Settlement(other), Later));

        Assert.Equal("PAYMENT_MISMATCH", refusal.Code);
    }

    [Fact]
    public void TheSettlement_IsCompleteOnlyOnceItIsBuriedDeepEnough()
    {
        var payment = CryptoFixtures.SettlementSent();

        payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, 4, Required, Later);
        Assert.Equal((CryptoPaymentStatus.SettlementSent, 4), (payment.Status, payment.SettlementConfirmations));

        payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, 2, Required, Later);
        Assert.Equal(4, payment.SettlementConfirmations);

        payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, Required - 1, Required, Later);
        Assert.Equal((CryptoPaymentStatus.SettlementSent, Required - 1), (payment.Status, payment.SettlementConfirmations));

        payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, Required, Required, Later);
        Assert.Equal((CryptoPaymentStatus.Completed, Required), (payment.Status, payment.SettlementConfirmations));
    }

    [Fact]
    public void ASettlementConfirmation_ForAnotherTransactionOrTheWrongState_IsRefused()
    {
        var payment = CryptoFixtures.SettlementSent();

        Assert.Equal("TRANSACTION_MISMATCH", Assert.Throws<GatewayRuleException>(() => payment.RecordSettlementConfirmations("0xother", Required, Required, Later)).Code);

        var notSent = CryptoFixtures.ReadyToSettle();
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => notSent.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, Required, Required, Later)).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, -1, Required, Later));
        Assert.Throws<ArgumentOutOfRangeException>(() => payment.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, 1, 0, Later));
    }

    // ---- refunds ----

    [Fact]
    public void ARefund_ReturnsTheDepositToThePayingWallet_LessOnlyTheFeeKeptForTheNetwork()
    {
        var payment = CryptoFixtures.RefundPending();
        var refund = CryptoFixtures.Refund(payment);

        payment.RecordRefund(refund, Later);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
        Assert.Equal(refund, payment.Refund);
        Assert.Equal(payment.Deposit!.Amount, refund.Amount.Add(refund.FeeKept));
        Assert.Equal("CRYPTO_REFUNDED", payment.Events[^1].Reason);
    }

    [Fact]
    public void ARefundWithNoFeeKept_ReturnsTheWholeDeposit()
    {
        var payment = CryptoFixtures.RefundPending();

        payment.RecordRefund(CryptoFixtures.Refund(payment, feeKept: 0m), Later);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
    }

    [Fact]
    public void ARefund_ThatIsNotExactlyTheDepositLessTheFee_IsRefused()
    {
        var payment = CryptoFixtures.RefundPending();
        var good = CryptoFixtures.Refund(payment);
        var one = new Money(0.000001m, Fixtures.Usdc);

        var tooMuch = good with { Amount = good.Amount.Add(one) };
        var tooLittle = good with { Amount = good.Amount.Subtract(one) };
        var wrongWallet = good with { ToAddress = "0x9999999999999999999999999999999999999999" };
        var wrongAsset = good with { Amount = new Money(good.Amount.Amount, CryptoFixtures.Usdt), FeeKept = new Money(good.FeeKept.Amount, CryptoFixtures.Usdt) };
        var wrongAmountAsset = good with { Amount = new Money(good.Amount.Amount, CryptoFixtures.Usdt) };
        var wrongFeeAsset = good with { FeeKept = new Money(good.FeeKept.Amount, CryptoFixtures.Usdt) };
        var nothing = good with { Amount = Money.Zero(Fixtures.Usdc), FeeKept = payment.Deposit!.Amount };
        var negativeFee = good with { Amount = good.Amount.Add(good.FeeKept).Add(one), FeeKept = one.Negate() };

        foreach (var refund in new[] { tooMuch, tooLittle, wrongWallet, wrongAsset, wrongAmountAsset, wrongFeeAsset, nothing, negativeFee })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordRefund(refund, Later));
            Assert.Equal("REFUND_MISMATCH", refusal.Code);
        }

        Assert.Equal(CryptoPaymentStatus.RefundPending, payment.Status);
        Assert.Null(payment.Refund);
    }

    [Fact]
    public void ARefund_ForAnotherPayment_OrBeforeItIsDue_IsRefused()
    {
        var payment = CryptoFixtures.RefundPending();
        var other = CryptoFixtures.RefundPending();
        var received = CryptoFixtures.Received();

        Assert.Equal("PAYMENT_MISMATCH", Assert.Throws<GatewayRuleException>(() => payment.RecordRefund(CryptoFixtures.Refund(other), Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => received.RecordRefund(CryptoFixtures.Refund(received), Later)).Code);
    }

    // ---- the transition table ----

    [Fact]
    public void OnlyTheListedTransitionsAreAllowed()
    {
        var allowed = new HashSet<(CryptoPaymentStatus, CryptoPaymentStatus)>
        {
            (CryptoPaymentStatus.AwaitingDeposit, CryptoPaymentStatus.Confirming),
            (CryptoPaymentStatus.AwaitingDeposit, CryptoPaymentStatus.Expired),
            (CryptoPaymentStatus.Confirming, CryptoPaymentStatus.Received),
            (CryptoPaymentStatus.Confirming, CryptoPaymentStatus.RefundPending),
            (CryptoPaymentStatus.Expired, CryptoPaymentStatus.Confirming),
            (CryptoPaymentStatus.Received, CryptoPaymentStatus.ReadyToSettle),
            (CryptoPaymentStatus.Received, CryptoPaymentStatus.ComplianceReview),
            (CryptoPaymentStatus.Received, CryptoPaymentStatus.ComplianceRejected),
            (CryptoPaymentStatus.ComplianceReview, CryptoPaymentStatus.ReadyToSettle),
            (CryptoPaymentStatus.ComplianceReview, CryptoPaymentStatus.ComplianceRejected),
            (CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.SettlementSent),
            (CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.Completed), // a settlement taken whole for what the merchant owed
            (CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.Failed),
            (CryptoPaymentStatus.SettlementSent, CryptoPaymentStatus.Completed),
            (CryptoPaymentStatus.SettlementSent, CryptoPaymentStatus.Failed),
            (CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.Sold),
            (CryptoPaymentStatus.Sold, CryptoPaymentStatus.PayoutInitiated),
            (CryptoPaymentStatus.Sold, CryptoPaymentStatus.Failed),
            (CryptoPaymentStatus.PayoutInitiated, CryptoPaymentStatus.Completed),
            (CryptoPaymentStatus.PayoutInitiated, CryptoPaymentStatus.PayoutFailed),
            (CryptoPaymentStatus.PayoutFailed, CryptoPaymentStatus.PayoutInitiated),
            (CryptoPaymentStatus.PayoutFailed, CryptoPaymentStatus.Failed),
            (CryptoPaymentStatus.ComplianceRejected, CryptoPaymentStatus.Frozen),
            (CryptoPaymentStatus.Frozen, CryptoPaymentStatus.RefundPending),
            (CryptoPaymentStatus.RefundPending, CryptoPaymentStatus.Refunded),
        };

        foreach (var from in Enum.GetValues<CryptoPaymentStatus>())
        {
            foreach (var to in Enum.GetValues<CryptoPaymentStatus>())
            {
                Assert.Equal(allowed.Contains((from, to)), CryptoPaymentOrder.IsAllowedTransition(from, to));
            }
        }
    }

    [Fact]
    public void FinishedPayments_CannotMoveAgain()
    {
        var completed = CryptoFixtures.SettlementSent();
        completed.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, Required, Required, Later);

        var refunded = CryptoFixtures.RefundPending();
        refunded.RecordRefund(CryptoFixtures.Refund(refunded), Later);

        var failed = CryptoFixtures.ReadyToSettle();
        failed.MarkFailed("SETTLEMENT_REFUSED", Later);

        foreach (var payment in new[] { completed, refunded, failed })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => payment.MarkFailed("TOO_LATE", Later));
            Assert.Equal("INVALID_PAYMENT_TRANSITION", refusal.Code);
        }
    }

    [Fact]
    public void APayment_CanFailWhileSettling_WithTheReasonKept()
    {
        var ready = CryptoFixtures.ReadyToSettle();
        var sent = CryptoFixtures.SettlementSent();

        ready.MarkFailed("CUSTODY_REFUSED", Later);
        sent.MarkFailed("TRANSFER_DROPPED", Later);

        Assert.Equal((CryptoPaymentStatus.Failed, "CUSTODY_REFUSED"), (ready.Status, ready.Events[^1].Reason));
        Assert.Equal((CryptoPaymentStatus.Failed, "TRANSFER_DROPPED"), (sent.Status, sent.Events[^1].Reason));
        Assert.Throws<ArgumentException>(() => CryptoFixtures.ReadyToSettle().MarkFailed(" ", Later));
    }

    [Fact]
    public void APaymentThatIsNotSettling_CannotBeMarkedFailed()
    {
        Assert.Equal("INVALID_PAYMENT_TRANSITION", Assert.Throws<GatewayRuleException>(() => CryptoFixtures.Payment().MarkFailed("NO", Later)).Code);
        Assert.Equal("INVALID_PAYMENT_TRANSITION", Assert.Throws<GatewayRuleException>(() => CryptoFixtures.Received().MarkFailed("NO", Later)).Code);
    }
}
