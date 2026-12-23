using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>A person's decisions on payments in crypto, through the real services and the simulated network.</summary>
public sealed partial class CryptoPaymentServiceTests
{
    private CryptoPaymentReviewService Reviews => _services.GetRequiredService<CryptoPaymentReviewService>();

    // ---- what a person is asked to look at ----

    [Fact]
    public async Task TheQueue_ListsHeldAndRejectedPayments_LongestWaitingFirst_AndFlagsThoseOverTheTimeLimit()
    {
        var rejected = await HeldAsync(SandboxWalletScreening.BlockedAddress, heldAfter: TimeSpan.FromMinutes(20));   // rejected by the screening 20 minutes after it was created
        _time.Advance(TimeSpan.FromHours(9) + TimeSpan.FromMinutes(40));
        var held = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        await PayInFullAsync(10_000m);                                              // completed: nothing for a person
        await CreateAsync(10_000m);                                                 // still waiting for a transfer: nothing for a person
        _time.Advance(TimeSpan.FromHours(16));                                      // the first has waited 25 hours 40 minutes since it was held, the second 16; the limit is 24

        var queue = await Reviews.GetQueueAsync(None);

        Assert.Equal([rejected.PaymentId, held.PaymentId], queue.Select(item => item.Payment.PaymentId));
        Assert.Equal([true, false], queue.Select(item => item.Overdue));
        Assert.Equal([new TimeSpan(25, 40, 0), TimeSpan.FromHours(16)], queue.Select(item => item.Waiting));
        Assert.Equal([Fixtures.Start.AddMinutes(20), Fixtures.Start.AddHours(10)], queue.Select(item => item.HeldSince));      // from when it was held, not from when it was created
    }

