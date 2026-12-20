using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Taking what a merchant owes out of a card or UPI settlement (M4, fourth part), in the domain and the books: how much is taken, the
/// rules on the order, and the entries.
/// </summary>
public sealed class SettlementSetOffTests
{
    private const decimal Rate = 0.0118m; // USDC per rupee, the fixtures' market rate
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(5);

    [Fact]
    public void ADebtTheSettlementCovers_IsRepaidWhole_WithTheCryptoRoundedDown()
    {
        // 2,500.37 rupees at 0.0118 is 29.504366 USDC exactly: nothing to round. 2,500.01 is 29.500118.
        var exact = SettlementSetOff.Calculate(Inr(2_500.37m), Usdc(114.14885m), Rate, Later);
        var rounded = SettlementSetOff.Calculate(Inr(0.01m), Usdc(114.14885m), 0.0000123456789m, Later);

        Assert.Equal((Inr(2_500.37m), Usdc(29.504366m), Rate, Later), (exact.Repaid, exact.Taken, exact.Rate, exact.DecidedAt));
        Assert.True(exact.TakesAnything);

        // 0.01 rupees at that rate is 0.000000123... USDC: less than one unit of USDC (6 decimals), so nothing is taken.
        Assert.False(rounded.TakesAnything);
        Assert.Equal((0m, 0m), (rounded.Repaid.Amount, rounded.Taken.Amount));
    }

    [Fact]
    public void ADebtLargerThanTheSettlement_TakesAllOfIt_AndRepaysWhatItIsWorth_RoundedUp_NeverMoreThanWasOwed()
    {
        // 10,000 rupees at 0.0118 is 118 USDC, more than the 114.14885 to be sent. 114.14885 / 0.0118 = 9,673.6313... rupees.
        var setOff = SettlementSetOff.Calculate(Inr(10_000m), Usdc(114.14885m), Rate, Later);

        Assert.Equal((Inr(9_673.64m), Usdc(114.14885m)), (setOff.Repaid, setOff.Taken));

        // Just over what the settlement is worth: the settlement is all taken, and repays the whole debt, not a paisa more.
        var justOver = SettlementSetOff.Calculate(Inr(9_673.64m), Usdc(114.14885m), Rate, Later);
        Assert.Equal((Inr(9_673.64m), Usdc(114.14885m)), (justOver.Repaid, justOver.Taken));
    }

