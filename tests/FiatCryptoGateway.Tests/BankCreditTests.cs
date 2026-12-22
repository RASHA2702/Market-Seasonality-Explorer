using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// A bank credit is money the bank reported: kept once, decided once (it pays the payment waiting for it, or it is held and sent back for a
/// reason), and judged by fixed rules in a fixed order, with a book entry for the money that pays nothing.
/// </summary>
public sealed class BankCreditTests
{
    private const string Account = "1000000000000001";
    private static readonly DateTimeOffset ReceivedAt = Fixtures.Start.AddMinutes(5);
    private static readonly DateTimeOffset Now = Fixtures.Start.AddMinutes(6);

    [Fact]
    public void ACreditTheBankReported_IsKeptAsReceived_WithItsFirstStep()
    {
        var credit = NewCredit();

        Assert.Equal(BankCreditStatus.Received, credit.Status);
        Assert.Equal((Account, Inr(10_000m), TransferNetwork.Imps, "A Sender xxxx1234", ReceivedAt, Now, Now), (credit.AccountNumber, credit.Amount, credit.Network, credit.SenderLabel, credit.ReceivedAt, credit.CreatedAt, credit.UpdatedAt));
        Assert.Equal([(1, (BankCreditStatus?)null, BankCreditStatus.Received, Now, "CREDIT_RECEIVED")], Steps(credit));
        Assert.Null(credit.AttemptId);
        Assert.Null(credit.OrderId);
        Assert.Null(credit.ClientId);
        Assert.Null(credit.ReturnReason);
        Assert.Null(credit.ReturnReference);
        Assert.Null(credit.ReturnedAt);
        Assert.False(credit.WasHeld);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("bank_credit-1")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123")] // 64 characters
    public void TheBanksIdentifier_MayBeLettersDigitsHyphensAndUnderscores(string bankCreditId)
    {
        Assert.Equal(bankCreditId, BankCredit.Receive(Guid.NewGuid(), bankCreditId, Account, Inr(1m), TransferNetwork.Neft, null, ReceivedAt, Now).BankCreditId);
        Assert.True(BankCredit.IsValidBankCreditId(bankCreditId)); // the check the processor uses before it names a credit in a log is the same rule
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("bad id")]
    [InlineData("_starts-with-underscore")]
    [InlineData("-starts-with-hyphen")]
    [InlineData("01234567890123456789012345678901234567890123456789012345678901234")] // 65 characters
    public void ABankIdentifierOfAnotherShape_IsRefused(string bankCreditId)
    {
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), bankCreditId, Account, Inr(1m), TransferNetwork.Imps, null, ReceivedAt, Now));
        Assert.False(BankCredit.IsValidBankCreditId(bankCreditId));
    }

    [Fact]
    public void ABankIdentifierThatIsNotThere_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), null!, Account, Inr(1m), TransferNetwork.Imps, null, ReceivedAt, Now));
        Assert.False(BankCredit.IsValidBankCreditId(null));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("ACCT-0001")]
    [InlineData("12345678901234567890123456789012X")] // 33 characters
    [InlineData("")]
    public void AnAccountNumberOfAnotherShape_IsRefused(string account) =>
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", account, Inr(1m), TransferNetwork.Imps, null, ReceivedAt, Now));

    [Theory]
    [InlineData("abcd")]
    [InlineData("12345678901234567890123456789012")] // 32 characters
    public void AnAccountNumberOfFourToThirtyTwoLettersOrDigits_IsKept(string account) =>
        Assert.Equal(account, BankCredit.Receive(Guid.NewGuid(), "BANK-1", account, Inr(1m), TransferNetwork.Imps, null, ReceivedAt, Now).AccountNumber);

    [Fact]
    public void ACreditIsForAPositiveAmount_OverANetworkTheGatewayKnows_ForAnIdentifiedCredit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(0m), TransferNetwork.Imps, null, ReceivedAt, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(-1m), TransferNetwork.Imps, null, ReceivedAt, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), (TransferNetwork)99, null, ReceivedAt, Now));
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.Empty, "BANK-1", Account, Inr(1m), TransferNetwork.Imps, null, ReceivedAt, Now));
        Assert.Throws<ArgumentNullException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, null!, TransferNetwork.Imps, null, ReceivedAt, Now));
    }

    [Fact]
    public void ASender_IsAShortMaskedLabel_NeverAFullAccountNumber()
    {
        Assert.Null(BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, null, ReceivedAt, Now).SenderLabel);
        Assert.Equal(new string('x', 64), BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, new string('x', 64), ReceivedAt, Now).SenderLabel);
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, new string('x', 65), ReceivedAt, Now));
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, "", ReceivedAt, Now));
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, "  ", ReceivedAt, Now));
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, "A Sender 4111 1111 1111 1111", ReceivedAt, Now));
        Assert.Throws<ArgumentException>(() => BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, Inr(1m), TransferNetwork.Imps, "AC 123456789012345", ReceivedAt, Now));
    }

    [Fact]
    public void MoneyThatFits_IsMatchedToItsPayment_ThenAppliedWhenThePaymentIsTaken()
    {
        var credit = NewCredit();
        var payment = TransferAttempt();

        credit.Match(payment, Now.AddSeconds(1));
        Assert.Equal(BankCreditStatus.Matched, credit.Status);
        Assert.Equal((payment.AttemptId, payment.OrderId, payment.ClientId), (credit.AttemptId, credit.OrderId, credit.ClientId));
        Assert.Null(credit.ReturnReason);
        Assert.False(credit.WasHeld);

        credit.Apply(Now.AddSeconds(2));
        Assert.Equal(BankCreditStatus.Applied, credit.Status);
        Assert.Equal(Now.AddSeconds(2), credit.UpdatedAt);
        Assert.Equal(
            [
                (1, (BankCreditStatus?)null, BankCreditStatus.Received, Now, "CREDIT_RECEIVED"),
                (2, BankCreditStatus.Received, BankCreditStatus.Matched, Now.AddSeconds(1), "MATCHED_TO_PAYMENT"),
                (3, BankCreditStatus.Matched, BankCreditStatus.Applied, Now.AddSeconds(2), "APPLIED_TO_PAYMENT"),
            ],
            Steps(credit));
        Assert.Throws<InvalidOperationException>(() => credit.MarkReturned("RET-1", Now, Now));
        Assert.Throws<InvalidOperationException>(() => credit.Hold(BankCreditReturnReasons.AlreadyPaid, payment, Now));
    }

    [Fact]
    public void ACreditCannotPayAPaymentItWasNotSentTo_OrForAnotherAmount()
    {
        var credit = NewCredit();

        Assert.Throws<ArgumentException>(() => credit.Match(TransferAttempt(account: "1000000000000002"), Now)); // another account
        Assert.Throws<ArgumentException>(() => credit.Match(TransferAttempt(amount: 9_999.99m), Now)); // another amount
        Assert.Throws<ArgumentException>(() => credit.Match(TransferAttempt(amount: 10_000.01m), Now));
        Assert.Throws<ArgumentException>(() => credit.Match(UpiAttempt(Account), Now)); // not a bank transfer
        Assert.Throws<ArgumentNullException>(() => credit.Match(null!, Now));
        Assert.Equal(BankCreditStatus.Received, credit.Status); // refused, so nothing moved
        Assert.Null(credit.AttemptId);
    }

    [Fact]
    public void ACreditInAnotherCurrency_DoesNotMatchAPaymentOfTheSameFigure()
    {
        var credit = BankCredit.Receive(Guid.NewGuid(), "BANK-1", Account, new Money(10_000m, Fixtures.Usd), TransferNetwork.Rtgs, null, ReceivedAt, Now);

        Assert.Throws<ArgumentException>(() => credit.Match(TransferAttempt(), Now));
    }

    [Fact]
    public void MoneyThatPaysNothing_IsHeldForItsReason_AgainstThePaymentItWasSentTo_UntilItIsSentBack()
    {
        var credit = NewCredit(amount: 9_999.99m);
        var payment = TransferAttempt();

        credit.Hold(BankCreditReturnReasons.WrongAmount, payment, Now.AddSeconds(1));

        Assert.Equal((BankCreditStatus.ToReturn, "WRONG_AMOUNT", payment.AttemptId, payment.OrderId, payment.ClientId), (credit.Status, credit.ReturnReason, credit.AttemptId, credit.OrderId, credit.ClientId));
        Assert.True(credit.WasHeld);
        Assert.Null(credit.ReturnReference);

        credit.MarkReturned("RET-1", Now.AddMinutes(10), Now.AddMinutes(11));

        Assert.Equal(BankCreditStatus.Returned, credit.Status);
        Assert.Equal(("RET-1", (DateTimeOffset?)Now.AddMinutes(10), Now.AddMinutes(11), "WRONG_AMOUNT"), (credit.ReturnReference, credit.ReturnedAt, credit.UpdatedAt, credit.ReturnReason));
        Assert.True(credit.WasHeld);
        Assert.Equal(
            [
                (1, (BankCreditStatus?)null, BankCreditStatus.Received, Now, "CREDIT_RECEIVED"),
                (2, BankCreditStatus.Received, BankCreditStatus.ToReturn, Now.AddSeconds(1), "WRONG_AMOUNT"), // the reason it was held is the reason of the step
                (3, BankCreditStatus.ToReturn, BankCreditStatus.Returned, Now.AddMinutes(11), "RETURNED_TO_SENDER"),
            ],
            Steps(credit));
        Assert.Throws<InvalidOperationException>(() => credit.Apply(Now));
        Assert.Throws<InvalidOperationException>(() => credit.MarkReturned("RET-2", Now, Now));
    }

    [Fact]
    public void MoneySentToAnAccountThatIsNoneOfOurs_IsHeldAsUnknown_NamingNoPayment()
    {
        var credit = NewCredit(account: "9999999999999999");

        credit.Hold(BankCreditReturnReasons.UnknownReference, null, Now);

        Assert.Equal((BankCreditStatus.ToReturn, "UNKNOWN_REFERENCE", (Guid?)null, (Guid?)null, (string?)null), (credit.Status, credit.ReturnReason, credit.AttemptId, credit.OrderId, credit.ClientId));
    }

    [Fact]
    public void AnUnknownReference_NamesNoPayment_AndAnyOtherReasonNamesOne()
    {
        var payment = TransferAttempt();

        Assert.Throws<ArgumentException>(() => NewCredit().Hold(BankCreditReturnReasons.UnknownReference, payment, Now));
        foreach (var reason in new[] { BankCreditReturnReasons.WrongAmount, BankCreditReturnReasons.LateOrClosed, BankCreditReturnReasons.AlreadyPaid, BankCreditReturnReasons.OrderClosed })
        {
            Assert.Throws<ArgumentException>(() => NewCredit().Hold(reason, null, Now));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("because")]
    [InlineData("wrong_amount")]
    public void AReasonTheGatewayDoesNotKnow_IsRefused(string? reason)
    {
        var credit = NewCredit();

        Assert.Throws<ArgumentException>(() => credit.Hold(reason!, TransferAttempt(), Now));
        Assert.Equal(BankCreditStatus.Received, credit.Status);
    }

    [Fact]
    public void TheReturnReasons_AreTheFiveTheGatewayKnows()
    {
        Assert.Equal(
            ["UNKNOWN_REFERENCE", "WRONG_AMOUNT", "LATE_OR_CLOSED", "ALREADY_PAID", "ORDER_CLOSED"],
            BankCreditReturnReasons.All);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a reference!")]
    [InlineData("_RET")]
    public void TheBanksReferenceForMoneySentBack_IsOfTheSameShapeAsItsOtherIdentifiers(string reference)
    {
        var credit = NewCredit();
        credit.Hold(BankCreditReturnReasons.UnknownReference, null, Now);

        Assert.Throws<ArgumentException>(() => credit.MarkReturned(reference, Now, Now));
        Assert.Throws<ArgumentException>(() => credit.MarkReturned(null!, Now, Now));
        Assert.Equal(BankCreditStatus.ToReturn, credit.Status);
    }

    [Fact]
    public void ACreditIsDecidedOnce_AndNothingMovesBackwards()
    {
        var payment = TransferAttempt();
        var received = NewCredit();
        Assert.Throws<InvalidOperationException>(() => received.Apply(Now)); // not yet matched
        Assert.Throws<InvalidOperationException>(() => received.MarkReturned("RET-1", Now, Now)); // not yet held

        var matched = NewCredit();
        matched.Match(payment, Now);
        Assert.Throws<InvalidOperationException>(() => matched.Match(payment, Now));
        Assert.Throws<InvalidOperationException>(() => matched.Hold(BankCreditReturnReasons.AlreadyPaid, payment, Now));

        var held = NewCredit();
        held.Hold(BankCreditReturnReasons.LateOrClosed, payment, Now);
        Assert.Throws<InvalidOperationException>(() => held.Match(payment, Now));
        Assert.Throws<InvalidOperationException>(() => held.Hold(BankCreditReturnReasons.AlreadyPaid, payment, Now));
        Assert.Throws<InvalidOperationException>(() => held.Apply(Now));
    }

    [Fact]
    public void ACopy_IsIndependent_AndCarriesWhatTheOriginalDid()
    {
        var credit = NewCredit();
        credit.Version = 3;
        credit.Hold(BankCreditReturnReasons.AlreadyPaid, TransferAttempt(), Now.AddSeconds(1));

        var copy = credit.Copy();

        Assert.NotSame(credit, copy);
        Assert.Equal(
            (credit.CreditId, credit.BankCreditId, credit.AccountNumber, credit.Amount, credit.Network, credit.SenderLabel, credit.ReceivedAt, credit.Status, credit.AttemptId, credit.OrderId, credit.ClientId, credit.ReturnReason, credit.CreatedAt, credit.UpdatedAt, credit.Version),
            (copy.CreditId, copy.BankCreditId, copy.AccountNumber, copy.Amount, copy.Network, copy.SenderLabel, copy.ReceivedAt, copy.Status, copy.AttemptId, copy.OrderId, copy.ClientId, copy.ReturnReason, copy.CreatedAt, copy.UpdatedAt, copy.Version));
        Assert.Equal(Steps(credit), Steps(copy));

        copy.MarkReturned("RET-1", Now, Now);

        Assert.Equal(BankCreditStatus.ToReturn, credit.Status); // the original did not move
        Assert.Equal(2, credit.Events.Count);
        Assert.Equal(3, copy.Events.Count);
    }

    [Fact]
    public void ARestoredCredit_WhoseStatusIsNotWhereItsHistoryEnds_IsRefused()
    {
        var credit = NewCredit();
        var history = credit.Events;

        Assert.Throws<InvalidOperationException>(() => BankCredit.Restore(
            credit.CreditId, credit.BankCreditId, credit.AccountNumber, credit.Amount, credit.Network, credit.SenderLabel, credit.ReceivedAt,
            BankCreditStatus.Matched, null, null, null, null, null, null, credit.CreatedAt, credit.UpdatedAt, 1, history));
        Assert.Throws<InvalidOperationException>(() => BankCredit.Restore(
            credit.CreditId, credit.BankCreditId, credit.AccountNumber, credit.Amount, credit.Network, credit.SenderLabel, credit.ReceivedAt,
            BankCreditStatus.Received, null, null, null, null, null, null, credit.CreatedAt, credit.UpdatedAt, 1, []));
    }

    [Fact]
    public void ARestoredCredit_HasItsHistoryInOrder_WhateverOrderItWasReadIn()
    {
        var credit = NewCredit();
        credit.Hold(BankCreditReturnReasons.UnknownReference, null, Now.AddSeconds(1));
        credit.MarkReturned("RET-1", Now, Now.AddSeconds(2));

        var restored = BankCredit.Restore(
            credit.CreditId, credit.BankCreditId, credit.AccountNumber, credit.Amount, credit.Network, credit.SenderLabel, credit.ReceivedAt,
            credit.Status, null, null, null, credit.ReturnReason, credit.ReturnReference, credit.ReturnedAt, credit.CreatedAt, credit.UpdatedAt, 4,
            credit.Events.Reverse());

        Assert.Equal([1, 2, 3], restored.Events.Select(step => step.Sequence));
        Assert.Equal(BankCreditStatus.Returned, restored.Status);
    }

    // The rules that say whether a credit pays a payment -----------------------------------------------------------------

    [Fact]
    public void MoneySentToTheRightAccount_ForTheRightAmount_InTime_ForAnOrderStillOpen_PaysThePayment()
    {
        var (order, payment) = OpenTransfer();

        var decision = BankCreditMatching.Judge(NewCredit(receivedAt: payment.ExpiresAt.AddSeconds(-1)), payment, null, order);

        Assert.True(decision.Pays);
        Assert.Null(decision.ReturnReason);
    }

    [Fact]
    public void MoneySentToNoPayment_IsAnUnknownReference()
    {
        var (order, payment) = OpenTransfer();

        Assert.Equal(BankCreditReturnReasons.UnknownReference, BankCreditMatching.Judge(NewCredit(), null, null, order).ReturnReason);
        Assert.Equal(BankCreditReturnReasons.UnknownReference, BankCreditMatching.Judge(NewCredit(account: "1000000000000002"), payment, null, order).ReturnReason); // another account
        Assert.Equal(BankCreditReturnReasons.UnknownReference, BankCreditMatching.Judge(NewCredit(account: "rail9abc"), UpiAttempt("rail9abc"), null, order).ReturnReason); // not a bank transfer
        Assert.False(BankCreditMatching.Judge(NewCredit(), null, null, order).Pays);
    }

    [Fact]
    public void MoneyForAPaymentThatWasAlreadyPaid_IsSentBack_WhetherItIsThisPaymentOrAnotherOfTheOrder()
    {
        var (order, payment) = OpenTransfer();
        var credit = NewCredit();

        var other = CapturedTransfer(order, "1000000000000009");
        Assert.Equal(BankCreditReturnReasons.AlreadyPaid, BankCreditMatching.Judge(credit, payment, other, order).ReturnReason); // the order was paid by another payment

        var approved = TransferAttempt(order.OrderId);
        approved.Authorize(Account, Now);
        Assert.Equal(BankCreditReturnReasons.AlreadyPaid, BankCreditMatching.Judge(credit, approved, null, order).ReturnReason); // approved already: money is matched

        var captured = CapturedTransfer(order, Account);
        Assert.Equal(BankCreditReturnReasons.AlreadyPaid, BankCreditMatching.Judge(credit, captured, captured, order).ReturnReason);
        Assert.Equal(BankCreditReturnReasons.AlreadyPaid, BankCreditMatching.Judge(credit, captured, null, order).ReturnReason);
    }

    [Fact]
    public void MoneyForAPaymentThatIsNoLongerWaiting_IsLateOrClosed()
    {
        var (order, _) = OpenTransfer();
        var credit = NewCredit();

        var expired = TransferAttempt(order.OrderId);
        expired.Expire(DeclineCodes.TimedOut, Now);
        Assert.Equal(BankCreditReturnReasons.LateOrClosed, BankCreditMatching.Judge(credit, expired, null, order).ReturnReason);

        var declined = TransferAttempt(order.OrderId);
        declined.Decline(DeclineCodes.Superseded, Now);
        Assert.Equal(BankCreditReturnReasons.LateOrClosed, BankCreditMatching.Judge(credit, declined, null, order).ReturnReason);

        var failed = TransferAttempt(order.OrderId);
        failed.Fail("PROCESSOR_ERROR", Now);
        Assert.Equal(BankCreditReturnReasons.LateOrClosed, BankCreditMatching.Judge(credit, failed, null, order).ReturnReason);
    }

    [Fact]
    public void MoneyThatCameAsThePaymentTimedOut_IsLate_ByTheBanksClock_NotTheGatewaysOwn()
    {
        var (order, payment) = OpenTransfer();

        Assert.True(BankCreditMatching.Judge(NewCredit(receivedAt: payment.ExpiresAt.AddTicks(-1)), payment, null, order).Pays);
        Assert.Equal(
            BankCreditReturnReasons.LateOrClosed, BankCreditMatching.Judge(NewCredit(receivedAt: payment.ExpiresAt), payment, null, order).ReturnReason);
        Assert.Equal(
            BankCreditReturnReasons.LateOrClosed, BankCreditMatching.Judge(NewCredit(receivedAt: payment.ExpiresAt.AddMinutes(1)), payment, null, order).ReturnReason);
        // It is judged by when the bank received it, not by when the gateway noticed: a credit seen only after the payment was due, that arrived before it, still pays.
        var late = BankCredit.Receive(Guid.NewGuid(), "BANK-LATE", Account, Inr(10_000m), TransferNetwork.Neft, null, payment.ExpiresAt.AddSeconds(-30), payment.ExpiresAt.AddMinutes(20));
        Assert.True(BankCreditMatching.Judge(late, payment, null, order).Pays);
    }

    [Fact]
    public void MoneyForAnOrderThatCanNoLongerBePaid_IsSentBackAsOrderClosed()
    {
        var quote = Fixtures.Quote();
        var order = PaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", quote, Fixtures.Address, Fixtures.Start, TimeSpan.FromMinutes(15));
        var payment = TransferAttempt(order.OrderId, window: TimeSpan.FromMinutes(30)); // the attempt outlasts the order: the processor never lets it, but a rule that does not rely on that is safer

        Assert.Equal(
            BankCreditReturnReasons.OrderClosed,
            BankCreditMatching.Judge(NewCredit(receivedAt: order.PaymentDeadline), payment, null, order).ReturnReason); // at the deadline
        Assert.True(BankCreditMatching.Judge(NewCredit(receivedAt: order.PaymentDeadline.AddTicks(-1)), payment, null, order).Pays);
        Assert.Equal(BankCreditReturnReasons.OrderClosed, BankCreditMatching.Judge(NewCredit(), payment, null, null).ReturnReason); // no such order

        order.ExpireIfOverdue(order.PaymentDeadline.AddMinutes(1));
        Assert.Equal(OrderStatus.Expired, order.Status);
        Assert.Equal(BankCreditReturnReasons.OrderClosed, BankCreditMatching.Judge(NewCredit(), payment, null, order).ReturnReason);
    }

    [Fact]
    public void AnAmountThatIsNotExactlyTheAmountAsked_IsWrong_AboveOrBelow_OrInAnotherCurrency()
    {
        var (order, payment) = OpenTransfer();

        Assert.Equal(BankCreditReturnReasons.WrongAmount, BankCreditMatching.Judge(NewCredit(amount: 9_999.99m), payment, null, order).ReturnReason);
        Assert.Equal(BankCreditReturnReasons.WrongAmount, BankCreditMatching.Judge(NewCredit(amount: 10_000.01m), payment, null, order).ReturnReason);
        Assert.Equal(BankCreditReturnReasons.WrongAmount, BankCreditMatching.Judge(NewCredit(amount: 20_000m), payment, null, order).ReturnReason);
        var dollars = BankCredit.Receive(Guid.NewGuid(), "BANK-USD", Account, new Money(10_000m, Fixtures.Usd), TransferNetwork.Rtgs, null, ReceivedAt, Now);
        Assert.Equal(BankCreditReturnReasons.WrongAmount, BankCreditMatching.Judge(dollars, payment, null, order).ReturnReason);
    }

    [Fact]
    public void TheRulesAreJudgedInOrder_UnknownThenPaidThenLateThenOrderThenAmount()
    {
        var (order, payment) = OpenTransfer();
        var wrongAndLate = NewCredit(amount: 1m, receivedAt: payment.ExpiresAt.AddMinutes(1));
        var expired = TransferAttempt(order.OrderId);
        expired.Expire(DeclineCodes.TimedOut, Now);
        var closedOrder = PaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", Fixtures.Quote(), Fixtures.Address, Fixtures.Start, TimeSpan.FromMinutes(15));
        closedOrder.ExpireIfOverdue(Fixtures.Start.AddHours(1));
        var paidByOther = CapturedTransfer(order, "1000000000000009");

        // A wrong amount that is also late is late; one that is also for a closed order is for a closed order.
        Assert.Equal(BankCreditReturnReasons.LateOrClosed, BankCreditMatching.Judge(wrongAndLate, payment, null, order).ReturnReason);
        Assert.Equal(BankCreditReturnReasons.OrderClosed, BankCreditMatching.Judge(NewCredit(amount: 1m), payment, null, closedOrder).ReturnReason);
        // A payment that was already paid is already paid, whatever else is wrong with the credit.
        Assert.Equal(BankCreditReturnReasons.AlreadyPaid, BankCreditMatching.Judge(wrongAndLate, expired, paidByOther, order).ReturnReason);
        // A credit for no payment of ours is unknown, whatever else is wrong with it.
        Assert.Equal(BankCreditReturnReasons.UnknownReference, BankCreditMatching.Judge(NewCredit(account: "1000000000000002", amount: 1m), expired, paidByOther, closedOrder).ReturnReason);
    }

    [Fact]
    public void TheMatchingRules_NeedACredit() =>
        Assert.Throws<ArgumentNullException>(() => BankCreditMatching.Judge(null!, null, null, null));

    [Fact]
    public void ADecision_SaysWhetherItPays()
    {
        Assert.True(BankCreditDecision.Pay.Pays);
        Assert.False(BankCreditDecision.SendBack("WRONG_AMOUNT").Pays);
        Assert.Equal("WRONG_AMOUNT", BankCreditDecision.SendBack("WRONG_AMOUNT").ReturnReason);
    }

    // The books of money that pays nothing -------------------------------------------------------------------------------

    [Fact]
    public void MoneyHeldForWantOfAPayment_IsADebtToItsSender_AsSoonAsItIsKnownToPayNothing()
    {
        var credit = NewCredit(amount: 9_999.99m);
        credit.Hold(BankCreditReturnReasons.WrongAmount, TransferAttempt(), Now);
        var at = Now.AddSeconds(5);

        var entry = BankCreditPostings.Held(credit, "gateway-processor", at);

        Assert.Equal((EntryKinds.BankCreditHeld, credit.CreditId, at), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal("BANK_CREDIT_HELD", entry.Kind);
        Assert.Equal(
            [
                "Debit assets:psp_clearing:gateway-processor 9999.99 INR",
                "Credit liabilities:unmatched_bank_credits 9999.99 INR",
            ],
            Describe(entry));
        Assert.Equal(("gateway-processor", "BANK-1", credit.Amount, credit.ReceivedAt), (entry.External!.Provider, entry.External.Id, entry.External.Amount, entry.External.OccurredAt));
    }

    [Fact]
    public void MoneySentBack_LeavesTheAccountItWasHeldIn_AtTheBanksReferenceAndTime()
    {
        var credit = NewCredit();
        credit.Hold(BankCreditReturnReasons.UnknownReference, null, Now);
        credit.MarkReturned("RET-1", Now.AddHours(1), Now.AddHours(2));
        var at = Now.AddHours(3);

        var entry = BankCreditPostings.Returned(credit, "gateway-processor", at);

        Assert.Equal((EntryKinds.BankCreditReturned, credit.CreditId, at), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal("BANK_CREDIT_RETURNED", entry.Kind);
        Assert.Equal(
            [
                "Debit liabilities:unmatched_bank_credits 10000.00 INR",
                "Credit assets:psp_clearing:gateway-processor 10000.00 INR",
            ],
            Describe(entry));
        Assert.Equal(("gateway-processor", "RET-1", credit.Amount, Now.AddHours(1)), (entry.External!.Provider, entry.External.Id, entry.External.Amount, entry.External.OccurredAt));
    }

    [Fact]
    public void WhatWasHeldAndThenSentBack_NetsToNothing_InTheAccountThatHeldIt()
    {
        var credit = NewCredit();
        credit.Hold(BankCreditReturnReasons.AlreadyPaid, TransferAttempt(), Now);
        var held = BankCreditPostings.Held(credit, "gateway-processor", Now);
        credit.MarkReturned("RET-1", Now.AddHours(1), Now.AddHours(1));
        var returned = BankCreditPostings.Returned(credit, "gateway-processor", Now.AddHours(1));

        var account = LedgerAccount.UnmatchedBankCredits(credit.Amount.Asset.Id);
        var signed = held.Lines.Concat(returned.Lines).Where(line => line.Account == account).Sum(line => line.Side == EntrySide.Credit ? line.Amount.Amount : -line.Amount.Amount);

        Assert.Equal(0m, signed);
        Assert.Equal("liabilities:unmatched_bank_credits", account.Code);
    }

    [Fact]
    public void OnlyMoneyThatPaysNothing_IsBookedAsHeld_AndOnlyMoneySentBack_AsReturned()
    {
        var received = NewCredit();
        var matched = NewCredit();
        matched.Match(TransferAttempt(), Now);
        var held = NewCredit();
        held.Hold(BankCreditReturnReasons.UnknownReference, null, Now);

        Assert.Throws<InvalidOperationException>(() => BankCreditPostings.Held(received, "gateway-processor", Now));
        Assert.Throws<InvalidOperationException>(() => BankCreditPostings.Held(matched, "gateway-processor", Now));
        Assert.Throws<InvalidOperationException>(() => BankCreditPostings.Returned(held, "gateway-processor", Now)); // held, not yet sent back
        Assert.Throws<InvalidOperationException>(() => BankCreditPostings.Returned(matched, "gateway-processor", Now));
        held.MarkReturned("RET-1", Now, Now);
        Assert.Equal(EntryKinds.BankCreditHeld, BankCreditPostings.Held(held, "gateway-processor", Now).Kind); // still booked as held: it was
    }

    [Fact]
    public void TheEntries_NeedACreditAndAProvider()
    {
        var credit = NewCredit();
        credit.Hold(BankCreditReturnReasons.UnknownReference, null, Now);

        Assert.Throws<ArgumentNullException>(() => BankCreditPostings.Held(null!, "gateway-processor", Now));
        Assert.Throws<ArgumentNullException>(() => BankCreditPostings.Returned(null!, "gateway-processor", Now));
        Assert.Throws<ArgumentNullException>(() => BankCreditPostings.Held(credit, null!, Now));
        Assert.Throws<ArgumentException>(() => BankCreditPostings.Held(credit, " ", Now));
        credit.MarkReturned("RET-1", Now, Now);
        Assert.Throws<ArgumentNullException>(() => BankCreditPostings.Returned(credit, null!, Now));
        Assert.Throws<ArgumentException>(() => BankCreditPostings.Returned(credit, "", Now));
    }

    // --------------------------------------------------------------------------------------------------------------------

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static BankCredit NewCredit(
        string account = Account, decimal amount = 10_000m, DateTimeOffset? receivedAt = null, string bankId = "BANK-1", TransferNetwork network = TransferNetwork.Imps) =>
        BankCredit.Receive(Guid.NewGuid(), bankId, account, Inr(amount), network, "A Sender xxxx1234", receivedAt ?? ReceivedAt, Now);

    /// <summary>A bank transfer, waiting for its money in <paramref name="account"/>, from a minute after the order was made until fourteen minutes later.</summary>
    internal static PaymentAttempt TransferAttempt(Guid? orderId = null, string account = Account, decimal amount = 10_000m, TimeSpan? window = null)
    {
        var started = Fixtures.Start.AddMinutes(1);
        var attempt = PaymentAttempt.Start(
            Guid.NewGuid(), orderId ?? Guid.NewGuid(), Fixtures.ClientId, Inr(amount), new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"), started, window ?? TimeSpan.FromMinutes(14));
        attempt.RequireAuthentication(account, ChallengeKind.BankTransfer, 1, started);
        return attempt;
    }

    private static PaymentAttempt UpiAttempt(string reference)
    {
        var started = Fixtures.Start.AddMinutes(1);
        var attempt = PaymentAttempt.Start(Guid.NewGuid(), Guid.NewGuid(), Fixtures.ClientId, Inr(10_000m), new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"), started, TimeSpan.FromMinutes(14));
        attempt.RequireAuthentication(reference, ChallengeKind.UpiApproval, 1, started);
        return attempt;
    }

    private static PaymentAttempt CapturedTransfer(PaymentOrder order, string account)
    {
        var attempt = TransferAttempt(order.OrderId, account);
        attempt.Authorize(account, Now);
        attempt.Capture($"pay_{account}", Now.AddSeconds(1));
        return attempt;
    }

    /// <summary>An order awaiting its payment until fifteen minutes after it was made, and the bank transfer waiting for it (fourteen minutes from the first).</summary>
    private static (PaymentOrder Order, PaymentAttempt Payment) OpenTransfer()
    {
        var order = Fixtures.Order();
        return (order, TransferAttempt(order.OrderId));
    }

    private static List<(int Sequence, BankCreditStatus? From, BankCreditStatus To, DateTimeOffset At, string Reason)> Steps(BankCredit credit) =>
        [.. credit.Events.Select(step => (step.Sequence, step.From, step.To, step.OccurredAt, step.Reason))];

    private static List<string> Describe(JournalEntry entry) => [.. entry.Lines.Select(line => $"{line.Side} {line.Account.Code} {line.Amount}")];
}