    [Fact]
    public async Task APaymentIsOverdue_OnlyOnceItHasWaitedLongerThanTheLimit()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);

        _time.Advance(TimeSpan.FromHours(24));
        var atTheLimit = Assert.Single(await Reviews.GetQueueAsync(None));
        _time.Advance(TimeSpan.FromSeconds(1));
        var past = Assert.Single(await Reviews.GetQueueAsync(None));

        Assert.Equal((payment.PaymentId, false), (atTheLimit.Payment.PaymentId, atTheLimit.Overdue));
        Assert.True(past.Overdue);
    }

    [Fact]
    public async Task APaymentThatMovedOnSinceTheListWasMade_IsLeftOut()
    {
        var held = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        var frozen = await HeldAsync(SandboxWalletScreening.BlockedAddress);
        await Reviews.ReviewAsync(frozen.PaymentId, ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-1", None);
        var completed = await PayInFullAsync(10_000m);
        var stale = new StaleList(Store, [held.PaymentId, frozen.PaymentId, completed.PaymentId]);
        var reviews = new CryptoPaymentReviewService(
            stale,
            _locks,
            Service,
            _services.GetRequiredService<FiatCryptoGateway.Application.Payouts.PayoutDestinationService>(),
            Microsoft.Extensions.Options.Options.Create(new FiatCryptoGateway.Application.Configuration.ComplianceOptions()),
            Microsoft.Extensions.Options.Options.Create(new RupeeSettlementOptions()),
            _time,
            NullLogger<CryptoPaymentReviewService>.Instance);

        var queue = await reviews.GetQueueAsync(None);
        var frozenNow = await reviews.GetFrozenAsync(None);

        Assert.Equal([held.PaymentId], queue.Select(item => item.Payment.PaymentId));           // the frozen and completed ones are no longer in review
        Assert.Equal([frozen.PaymentId], frozenNow.Select(item => item.Payment.PaymentId));     // and only the frozen one is frozen
    }

    [Fact]
    public async Task TheFrozenList_HoldsOnlyFrozenPayments_FrozenLongestAgoFirst_AndNeverFlagsOneOverdue()
    {
        var older = await HeldAsync(SandboxWalletScreening.BlockedAddress);
        var newer = await HeldAsync(SandboxWalletScreening.BlockedAddress);
        var notFrozen = await HeldAsync(SandboxWalletScreening.BlockedAddress);
        await Reviews.ReviewAsync(older.PaymentId, ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-1", None);
        _time.Advance(TimeSpan.FromHours(2));
        await Reviews.ReviewAsync(newer.PaymentId, ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-2", None);
        _time.Advance(TimeSpan.FromHours(30));                                      // far past the review time limit, which does not apply to frozen payments

        var frozen = await Reviews.GetFrozenAsync(None);
        var queue = await Reviews.GetQueueAsync(None);

        Assert.Equal([older.PaymentId, newer.PaymentId], frozen.Select(item => item.Payment.PaymentId));
        Assert.Equal([32d, 30d], frozen.Select(item => item.Waiting.TotalHours));
        Assert.All(frozen, item => Assert.False(item.Overdue));
        Assert.Equal([notFrozen.PaymentId], queue.Select(item => item.Payment.PaymentId)); // a frozen payment is no longer for review
    }

    [Fact]
    public async Task APaymentWhoseStateMovedOn_IsLeftOutOfTheQueue()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        Assert.Single(await Reviews.GetQueueAsync(None));

        await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "officer", "Checked.", null, None);

        Assert.Empty(await Reviews.GetQueueAsync(None));
        Assert.Empty(await Reviews.GetFrozenAsync(None));
    }

    // ---- a person's decisions ----

    [Fact]
    public async Task Approving_AHeldPayment_PaysTheMerchant_AndRecordsWhoDecidedAndWhy()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);

        var decided = await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "officer", "Checked the wallet's history.", null, None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, decided.Status);            // approved, and the merchant is paid in the same call
        Assert.Single(Chain.TransfersTo(Merchant, Usdc));
        var action = Assert.Single(decided.ReviewActions);
        Assert.Equal(
            (1, ReviewActionKind.Approve, "officer", "Checked the wallet's history.", (string?)null),
            (action.Sequence, action.Kind, action.Reviewer, action.Reason, action.ReportReference));
        Assert.Equal((ComplianceOutcome.Approved, "reviewer:officer"), (decided.Compliance!.Outcome, decided.Compliance.Screener));
        Assert.Equal(["REVIEWER_APPROVED"], decided.Compliance.Reasons);
        var entries = await Ledger.ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], entries.Select(entry => entry.Kind));
        AssertBalancedAndCustomerCleared(LedgerBalances.Compute(entries));
    }

    [Fact]
    public async Task Rejecting_Freezing_AndReleasing_SendsTheCryptoBackToThePayerLessTheNetworkFee()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);

        var rejected = await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Reject, "officer", "Linked to a scam.", null, None);
        Assert.Equal(CryptoPaymentStatus.ComplianceRejected, rejected.Status);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));

        var frozen = await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-2026-017", None);
        Assert.Equal((CryptoPaymentStatus.Frozen, "STR-2026-017"), (frozen.Status, frozen.ReportReference));
        Assert.Empty(Chain.TransfersTo(SandboxWalletScreening.HighRiskAddress, Usdc));  // nothing goes back while it is frozen

        var released = await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.ReleaseForRefund, "officer", "Release instructed in writing.", null, None);

        Assert.Equal(CryptoPaymentStatus.Refunded, released.Status);                  // the refund goes out in the same call
        var back = Assert.Single(Chain.TransfersTo(SandboxWalletScreening.HighRiskAddress, Usdc));
        Assert.Equal("116.500000", back.Amount.ToFixedString());                      // 118 less the 1.5 USDC network fee
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));
        Assert.Equal(
            [ReviewActionKind.Reject, ReviewActionKind.FreezeAndReport, ReviewActionKind.ReleaseForRefund],
            released.ReviewActions.Select(action => action.Kind));
        Assert.Equal([1, 2, 3], released.ReviewActions.Select(action => action.Sequence));
        Assert.Equal([null, "STR-2026-017", null], released.ReviewActions.Select(action => action.ReportReference));
        var entries = await Ledger.ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_REFUNDED"], entries.Select(entry => entry.Kind));
        AssertBalancedAndCustomerCleared(LedgerBalances.Compute(entries));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EveryDecisionNeedsAReason(string reason)
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);

        var code = await RefusedWithAsync(() => Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "officer", reason, null, None));

        Assert.Equal("REASON_REQUIRED", code);
        Assert.Equal(CryptoPaymentStatus.ComplianceReview, payment.Status);
        Assert.Empty(payment.ReviewActions);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task FreezingNeedsTheReferenceOfTheReportFiled(string? reference)
    {
        var payment = await HeldAsync(SandboxWalletScreening.BlockedAddress);

        var code = await RefusedWithAsync(() => Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.FreezeAndReport, "officer", "Reported.", reference, None));

        Assert.Equal("REPORT_REFERENCE_REQUIRED", code);
        Assert.Equal(CryptoPaymentStatus.ComplianceRejected, payment.Status);
        Assert.Empty(payment.ReviewActions);
    }

    [Fact]
    public async Task ADecisionThatDoesNotFitThePaymentsState_IsRefused_AndChangesNothing()
    {
        var held = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        var completed = await PayInFullAsync(10_000m);

        Assert.Equal("PAYMENT_STATE_CONFLICT", await RefusedWithAsync(() => Reviews.ReviewAsync(held.PaymentId, ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-1", None)));
        Assert.Equal("PAYMENT_STATE_CONFLICT", await RefusedWithAsync(() => Reviews.ReviewAsync(held.PaymentId, ReviewActionKind.ReleaseForRefund, "officer", "Release.", null, None)));
        Assert.Equal("PAYMENT_STATE_CONFLICT", await RefusedWithAsync(() => Reviews.ReviewAsync(completed.PaymentId, ReviewActionKind.Approve, "officer", "Checked.", null, None)));
        Assert.Equal("PAYMENT_STATE_CONFLICT", await RefusedWithAsync(() => Reviews.ReviewAsync(completed.PaymentId, ReviewActionKind.Reject, "officer", "No.", null, None)));

        Assert.Equal(CryptoPaymentStatus.ComplianceReview, held.Status);
        Assert.Empty(held.ReviewActions);
        Assert.Equal(CryptoPaymentStatus.Completed, completed.Status);
        Assert.Empty(completed.ReviewActions);
    }

    [Fact]
    public async Task ADecisionTakenTwice_IsRefusedTheSecondTime_AndPaysTheMerchantOnce()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "officer", "Checked.", null, None);

        var code = await RefusedWithAsync(() => Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "second-officer", "Checked too.", null, None));

        Assert.Equal("PAYMENT_STATE_CONFLICT", code);
        Assert.Single(Chain.TransfersTo(Merchant, Usdc));
        Assert.Single(payment.ReviewActions);
    }

    [Fact]
    public async Task AnUnknownPayment_IsNotFound()
    {
        var missing = Guid.NewGuid();

        var exception = await Assert.ThrowsAsync<ResourceNotFoundException>(() => Reviews.GetPaymentAsync(missing, None));
        var onReview = await Assert.ThrowsAsync<ResourceNotFoundException>(() => Reviews.ReviewAsync(missing, ReviewActionKind.Approve, "officer", "Checked.", null, None));

        Assert.Equal(("PAYMENT_NOT_FOUND", "PAYMENT_NOT_FOUND"), (exception.Code, onReview.Code));
    }

    [Fact]
    public async Task ADecision_IsTakenUnderThePaymentsLock_AndNeverWhileHoldingAnother()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        Assert.Equal(1, _locks.Acquisitions(payment.PaymentId));                       // the sweep's step that put it on hold

        await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "officer", "Checked.", null, None);

        Assert.Equal(3, _locks.Acquisitions(payment.PaymentId));                       // plus the decision, and the step that pays the merchant
        Assert.Empty(_locks.Nested);
    }

    [Fact]
    public async Task ThePaymentIsReadWithoutALock()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);

        var read = await Reviews.GetPaymentAsync(payment.PaymentId, None);

        Assert.Same(payment, read);
        Assert.Equal(1, _locks.Acquisitions(payment.PaymentId));
    }

    /// <summary>
    /// A payment from <paramref name="payer"/>, deposited <paramref name="heldAfter"/> after it was created and confirmed, and moved
    /// as far as it goes: held for a person, or rejected.
    /// </summary>
    private async Task<CryptoPaymentOrder> HeldAsync(string payer, TimeSpan? heldAfter = null)
    {
        var payment = await CreateAsync(10_000m);
        _time.Advance(heldAfter ?? TimeSpan.Zero);
        await SendDepositAsync(payment, from: payer);
        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Contains(payment.Status, new[] { CryptoPaymentStatus.ComplianceReview, CryptoPaymentStatus.ComplianceRejected });
        return payment;
    }

    private static async Task<string> RefusedWithAsync(Func<Task> action) => (await Assert.ThrowsAsync<GatewayRuleException>(action)).Code;
}

