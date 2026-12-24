using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Taking what a merchant owes out of a settlement made in a stablecoin (M4, fourth part, step 3), in the domain and the books: the
/// rules on the payment and the entries. How much is taken is the same calculation as for a card or UPI settlement, and is proved
/// with it.
/// </summary>
public sealed class CryptoPaymentSetOffTests
{
    private const decimal Rate = 0.0118m; // USDC per rupee, the fixtures' market rate
    private const int Required = CryptoFixtures.RequiredConfirmations;
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(5); // after the merchant fell due, at the approval, three minutes in

    [Fact]
    public void APaymentWithPartTaken_SendsTheRest_AndTheTransferMustMatchIt()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var terms = CryptoFixtures.Terms(payment);
        var setOff = SettlementSetOff.Calculate(Inr(2_500m), terms.Amount, payment.Quote.MarketRate, Later);

        payment.RecordSetOff(setOff, Later);

        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        Assert.Same(setOff, payment.SetOff);
        Assert.Equal(Usdc(84.9114m), payment.AmountToSend); // 114.4114 less the 29.5 that 2,500 rupees are worth

        Assert.Equal("TRANSFER_MISMATCH", Refused(() => payment.RecordSettlementTransfer(CryptoFixtures.Settlement(payment), Later)));
        payment.RecordSettlementTransfer(CryptoFixtures.Settlement(payment, amount: payment.AmountToSend), Later);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
    }

    [Fact]
    public void ASetOffThatTakesPartOfASettlement_MovesThePaymentsTimeOfChange_ButNotItsStatus()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var decidedAt = Later.AddMinutes(10); // the payment was last changed when its day was fixed, at three minutes in

        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, decidedAt), decidedAt);

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, decidedAt), (payment.Status, payment.UpdatedAt));
    }

    [Fact]
    public void ASetOffThatTookPartOfTheSettlement_CannotBeDecidedAgain()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var settlement = CryptoFixtures.Terms(payment).Amount;
        var first = SettlementSetOff.Calculate(Inr(2_500m), settlement, payment.Quote.MarketRate, Later);
        payment.RecordSetOff(first, Later);

        var second = SettlementSetOff.Calculate(Inr(5_000m), settlement, payment.Quote.MarketRate, Later);

        Assert.Equal("SET_OFF_ALREADY_RECORDED", Refused(() => payment.RecordSetOff(second, Later)));
        Assert.Same(first, payment.SetOff);
    }

    [Fact]
    public void APaymentWithAllOfItTaken_IsCompleteWithNothingToSend()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var setOff = SettlementSetOff.Calculate(Inr(50_000m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later);

        payment.RecordSetOff(setOff, Later);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal(0m, payment.AmountToSend.Amount);
        var last = payment.Events[^1];
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.Completed, "SETTLED_BY_SET_OFF", Later), (last.From, last.To, last.Reason, last.OccurredAt));
        Assert.Null(payment.SettlementTransfer);
        Assert.Equal("PAYMENT_STATE_CONFLICT", Refused(() => payment.RecordSettlementTransfer(CryptoFixtures.Settlement(payment), Later)));
    }

    [Fact]
    public void APaymentWithPartTaken_CannotBeWrittenOffAsFailed_ButOneThatTookNothingCan()
    {
        var part = CryptoFixtures.ScheduledToSettle();
        part.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), CryptoFixtures.Terms(part).Amount, part.Quote.MarketRate, Later), Later);
        var nothing = CryptoFixtures.ScheduledToSettle();
        nothing.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), CryptoFixtures.Terms(nothing).Amount, nothing.Quote.MarketRate, Later), Later);

        Assert.Equal("SET_OFF_RECORDED", Refused(() => part.MarkFailed("SETTLEMENT_REFUSED", Later)));
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, part.Status);
        nothing.MarkFailed("SETTLEMENT_REFUSED", Later);
        Assert.Equal(CryptoPaymentStatus.Failed, nothing.Status);
    }

    [Fact]
    public void ADecisionThatTakesNothing_IsKept_AndTheWholeSettlementIsSent()
    {
        var payment = CryptoFixtures.ScheduledToSettle();

        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);

        Assert.NotNull(payment.SetOff);
        Assert.Equal(CryptoFixtures.Terms(payment).Amount, payment.AmountToSend);
        payment.RecordSettlementTransfer(CryptoFixtures.Settlement(payment), Later);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
    }

    [Fact]
    public void ASetOff_IsDecidedOnce_OnlyWhilePaymentIsReadyToSettle_AndOnlyOnceTheMerchantFallsDue()
    {
        var nothing = SettlementSetOff.Calculate(Inr(0m), CryptoFixtures.Terms(CryptoFixtures.Payment()).Amount, Rate, Later);

        var received = CryptoFixtures.Received();
        Assert.Equal("PAYMENT_STATE_CONFLICT", Refused(() => received.RecordSetOff(nothing, Later)));

        var unscheduled = CryptoFixtures.ReadyToSettle(); // no day fixed for the merchant yet: it is not due
        Assert.Equal("SETTLEMENT_NOT_DUE", Refused(() => unscheduled.RecordSetOff(nothing, Later)));

        var waiting = CryptoFixtures.ReadyToSettle();
        waiting.ScheduleSettlement(Later.AddDays(1), Later);
        Assert.Equal("SETTLEMENT_NOT_DUE", Refused(() => waiting.RecordSetOff(nothing, Later)));
        waiting.RecordSetOff(nothing, Later.AddDays(1));

        Assert.Equal("SET_OFF_ALREADY_RECORDED", Refused(() => waiting.RecordSetOff(nothing, Later.AddDays(1))));
        Assert.Same(nothing, waiting.SetOff);
    }

    [Fact]
    public void ASetOff_IsInThePaymentsOwnAssetsAndRate_TakesAndRepaysTogether_AndNeverTakesMoreThanTheMerchantWouldBeSent()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var settlement = CryptoFixtures.Terms(payment).Amount;

        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(new Money(10m, Fixtures.Usd), Usdc(1m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(100m), new Money(0.001m, Fixtures.Ether), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(100m), settlement.Add(Usdc(0.000001m)), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(100m), Usdc(0m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(0m), Usdc(1.18m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(-100m), Usdc(-1.18m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(-100m), Usdc(0m), Rate, Later), Later))); // a debt repaid below nothing
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(0m), Usdc(-1.18m), Rate, Later), Later))); // crypto taken below nothing
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => payment.RecordSetOff(new SettlementSetOff(Inr(100m), Usdc(1.2m), 0.012m, Later), Later)));

        Assert.Null(payment.SetOff);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
    }

    [Fact]
    public void APaymentSettledInRupees_HasNoSettlementInTheStablecoinToTakeADebtFrom()
    {
        var rupees = CryptoFixtures.RupeeReadyToSell();
        var nothing = SettlementSetOff.Calculate(Inr(0m), Usdc(100m), Rate, Later);

        Assert.Throws<InvalidOperationException>(() => rupees.RecordSetOff(nothing, Later));
        Assert.Throws<InvalidOperationException>(() => _ = rupees.AmountToSend);
        Assert.Null(rupees.SetOff);
    }

    [Fact]
    public void TheSetOffEntry_MovesTheCryptoOutOfWhatIsPayable_AndTheDebtOutOfWhatIsOwed_ThroughTheClearingAccount_EachAssetBalanced()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);

        var entry = SettlementSetOffPostings.SetOff(payment, Later);

        Assert.Equal((EntryKinds.SettlementSetOff, payment.PaymentId, Later, null), (entry.Kind, entry.OrderId, entry.PostedAt, entry.External));
        Assert.Equal(
            [
                (AccountCodes.PayableToMerchants, EntrySide.Debit, 29.5m, "USDC@ethereum"),
                (AccountCodes.SetOffClearing, EntrySide.Credit, 29.5m, "USDC@ethereum"),
                (AccountCodes.SetOffClearing, EntrySide.Debit, 2_500m, "INR"),
                (AccountCodes.ReceivableFromMerchants, EntrySide.Credit, 2_500m, "INR"),
            ],
            entry.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.Amount, line.Amount.Asset.Id.ToString())));
    }

    [Fact]
    public void AfterASetOffAndTheSend_NothingIsPayableForThePayment_AndTheWalletIsCreditedOnlyWhatWasSent()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var received = CryptoPaymentPostings.DepositReceived(payment, "test-custody", Later);
        var due = CryptoPaymentPostings.SettlementDue(payment, Later);
        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);
        var setOff = SettlementSetOffPostings.SetOff(payment, Later);
        var transfer = CryptoFixtures.Settlement(payment, amount: payment.AmountToSend);
        payment.RecordSettlementTransfer(transfer, Later);
        var sent = CryptoPaymentPostings.SettlementSent(payment, transfer, Later);

        var balances = LedgerBalances.Compute([received, due, setOff, sent]);

        Assert.Equal(0m, Balance(balances, AccountCodes.PayableToMerchants, "USDC@ethereum"));
        Assert.Equal(0m, Balance(balances, "liabilities:funds_held_for_customers", "USDC@ethereum"));
        Assert.Equal(-29.5m, Balance(balances, AccountCodes.SetOffClearing, "USDC@ethereum"));
        Assert.Equal(2_500m, Balance(balances, AccountCodes.SetOffClearing, "INR"));
        Assert.Equal(-CryptoFixtures.Terms(payment).NetworkFee.Amount, Balance(balances, AccountCodes.NetworkFeeRecovery, "USDC@ethereum"));
        Assert.Equal(
            -transfer.Amount.Amount,
            sent.Lines.Where(line => line.Account.Code == "assets:hot_wallet:test-custody" && line.Amount.Asset == Fixtures.Usdc)
                .Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount));
    }

    [Fact]
    public void APaymentSendsAsBeforeWhenNothingWasTaken_TheWholeSettlementLeavesWhatIsPayable()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var due = CryptoPaymentPostings.SettlementDue(payment, Later);
        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);
        var transfer = CryptoFixtures.Settlement(payment);
        payment.RecordSettlementTransfer(transfer, Later);

        var sent = CryptoPaymentPostings.SettlementSent(payment, transfer, Later);

        Assert.Equal(0m, Balance(LedgerBalances.Compute([due, sent]), AccountCodes.PayableToMerchants, "USDC@ethereum"));
        Assert.Equal(CryptoFixtures.Terms(payment).Amount.Add(CryptoFixtures.Terms(payment).NetworkFee).Amount, Balance(LedgerBalances.Compute([sent]), AccountCodes.PayableToMerchants, "USDC@ethereum"));
    }

    [Fact]
    public void APaymentSettledWhole_IsClosedWithTheNetworkFeeKept_AndNothingIsLeftPayable()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        var received = CryptoPaymentPostings.DepositReceived(payment, "test-custody", Later);
        var due = CryptoPaymentPostings.SettlementDue(payment, Later);
        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(50_000m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);

        var setOff = SettlementSetOffPostings.SetOff(payment, Later);
        var closed = SettlementSetOffPostings.Closed(payment, Later)!;

        Assert.Equal((EntryKinds.SettlementClosed, payment.PaymentId, null), (closed.Kind, closed.OrderId, closed.External));
        Assert.Equal(
            [(AccountCodes.PayableToMerchants, EntrySide.Debit, 1.5m), (AccountCodes.NetworkFeeRecovery, EntrySide.Credit, 1.5m)],
            closed.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.Amount)));
        Assert.Equal(0m, Balance(LedgerBalances.Compute([received, due, setOff, closed]), AccountCodes.PayableToMerchants, "USDC@ethereum"));
    }

    [Fact]
    public void APaymentWithNoNetworkFee_SettledWhole_NeedsNoClosingEntry()
    {
        var payment = ReadyToSettleWithNoNetworkFee();
        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(50_000m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Null(SettlementSetOffPostings.Closed(payment, Later));
    }

    [Fact]
    public void OnlyASetOffThatTakesSomething_IsBooked_AndOnlyAPaymentSettledWhole_IsClosed()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.SetOff(payment, Later));
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.Closed(payment, Later));

        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.SetOff(payment, Later));
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.Closed(payment, Later));

        var part = CryptoFixtures.ScheduledToSettle();
        part.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), CryptoFixtures.Terms(part).Amount, part.Quote.MarketRate, Later), Later);
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.Closed(part, Later)); // something is left to send
    }

    [Fact]
    public void TheMerchantsBooks_ShowTheSettlementSetOffAndTheDebtRepaid_AndTheClosingNetworkFee()
    {
        var payment = CryptoFixtures.ScheduledToSettle();
        payment.RecordSetOff(SettlementSetOff.Calculate(Inr(50_000m), CryptoFixtures.Terms(payment).Amount, payment.Quote.MarketRate, Later), Later);
        var entries = new[] { SettlementSetOffPostings.SetOff(payment, Later), SettlementSetOffPostings.Closed(payment, Later)! };

        var movements = MerchantBooks.Movements(entries);

        Assert.Equal(
            [
                (MerchantMovementType.SettlementSetOff, EntrySide.Debit, CryptoFixtures.Terms(payment).Amount.Amount),
                (MerchantMovementType.OwedRepaid, EntrySide.Credit, payment.SetOff!.Repaid.Amount),
                (MerchantMovementType.SettlementSent, EntrySide.Debit, 1.5m),
                (MerchantMovementType.NetworkFee, EntrySide.Credit, 1.5m),
            ],
            movements.Select(movement => (movement.Type, movement.Side, movement.Amount.Amount)));
        Assert.DoesNotContain(movements, movement => movement.Account == AccountCodes.SetOffClearing); // the gateway's own account
    }

    private static CryptoPaymentOrder ReadyToSettleWithNoNetworkFee()
    {
        var payment = CryptoFixtures.WithDeposit(CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs(networkFee: 0m)));
        payment.RecordConfirmations(CryptoFixtures.DepositHash, Required, Required, Fixtures.Start.AddMinutes(2));
        payment.ApplyCompliance(CryptoFixtures.Decision(payment), Fixtures.Start.AddMinutes(3));
        payment.ScheduleSettlement(Fixtures.Start.AddMinutes(3), Fixtures.Start.AddMinutes(3));
        return payment;
    }

    private static decimal Balance(IReadOnlyList<AccountBalance> balances, string account, string asset) =>
        balances.Where(balance => balance.Account == account && balance.Asset.ToString() == asset).Sum(balance => balance.DebitMinusCredit);

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static Money Usdc(decimal amount) => new(amount, Fixtures.Usdc);

    private static string Refused(Action action) => Assert.Throws<GatewayRuleException>(action).Code;
}