    [Fact]
    public void ADebtWorthExactlyTheSettlement_TakesAllOfIt_AndRepaysAllOfIt()
    {
        // 100 rupees at 0.0118 is 1.18 USDC.
        var setOff = SettlementSetOff.Calculate(Inr(100m), Usdc(1.18m), Rate, Later);

        Assert.Equal((Inr(100m), Usdc(1.18m)), (setOff.Repaid, setOff.Taken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-250)]
    public void NothingOwed_OrABalanceTheWrongWay_TakesNothing_AndTheDecisionIsKept(decimal owed)
    {
        var setOff = SettlementSetOff.Calculate(Inr(owed), Usdc(114.14885m), Rate, Later);

        Assert.False(setOff.TakesAnything);
        Assert.Equal((Inr(0m), Usdc(0m), Rate, Later), (setOff.Repaid, setOff.Taken, setOff.Rate, setOff.DecidedAt));
    }

    [Fact]
    public void ARateThatIsNotPositive_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SettlementSetOff.Calculate(Inr(100m), Usdc(1m), 0m, Later));
        Assert.Throws<ArgumentOutOfRangeException>(() => SettlementSetOff.Calculate(Inr(100m), Usdc(1m), -0.0118m, Later));
    }

    [Fact]
    public void ADebtOrASettlementThatIsMissing_IsRefused()
    {
        Assert.Throws<ArgumentNullException>(() => SettlementSetOff.Calculate(null!, Usdc(1m), Rate, Later));
        Assert.Throws<ArgumentNullException>(() => SettlementSetOff.Calculate(Inr(100m), null!, Rate, Later));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ASettlementOfNothing_OrBelowIt_HasNothingToTakeADebtFrom_AndTheDecisionIsKept(decimal settlement)
    {
        var setOff = SettlementSetOff.Calculate(Inr(100m), Usdc(settlement), Rate, Later);

        Assert.False(setOff.TakesAnything);
        Assert.Equal((Inr(0m), Usdc(0m), Rate, Later), (setOff.Repaid, setOff.Taken, setOff.Rate, setOff.DecidedAt));
    }

    [Fact]
    public void ASetOffTakesSomething_WhenCryptoIsKeptBack_WhateverTheDebtRepaidSays()
    {
        Assert.True(new SettlementSetOff(Inr(0m), Usdc(1m), Rate, Later).TakesAnything);
        Assert.False(new SettlementSetOff(Inr(100m), Usdc(0m), Rate, Later).TakesAnything);
    }

    [Fact]
    public void AnOrderWithPartTaken_SendsTheRest_AndTheTransferMustMatchIt()
    {
        var order = ReadyToSend();
        var setOff = SettlementSetOff.Calculate(Inr(2_500m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later);

        order.RecordSetOff(setOff, Later);

        Assert.Equal(OrderStatus.CryptoPurchased, order.Status);
        Assert.Same(setOff, order.SetOff);
        Assert.Equal(order.Quote.DestinationAmount.Subtract(Usdc(29.5m)), order.AmountToSend);

        var whole = Fixtures.Transfer(order);
        Assert.Equal("TRANSFER_MISMATCH", Refused(() => order.RecordTransfer(whole, Later)));
        order.RecordTransfer(whole with { Amount = order.AmountToSend }, Later);
        Assert.Equal(OrderStatus.CryptoSent, order.Status);
    }

    [Fact]
    public void ASetOffThatTakesPartOfASettlement_MovesTheOrdersTimeOfChange_ButNotItsStatus()
    {
        var order = ReadyToSend();
        var decidedAt = Later.AddMinutes(10); // the order was last changed at Later, when the crypto was bought

        order.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), order.Quote.DestinationAmount, order.Quote.MarketRate, decidedAt), decidedAt);

        Assert.Equal((OrderStatus.CryptoPurchased, decidedAt), (order.Status, order.UpdatedAt));
    }

    [Fact]
    public void ASetOffThatTookPartOfTheSettlement_CannotBeDecidedAgain()
    {
        var order = ReadyToSend();
        var first = SettlementSetOff.Calculate(Inr(2_500m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later);
        order.RecordSetOff(first, Later);

        var second = SettlementSetOff.Calculate(Inr(5_000m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later);

        Assert.Equal("SET_OFF_ALREADY_RECORDED", Refused(() => order.RecordSetOff(second, Later)));
        Assert.Same(first, order.SetOff);
    }

    [Fact]
    public void AnOrderWithAllOfItTaken_IsCompleteWithNothingToSend()
    {
        var order = ReadyToSend();
        var setOff = SettlementSetOff.Calculate(Inr(50_000m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later);

        order.RecordSetOff(setOff, Later);

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Equal(0m, order.AmountToSend.Amount);
        Assert.Equal((OrderStatus.CryptoPurchased, OrderStatus.Completed, "SETTLED_BY_SET_OFF", Later),
            (order.Events[^1].From, order.Events[^1].To, order.Events[^1].Reason, order.Events[^1].OccurredAt));
        Assert.Null(order.Transfer);
        Assert.Equal("ORDER_STATE_CONFLICT", Refused(() => order.RecordTransfer(Fixtures.Transfer(order), Later)));
    }

    [Fact]
    public void AnOrderWithPartTaken_CannotBeWrittenOffAsFailed_ButOneThatTookNothingCan()
    {
        var part = ReadyToSend();
        part.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), part.Quote.DestinationAmount, part.Quote.MarketRate, Later), Later);
        var nothing = ReadyToSend();
        nothing.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), nothing.Quote.DestinationAmount, nothing.Quote.MarketRate, Later), Later);

        Assert.Equal("SET_OFF_RECORDED", Refused(() => part.MarkFailed("CUSTODY_UNAVAILABLE", Later)));
        Assert.Equal(OrderStatus.CryptoPurchased, part.Status);
        nothing.MarkFailed("CUSTODY_UNAVAILABLE", Later);
        Assert.Equal(OrderStatus.Failed, nothing.Status);
    }

    [Fact]
    public void ADecisionThatTakesNothing_IsKept_AndTheWholeSettlementIsSent()
    {
        var order = ReadyToSend();

        order.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);

        Assert.NotNull(order.SetOff);
        Assert.Equal(order.Quote.DestinationAmount, order.AmountToSend);
        order.RecordTransfer(Fixtures.Transfer(order), Later);
        Assert.Equal(OrderStatus.CryptoSent, order.Status);
    }

    [Fact]
    public void ASetOff_IsDecidedOnce_OnlyWhileTheOrderWaitsToBeSent_AndOnlyOnceTheMerchantFallsDue()
    {
        var nothing = SettlementSetOff.Calculate(Inr(0m), Fixtures.Quote().DestinationAmount, Rate, Later);

        var unpaid = Fixtures.Order();
        Assert.Equal("ORDER_STATE_CONFLICT", Refused(() => unpaid.RecordSetOff(nothing, Later)));

        var waiting = Fixtures.Order();
        waiting.RecordFiatPayment(Fixtures.Payment(waiting), Later);
        waiting.ApplyCompliance(Fixtures.Decision(waiting), Later);
        waiting.RecordPurchase(Fixtures.Execution(waiting), Later, settlementDueAt: Later.AddDays(1));
        Assert.Equal("SETTLEMENT_NOT_DUE", Refused(() => waiting.RecordSetOff(nothing, Later)));
        waiting.RecordSetOff(nothing, Later.AddDays(1));

        Assert.Equal("SET_OFF_ALREADY_RECORDED", Refused(() => waiting.RecordSetOff(nothing, Later.AddDays(1))));
        Assert.Same(nothing, waiting.SetOff);
    }

    [Fact]
    public void ASetOff_IsInTheOrdersOwnAssetsAndRate_TakesAndRepaysTogether_AndNeverTakesMoreThanTheMerchantWouldBeSent()
    {
        var order = ReadyToSend();
        var destination = order.Quote.DestinationAmount;

        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(new Money(10m, Fixtures.Usd), Usdc(1m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(100m), new Money(0.001m, Fixtures.Ether), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(100m), destination.Add(Usdc(0.000001m)), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(100m), Usdc(0m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(0m), Usdc(1.18m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(-100m), Usdc(-1.18m), Rate, Later), Later)));
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(-100m), Usdc(0m), Rate, Later), Later))); // a debt repaid below nothing
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(0m), Usdc(-1.18m), Rate, Later), Later))); // crypto taken below nothing
        Assert.Equal("SET_OFF_MISMATCH", Refused(() => order.RecordSetOff(new SettlementSetOff(Inr(100m), Usdc(1.2m), 0.012m, Later), Later)));

        Assert.Null(order.SetOff);
        Assert.Equal(OrderStatus.CryptoPurchased, order.Status);
    }

    [Fact]
    public void TheSetOffEntry_MovesTheCryptoOutOfWhatIsPayable_AndTheDebtOutOfWhatIsOwed_ThroughTheClearingAccount_EachAssetBalanced()
    {
        var order = ReadyToSend();
        order.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);

        var entry = SettlementSetOffPostings.SetOff(order, Later);

        Assert.Equal((EntryKinds.SettlementSetOff, order.OrderId, Later, null), (entry.Kind, entry.OrderId, entry.PostedAt, entry.External));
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
    public void AfterASetOffAndTheSend_NothingIsPayableForTheOrder_AndTheWalletIsCreditedOnlyWhatWasSent()
    {
        var order = ReadyToSend();
        var purchase = OnRampPostings.CryptoPurchased(order, order.Purchase!, "test-custody", Later);
        order.RecordSetOff(SettlementSetOff.Calculate(Inr(2_500m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);
        var setOff = SettlementSetOffPostings.SetOff(order, Later);
        var transfer = Fixtures.Transfer(order) with { Amount = order.AmountToSend };
        order.RecordTransfer(transfer, Later);
        var sent = OnRampPostings.CryptoSent(order, transfer, "test-custody", Later);

        var balances = LedgerBalances.Compute([purchase, setOff, sent]);

        Assert.Equal(0m, Balance(balances, AccountCodes.PayableToMerchants, "USDC@ethereum"));
        Assert.Equal(-29.5m, Balance(balances, AccountCodes.SetOffClearing, "USDC@ethereum"));
        Assert.Equal(2_500m, Balance(balances, AccountCodes.SetOffClearing, "INR"));
        Assert.Equal(-order.Quote.NetworkFee.Amount, Balance(balances, AccountCodes.NetworkFeeRecovery, "USDC@ethereum"));
        Assert.Equal(-transfer.Amount.Amount, sent.Lines.Where(line => line.Account.Code == "assets:hot_wallet:test-custody" && line.Amount.Asset == Fixtures.Usdc)
            .Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount));
    }

    [Fact]
    public void AnOrderSettledWhole_IsClosedWithTheNetworkFeeKept_AndNothingIsLeftPayable()
    {
        var order = ReadyToSend();
        var purchase = OnRampPostings.CryptoPurchased(order, order.Purchase!, "test-custody", Later);
        order.RecordSetOff(SettlementSetOff.Calculate(Inr(50_000m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);

        var setOff = SettlementSetOffPostings.SetOff(order, Later);
        var closed = SettlementSetOffPostings.Closed(order, Later)!;

        Assert.Equal((EntryKinds.SettlementClosed, order.OrderId, null), (closed.Kind, closed.OrderId, closed.External));
        Assert.Equal(
            [(AccountCodes.PayableToMerchants, EntrySide.Debit, 1.5m), (AccountCodes.NetworkFeeRecovery, EntrySide.Credit, 1.5m)],
            closed.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.Amount)));
        Assert.Equal(0m, Balance(LedgerBalances.Compute([purchase, setOff, closed]), AccountCodes.PayableToMerchants, "USDC@ethereum"));
    }

    [Fact]
    public void AnOrderWithNoNetworkFee_SettledWhole_NeedsNoClosingEntry()
    {
        var quote = Domain.Pricing.QuoteCalculator.Calculate(Fixtures.Inputs(networkFee: 0m));
        var order = ReadyToSend(Fixtures.Order(quote));
        order.RecordSetOff(SettlementSetOff.Calculate(Inr(50_000m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Null(SettlementSetOffPostings.Closed(order, Later));
    }

    [Fact]
    public void OnlyASetOffThatTakesSomething_IsBooked_AndOnlyAnOrderSettledWhole_IsClosed()
    {
        var order = ReadyToSend();
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.SetOff(order, Later));

        order.RecordSetOff(SettlementSetOff.Calculate(Inr(0m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.SetOff(order, Later));
        Assert.Throws<InvalidOperationException>(() => SettlementSetOffPostings.Closed(order, Later));
    }

    [Fact]
    public void TheMerchantsBooks_ShowTheSettlementSetOffAndTheDebtRepaid_AndTheClosingNetworkFee()
    {
        var order = ReadyToSend();
        order.RecordSetOff(SettlementSetOff.Calculate(Inr(50_000m), order.Quote.DestinationAmount, order.Quote.MarketRate, Later), Later);
        var entries = new[] { SettlementSetOffPostings.SetOff(order, Later), SettlementSetOffPostings.Closed(order, Later)! };

        var movements = MerchantBooks.Movements(entries);

        Assert.Equal(
            [
                (MerchantMovementType.SettlementSetOff, EntrySide.Debit, order.Quote.DestinationAmount.Amount),
                (MerchantMovementType.OwedRepaid, EntrySide.Credit, order.SetOff!.Repaid.Amount),
                (MerchantMovementType.SettlementSent, EntrySide.Debit, 1.5m),
                (MerchantMovementType.NetworkFee, EntrySide.Credit, 1.5m),
            ],
            movements.Select(movement => (movement.Type, movement.Side, movement.Amount.Amount)));
        Assert.DoesNotContain(movements, movement => movement.Account == AccountCodes.SetOffClearing); // the gateway's own account
    }

    private static PaymentOrder ReadyToSend(PaymentOrder? order = null)
    {
        order ??= Fixtures.Order();
        order.RecordFiatPayment(Fixtures.Payment(order), Later);
        order.ApplyCompliance(Fixtures.Decision(order), Later);
        order.RecordPurchase(Fixtures.Execution(order), Later);
        return order;
    }

    private static decimal Balance(IReadOnlyList<AccountBalance> balances, string account, string asset) =>
        balances.Where(balance => balance.Account == account && balance.Asset.ToString() == asset).Sum(balance => balance.DebitMinusCredit);

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static Money Usdc(decimal amount) => new(amount, Fixtures.Usdc);

    private static string Refused(Action action) => Assert.Throws<GatewayRuleException>(action).Code;
}