/// <summary>A store whose lists of payments by status are out of date: it names the payments it was told to, whatever they are now.</summary>
public sealed class StaleList(ICryptoPaymentStore inner, IReadOnlyList<Guid> ids) : ICryptoPaymentStore
{
    public Task AddAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) => inner.AddAsync(payment, cancellationToken);

    public Task<CryptoPaymentOrder?> FindAsync(Guid paymentId, CancellationToken cancellationToken) => inner.FindAsync(paymentId, cancellationToken);

    public Task SaveAsync(CryptoPaymentOrder payment, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
        inner.SaveAsync(payment, journalEntries, cancellationToken);

    public Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<CryptoPaymentStatus> statuses, CancellationToken cancellationToken) =>
        Task.FromResult(ids);

    public Task<IReadOnlyList<Guid>> ListActionableAsync(DateTimeOffset expiredSince, CancellationToken cancellationToken) =>
        inner.ListActionableAsync(expiredSince, cancellationToken);

    public Task<CustomerVolume> GetCustomerVolumeAsync(
        string clientId,
        string customerId,
        FiatCryptoGateway.Domain.Assets.AssetId pivotCurrency,
        DateTimeOffset daySince,
        DateTimeOffset monthSince,
        Guid excludeOrderId,
        CancellationToken cancellationToken) =>
        inner.GetCustomerVolumeAsync(clientId, customerId, pivotCurrency, daySince, monthSince, excludeOrderId, cancellationToken);
}
