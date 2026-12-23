using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Tests;

/// <summary>A payment whose merchant is paid in rupees: the stablecoin is sold, the payout is sent, retried when it fails, and confirmed.</summary>
public sealed class RupeeSettlementOrderTests
{
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(10);

    // ---- the whole journey ----

    [Fact]
    public void ARupeePayment_IsSoldThenPaidOutThenCompleted_EveryStepRecorded()
    {
        var payment = CryptoFixtures.RupeeReadyToSell();
        var sale = CryptoFixtures.Sale(payment);
        var payout = CryptoFixtures.Payout(payment);

        payment.RecordSale(sale, Later);
        payment.RecordPayoutInitiated(payout, Later.AddMinutes(1));
        payment.RecordPayoutCompleted(payout.Reference, Later.AddMinutes(2));

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "CRYPTO_SOLD", "PAYOUT_INITIATED", "PAYOUT_COMPLETED"],
            payment.Events.Select(step => step.Reason));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], payment.Events.Select(step => step.Sequence));
        Assert.Equal(sale, payment.Sale);
        Assert.Equal(payout with { CompletedAt = Later.AddMinutes(2) }, payment.Payout);
        Assert.Equal(1, payment.PayoutAttempts);
        Assert.Equal(Later.AddMinutes(2), payment.UpdatedAt);
    }

    [Fact]
    public void ARupeePayment_KnowsWhereTheMerchantIsPaid_AndHasNoWallet()
    {
        var payment = CryptoFixtures.RupeePayment();

        Assert.Equal(CryptoFixtures.Destination, payment.PayoutDestinationId);
        Assert.Equal(string.Empty, payment.MerchantAddress);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        Assert.Null(payment.Sale);
        Assert.Null(payment.Payout);
        Assert.Equal(0, payment.PayoutAttempts);
    }

    [Fact]
    public void WhereTheMerchantIsPaid_FollowsFromHow_NeverBothAndNeverNeither()
    {
        var rupees = CryptoFixtures.RupeeQuote();
        var stablecoin = CryptoFixtures.Quote();
        var destination = CryptoFixtures.Destination;

        Assert.Throws<ArgumentException>(() => Create(rupees, string.Empty, null));                       // rupees need a destination
        Assert.Throws<ArgumentException>(() => Create(rupees, string.Empty, Guid.Empty));
        Assert.Throws<ArgumentException>(() => Create(rupees, Fixtures.Address, destination));            // and have no wallet
        Assert.Throws<ArgumentException>(() => Create(stablecoin, Fixtures.Address, destination));        // a stablecoin has a wallet, no destination
        Assert.Throws<ArgumentException>(() => Create(stablecoin, string.Empty, null));
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, Create(rupees, string.Empty, destination).Status);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, Create(stablecoin, Fixtures.Address, null).Status);
    }

    // ---- the sale ----

    [Fact]
    public void TheSale_MustBeOfEverythingTheCustomerPaid_AndForRupees()
    {
        var payment = CryptoFixtures.RupeeReadyToSell();
        var good = CryptoFixtures.Sale(payment);
        var oneMicro = new Money(0.000001m, Fixtures.Usdc);
        var bad = new[]
        {
            good with { Sold = good.Sold.Subtract(oneMicro) },                  // not everything
            good with { Sold = good.Sold.Add(oneMicro) },                       // more than was paid
            good with { Proceeds = new Money(9_994.60m, Fixtures.Usd) },        // not rupees
            good with { Proceeds = Money.Zero(Fixtures.Inr) },
            good with { Proceeds = new Money(-1m, Fixtures.Inr) },
            good with { Rate = 0m },
        };

        foreach (var sale in bad)
        {
            Assert.Equal("SALE_MISMATCH", Assert.Throws<GatewayRuleException>(() => payment.RecordSale(sale, Later)).Code);
        }

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, null), (payment.Status, payment.Sale));
        Assert.Throws<ArgumentException>(() => payment.RecordSale(good with { Provider = " " }, Later));
        Assert.Throws<ArgumentException>(() => payment.RecordSale(good with { ExecutionId = " " }, Later));
    }

    [Fact]
    public void ASale_ForAnotherPayment_OutOfOrder_OrForAStablecoinPayment_IsRefused()
    {
        var payment = CryptoFixtures.RupeeReadyToSell();
        var other = CryptoFixtures.RupeeReadyToSell();
        var awaiting = CryptoFixtures.RupeePayment();
        var stablecoin = CryptoFixtures.ReadyToSettle();
        var sold = CryptoFixtures.Sold();

        Assert.Equal("PAYMENT_MISMATCH", Assert.Throws<GatewayRuleException>(() => payment.RecordSale(CryptoFixtures.Sale(other), Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => awaiting.RecordSale(CryptoFixtures.Sale(awaiting), Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => sold.RecordSale(CryptoFixtures.Sale(sold), Later)).Code);
        Assert.Throws<InvalidOperationException>(() => stablecoin.RecordSale(CryptoFixtures.Sale(stablecoin), Later));
    }

    [Fact]
    public void WhatTheMerchantIsOwed_DoesNotDependOnThePriceTheExchangeGave()
    {
        var low = CryptoFixtures.RupeeReadyToSell();
        var high = CryptoFixtures.RupeeReadyToSell();

        low.RecordSale(CryptoFixtures.Sale(low, rate: 80m), Later);
        high.RecordSale(CryptoFixtures.Sale(high, rate: 90m), Later);

        Assert.NotEqual(low.Sale!.Proceeds, high.Sale!.Proceeds);
        Assert.Equal(CryptoFixtures.RupeeTermsOf(low).Amount, CryptoFixtures.RupeeTermsOf(high).Amount);
        low.RecordPayoutInitiated(CryptoFixtures.Payout(low), Later);           // the payout the quote promised is accepted for both
        high.RecordPayoutInitiated(CryptoFixtures.Payout(high), Later);
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, low.Status);
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, high.Status);
    }

    // ---- the payout ----

    [Fact]
    public void ThePayout_MustBeExactlyWhatTheMerchantIsOwed_OverTheNetworkTheQuoteChose()
    {
        var payment = CryptoFixtures.Sold();
        var good = CryptoFixtures.Payout(payment);
        var onePaisa = new Money(0.01m, Fixtures.Inr);
        var bad = new[]
        {
            good with { Amount = good.Amount.Subtract(onePaisa) },
            good with { Amount = good.Amount.Add(onePaisa) },
            good with { Amount = new Money(good.Amount.Amount, Fixtures.Usd) },        // not rupees
            good with { Rail = PayoutRail.Neft },
            good with { NetworkFeePaid = new Money(-0.01m, Fixtures.Inr) },
            good with { NetworkFeePaid = new Money(0.0004m, Fixtures.Ether) },         // not rupees
        };

        foreach (var payout in bad)
        {
            Assert.Equal("PAYOUT_MISMATCH", Assert.Throws<GatewayRuleException>(() => payment.RecordPayoutInitiated(payout, Later)).Code);
        }

        Assert.Equal((CryptoPaymentStatus.Sold, null), (payment.Status, payment.Payout));
        Assert.Throws<ArgumentException>(() => payment.RecordPayoutInitiated(good with { Provider = " " }, Later));
        Assert.Throws<ArgumentException>(() => payment.RecordPayoutInitiated(good with { Reference = " " }, Later));
        Assert.Throws<ArgumentException>(() => payment.RecordPayoutInitiated(good with { DestinationLabel = " " }, Later));
    }

    [Fact]
    public void ThePayoutNetworksOwnChargeIsKept_WhateverItWas()
    {
        var payment = CryptoFixtures.Sold();

        payment.RecordPayoutInitiated(CryptoFixtures.Payout(payment, networkFee: 3.5m), Later);

        Assert.Equal("3.50", payment.Payout!.NetworkFeePaid.ToFixedString());
        Assert.Equal(CryptoFixtures.RupeeTermsOf(payment).Amount, payment.Payout.Amount);      // the merchant still gets the whole amount
    }

    [Fact]
    public void APayout_ForAnotherPayment_OrBeforeTheSale_IsRefused()
    {
        var sold = CryptoFixtures.Sold();
        var other = CryptoFixtures.Sold();
        var readyToSell = CryptoFixtures.RupeeReadyToSell();

        Assert.Equal("PAYMENT_MISMATCH", Assert.Throws<GatewayRuleException>(() => sold.RecordPayoutInitiated(CryptoFixtures.Payout(other), Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => readyToSell.RecordPayoutInitiated(CryptoFixtures.Payout(readyToSell), Later)).Code);
    }

    [Fact]
    public void AFailedPayout_IsTriedAgain_UntilTheNetworkConfirmsIt()
    {
        var payment = CryptoFixtures.PayoutInitiated();

        payment.RecordPayoutFailed("PAYOUT_NETWORK_UNAVAILABLE", Later);
        Assert.Equal(CryptoPaymentStatus.PayoutFailed, payment.Status);
        payment.RecordPayoutInitiated(CryptoFixtures.Payout(payment, reference: "UTR0002"), Later.AddMinutes(1));
        payment.RecordPayoutFailed("PAYOUT_DESTINATION_REJECTED", Later.AddMinutes(2));
        payment.RecordPayoutInitiated(CryptoFixtures.Payout(payment, reference: "UTR0003"), Later.AddMinutes(3));
        payment.RecordPayoutCompleted("UTR0003", Later.AddMinutes(4));

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal(3, payment.PayoutAttempts);
        Assert.Equal(
            ["CRYPTO_SOLD", "PAYOUT_INITIATED", "PAYOUT_NETWORK_UNAVAILABLE", "PAYOUT_RETRIED", "PAYOUT_DESTINATION_REJECTED", "PAYOUT_RETRIED", "PAYOUT_COMPLETED"],
            payment.Events.Skip(4).Select(step => step.Reason));
        Assert.Equal("UTR0003", payment.Payout!.Reference);
        Assert.Equal(Later.AddMinutes(4), payment.Payout.CompletedAt);
    }

    [Fact]
    public void ARetriedPayout_StartsUnconfirmed_EvenIfTheFailedOneHadBeenConfirmed()
    {
        var payment = CryptoFixtures.PayoutInitiated();
        payment.RecordPayoutFailed("PAYOUT_FAILED", Later);

        payment.RecordPayoutInitiated(CryptoFixtures.Payout(payment, reference: "UTR0002") with { CompletedAt = Later }, Later.AddMinutes(1));

        Assert.Null(payment.Payout!.CompletedAt);
    }

    [Fact]
    public void AConfirmation_IsForThePayoutThatWasSent_AndOnlyWhileItIsUnconfirmed()
    {
        var sent = CryptoFixtures.PayoutInitiated();
        var sold = CryptoFixtures.Sold();
        var done = CryptoFixtures.PayoutInitiated();
        done.RecordPayoutCompleted("UTR0001", Later);

        Assert.Equal("PAYOUT_MISMATCH", Assert.Throws<GatewayRuleException>(() => sent.RecordPayoutCompleted("UTR9999", Later)).Code);
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, null), (sent.Status, sent.Payout!.CompletedAt));
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => sold.RecordPayoutCompleted("UTR0001", Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => done.RecordPayoutCompleted("UTR0001", Later)).Code);
    }

    [Fact]
    public void EveryPayoutSent_IsKeptInOrder_TheFailedOnesUnconfirmed_AndOnlyTheLatestConfirmed()
    {
        var payment = CryptoFixtures.Sold();
        var first = CryptoFixtures.Payout(payment, "UTR0001");
        var second = CryptoFixtures.Payout(payment, "UTR0002") with { InitiatedAt = Later.AddMinutes(1) };

        payment.RecordPayoutInitiated(first, Later);
        payment.RecordPayoutFailed("PAYOUT_NETWORK_UNAVAILABLE", Later);
        payment.RecordPayoutInitiated(second with { CompletedAt = Later }, Later.AddMinutes(1));      // a completion sent along is ignored
        Assert.Equal([first, second], payment.Payouts);
        payment.RecordPayoutCompleted("UTR0002", Later.AddMinutes(3));

        Assert.Equal([first, second with { CompletedAt = Later.AddMinutes(3) }], payment.Payouts);
        Assert.Equal(payment.Payouts[^1], payment.Payout);
        Assert.Equal(2, payment.PayoutAttempts);
        Assert.Empty(CryptoFixtures.Sold().Payouts);
        Assert.Null(CryptoFixtures.Sold().Payout);
    }

    [Fact]
    public void TheTimeTheNetworkGives_IsKeptWithThePayout_WhileTheStepIsRecordedNow()
    {
        var payment = CryptoFixtures.PayoutInitiated();                          // sent at Start + 5 minutes

        payment.RecordPayoutCompleted("UTR0001", Later, completedAt: Fixtures.Start.AddMinutes(6));

        Assert.Equal(Fixtures.Start.AddMinutes(6), payment.Payout!.CompletedAt);
        Assert.Equal((Later, Later), (payment.Events[^1].OccurredAt, payment.UpdatedAt));
    }

    [Theory]
    [InlineData(5, 5)]           // the moment it was sent
    [InlineData(10, 10)]         // the moment it is recorded
    [InlineData(11, 10)]         // the network's clock is ahead: never later than now
    [InlineData(600, 10)]
    public void TheNetworksTime_IsNeverBeforeTheSendingNorAfterNow(int completedMinutes, int recordedMinutes)
    {
        var payment = CryptoFixtures.PayoutInitiated();

        payment.RecordPayoutCompleted("UTR0001", Later, completedAt: Fixtures.Start.AddMinutes(completedMinutes));

        Assert.Equal(Fixtures.Start.AddMinutes(recordedMinutes), payment.Payout!.CompletedAt);
    }

    [Fact]
    public void APayoutThatWentThroughBeforeItWasSent_IsRefused()
    {
        var payment = CryptoFixtures.PayoutInitiated();

        var refusal = Assert.Throws<GatewayRuleException>(() => payment.RecordPayoutCompleted("UTR0001", Later, completedAt: Fixtures.Start.AddMinutes(5).AddTicks(-1)));

        Assert.Equal("PAYOUT_MISMATCH", refusal.Code);
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, null), (payment.Status, payment.Payout!.CompletedAt));
    }

    [Fact]
    public void AFailedPayout_NeedsAReason_AndOnlyAppliesToAPayoutOnItsWay()
    {
        var sent = CryptoFixtures.PayoutInitiated();
        var sold = CryptoFixtures.Sold();

        Assert.Throws<ArgumentException>(() => sent.RecordPayoutFailed(" ", Later));
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => sold.RecordPayoutFailed("PAYOUT_FAILED", Later)).Code);
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, sent.Status);
    }

    [Fact]
    public void APayment_IsGivenUpOnOnlyWhenNoPayoutIsOnItsWay()
    {
        var sold = CryptoFixtures.Sold();
        var failed = CryptoFixtures.PayoutInitiated();
        failed.RecordPayoutFailed("PAYOUT_FAILED", Later);
        var onItsWay = CryptoFixtures.PayoutInitiated();

        sold.MarkFailed("DESTINATION_CLOSED", Later);
        failed.MarkFailed("GAVE_UP_AFTER_RETRIES", Later);

        Assert.Equal((CryptoPaymentStatus.Failed, "DESTINATION_CLOSED"), (sold.Status, sold.Events[^1].Reason));
        Assert.Equal((CryptoPaymentStatus.Failed, "GAVE_UP_AFTER_RETRIES"), (failed.Status, failed.Events[^1].Reason));
        Assert.Equal("INVALID_PAYMENT_TRANSITION", Assert.Throws<GatewayRuleException>(() => onItsWay.MarkFailed("TOO_SOON", Later)).Code);
    }

    [Fact]
    public void ACompletedRupeePayment_CannotMoveAgain()
    {
        var completed = CryptoFixtures.PayoutInitiated();
        completed.RecordPayoutCompleted("UTR0001", Later);

        Assert.Equal("INVALID_PAYMENT_TRANSITION", Assert.Throws<GatewayRuleException>(() => completed.MarkFailed("TOO_LATE", Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(() => completed.RecordPayoutFailed("PAYOUT_FAILED", Later)).Code);
    }

    // ---- a payout the network had already taken, for another account ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APayoutFoundOnItsWayToAnotherAccount_IsRecordedLikeAnyOther_AndThePaymentGoesOnWithThatAccount(bool failed)
    {
        var payment = failed ? Failed() : CryptoFixtures.Sold();
        var account = OtherAccount();
        var payout = CryptoFixtures.Payout(payment, "UTR0002") with { DestinationLabel = account.Display };

        payment.RecordPayoutFound(payout, account, Later.AddMinutes(1));

        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, payout, account.DestinationId), (payment.Status, payment.Payout, payment.PayoutDestinationId));
        Assert.Equal((failed ? "PAYOUT_RETRIED" : "PAYOUT_INITIATED", Later.AddMinutes(1)), (payment.Events[^1].Reason, payment.UpdatedAt));
        Assert.Equal(failed ? 2 : 1, payment.PayoutAttempts);
        Assert.Empty(payment.ReviewActions);
    }

    [Fact]
    public void APayoutFoundOnItsWayToAWithdrawnAccount_IsRecordedForIt_ButThePaymentKeepsItsOwn()
    {
        var payment = Failed();
        var withdrawn = OtherAccount(withdrawn: true);
        var payout = CryptoFixtures.Payout(payment, "UTR0002") with { DestinationLabel = withdrawn.Display };

        payment.RecordPayoutFound(payout, withdrawn, Later.AddMinutes(1));

        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, payout, CryptoFixtures.Destination), (payment.Status, payment.Payout, payment.PayoutDestinationId));
    }

    [Fact]
    public void APayoutThatCannotBeRecorded_DoesNotMoveThePaymentToItsAccountEither()
    {
        var onItsWay = CryptoFixtures.PayoutInitiated();
        var sold = CryptoFixtures.Sold();

        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(
            () => onItsWay.RecordPayoutFound(CryptoFixtures.Payout(onItsWay, "UTR0002"), OtherAccount(), Later)).Code);
        Assert.Equal("PAYOUT_MISMATCH", Assert.Throws<GatewayRuleException>(
            () => sold.RecordPayoutFound(CryptoFixtures.Payout(sold) with { Amount = new Money(1m, Fixtures.Inr) }, OtherAccount(), Later)).Code);
        Assert.Throws<ArgumentNullException>(() => sold.RecordPayoutFound(CryptoFixtures.Payout(sold), null!, Later));

        Assert.Equal((CryptoFixtures.Destination, 1), (onItsWay.PayoutDestinationId, onItsWay.PayoutAttempts));
        Assert.Equal((CryptoFixtures.Destination, 0, CryptoPaymentStatus.Sold), (sold.PayoutDestinationId, sold.PayoutAttempts, sold.Status));
    }

    /// <summary>Another bank account of the merchant, approved, or withdrawn since.</summary>
    private static PayoutDestination OtherAccount(bool withdrawn = false)
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var account = payouts.Register(
            OtherDestination,
            new BeneficiaryCheck("test-partner", "bnf_2", PayoutDestinationKind.BankAccount, "Test Bank XXXX0002", "Acme Foods", DestinationRisk.Low),
            "Acme Foods",
            label: null,
            Fixtures.ClientId,
            Fixtures.Start,
            TimeSpan.Zero,
            out _);
        if (withdrawn)
        {
            payouts.Disable(account.DestinationId, Fixtures.ClientId, null, Later);
        }

        return account;
    }

    // ---- a person's decisions on a payout that waits ----

    private static readonly Guid OtherDestination = Guid.Parse("00000000-0000-0000-0000-0000000000d2");

    [Fact]
    public void AFailedPayout_CanBeSentAgainByAPerson_WhoIsRecordedWithTheirReason()
    {
        var payment = Failed();

        payment.ReviewPayout(ReviewActionKind.RetryPayout, "officer", "The merchant mended its account.", null, Later.AddMinutes(1));

        var action = Assert.Single(payment.ReviewActions);
        Assert.Equal((1, ReviewActionKind.RetryPayout, "officer", "The merchant mended its account.", (string?)null, Later.AddMinutes(1)),
            (action.Sequence, action.Kind, action.Reviewer, action.Reason, action.ReportReference, action.OccurredAt));
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, CryptoFixtures.Destination, Later.AddMinutes(1)), (payment.Status, payment.PayoutDestinationId, payment.UpdatedAt));
        payment.RecordPayoutInitiated(CryptoFixtures.Payout(payment, "UTR0002"), Later.AddMinutes(1));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, "PAYOUT_RETRIED", 2), (payment.Status, payment.Events[^1].Reason, payment.PayoutAttempts));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APayout_CanBeSentToAnotherDestination_AfterAFailureOrWhileTheSoldPaymentWaits(bool failed)
    {
        var payment = failed ? Failed() : CryptoFixtures.Sold();

        payment.ReviewPayout(ReviewActionKind.RedirectPayout, "officer", "The account was closed.", OtherDestination, Later.AddMinutes(1));

        Assert.Equal(OtherDestination, payment.PayoutDestinationId);
        Assert.Equal((ReviewActionKind.RedirectPayout, "officer"), (payment.ReviewActions[^1].Kind, payment.ReviewActions[^1].Reviewer));
        Assert.Equal(failed ? CryptoPaymentStatus.PayoutFailed : CryptoPaymentStatus.Sold, payment.Status);
    }

    [Fact]
    public void APayoutIsSentAgainOnlyAfterAFailure_AndToTheSameDestination()
    {
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(
            () => CryptoFixtures.Sold().ReviewPayout(ReviewActionKind.RetryPayout, "officer", "Again.", null, Later)).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(
            () => CryptoFixtures.PayoutInitiated().ReviewPayout(ReviewActionKind.RetryPayout, "officer", "Again.", null, Later)).Code);
        Assert.Throws<ArgumentException>(() => Failed().ReviewPayout(ReviewActionKind.RetryPayout, "officer", "Again.", OtherDestination, Later));
    }

    [Fact]
    public void APayoutIsSentElsewhereOnlyWhileItWaits_AndOnlyToAnotherDestination()
    {
        foreach (var notWaiting in new[] { CryptoFixtures.PayoutInitiated(), CryptoFixtures.RupeeReadyToSell(), Completed() })
        {
            Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(
                () => notWaiting.ReviewPayout(ReviewActionKind.RedirectPayout, "officer", "Elsewhere.", OtherDestination, Later)).Code);
            Assert.Equal(CryptoFixtures.Destination, notWaiting.PayoutDestinationId);
        }

        Assert.Equal("SAME_PAYOUT_DESTINATION", Assert.Throws<GatewayRuleException>(
            () => Failed().ReviewPayout(ReviewActionKind.RedirectPayout, "officer", "Elsewhere.", CryptoFixtures.Destination, Later)).Code);
        Assert.Throws<ArgumentException>(() => Failed().ReviewPayout(ReviewActionKind.RedirectPayout, "officer", "Elsewhere.", null, Later));
        Assert.Throws<ArgumentException>(() => Failed().ReviewPayout(ReviewActionKind.RedirectPayout, "officer", "Elsewhere.", Guid.Empty, Later));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void APayoutDecision_NeedsAReasonAndAReviewer(string blank)
    {
        Assert.Equal("REASON_REQUIRED", Assert.Throws<GatewayRuleException>(
            () => Failed().ReviewPayout(ReviewActionKind.RetryPayout, "officer", blank, null, Later)).Code);
        Assert.Equal("REASON_REQUIRED", Assert.Throws<GatewayRuleException>(
            () => Failed().ReviewPayout(ReviewActionKind.RetryPayout, "officer", new string('x', 2001), null, Later)).Code);
        Assert.Throws<ArgumentException>(() => Failed().ReviewPayout(ReviewActionKind.RetryPayout, blank, "Again.", null, Later));
        var fine = Failed();
        fine.ReviewPayout(ReviewActionKind.RetryPayout, "officer", new string('x', 2000), null, Later);
        Assert.Single(fine.ReviewActions);
    }

    [Fact]
    public void OnlyAPaymentPaidOutInRupees_HasAPayoutToDecideOn_AndOnlyPayoutDecisionsAreMadeThisWay()
    {
        Assert.Equal("PAYMENT_STATE_CONFLICT", Assert.Throws<GatewayRuleException>(
            () => CryptoFixtures.ReadyToSettle().ReviewPayout(ReviewActionKind.RedirectPayout, "officer", "Elsewhere.", OtherDestination, Later)).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => Failed().ReviewPayout(ReviewActionKind.Approve, "officer", "Fine.", null, Later));
        Assert.Throws<ArgumentOutOfRangeException>(() => Failed().Review(ReviewActionKind.RetryPayout, "officer", "Again.", null, Later));
    }

    [Fact]
    public void CheckingADecision_ChangesNothing()
    {
        var payment = Failed();

        payment.EnsurePayoutReviewable(ReviewActionKind.RedirectPayout, "officer", "Elsewhere.", OtherDestination);

        Assert.Equal((CryptoFixtures.Destination, 0, Later), (payment.PayoutDestinationId, payment.ReviewActions.Count, payment.UpdatedAt));
    }

    private static CryptoPaymentOrder Failed()
    {
        var payment = CryptoFixtures.PayoutInitiated();
        payment.RecordPayoutFailed("PAYOUT_DESTINATION_REJECTED", Later);
        return payment;
    }

    private static CryptoPaymentOrder Completed()
    {
        var payment = CryptoFixtures.PayoutInitiated();
        payment.RecordPayoutCompleted("UTR0001", Later);
        return payment;
    }

    // ---- the two kinds of settlement stay apart ----

    [Fact]
    public void ARupeePayment_IsNotSettledByTransferringStablecoin()
    {
        var payment = CryptoFixtures.RupeeReadyToSell();
        var transfer = new CryptoTransfer(
            "test-custody", "0xsettle0001", payment.PaymentId, new Money(100m, Fixtures.Usdc), Fixtures.Address, new Money(0.0004m, Fixtures.Ether), Later);

        Assert.Throws<InvalidOperationException>(() => payment.RecordSettlementTransfer(transfer, Later));
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
    }

    private static CryptoPaymentOrder Create(CryptoPaymentQuote quote, string merchantAddress, Guid? destination) =>
        CryptoPaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", quote, merchantAddress, Fixtures.Start, destination);
}
