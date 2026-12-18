using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;

namespace FiatCryptoGateway.Tests;

public sealed class CryptoPaymentPostingsTests
{
    private const string Custodian = "test-custody";
    private static readonly DateTimeOffset At = Fixtures.Start.AddMinutes(9);

    [Fact]
    public void ADepositThatArrives_IsHeldForTheCustomer_AndMatchesTheCustodiansRecord()
    {
        var payment = CryptoFixtures.Received();

        var entry = CryptoPaymentPostings.DepositReceived(payment, Custodian, At);

        Assert.Equal((EntryKinds.CryptoReceived, payment.PaymentId, At), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(
            [
                "Debit assets:hot_wallet:test-custody 118.000000 USDC@ethereum",
                "Credit liabilities:funds_held_for_customers 118.000000 USDC@ethereum",
            ],
            Describe(entry));
        var external = entry.External!;
        Assert.Equal((Custodian, CryptoFixtures.DepositHash, payment.Deposit!.Amount, payment.Deposit.SeenAt), (external.Provider, external.Id, external.Amount, external.OccurredAt));
    }

    [Fact]
    public void ADepositThatIsNotTheAmountAskedFor_IsStillBookedAtWhatArrived()
    {
        var payment = CryptoFixtures.RefundPending();

        var entry = CryptoPaymentPostings.DepositReceived(payment, Custodian, At);

        Assert.Equal(
            [
                "Debit assets:hot_wallet:test-custody 117.999999 USDC@ethereum",
                "Credit liabilities:funds_held_for_customers 117.999999 USDC@ethereum",
            ],
            Describe(entry));
        Assert.Equal(payment.Deposit!.Amount, entry.External!.Amount);       // the custodian's record says what arrived
        Assert.NotEqual(payment.Quote.PayAmount, entry.External.Amount);
    }

    [Fact]
    public void APaymentWithoutADeposit_CannotBeBooked()
    {
        Assert.Throws<InvalidOperationException>(() => CryptoPaymentPostings.DepositReceived(CryptoFixtures.Payment(), Custodian, At));
    }

    [Fact]
    public void WhenTheMerchantFallsDue_TheFeeAndTheGstAreTaken_AndTheRestIsHeldForTheMerchant()
    {
        var payment = CryptoFixtures.ScheduledToSettle();

        var entry = CryptoPaymentPostings.SettlementDue(payment, At);

        Assert.Equal((EntryKinds.CryptoSettlementDue, payment.PaymentId, At), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(
            [
                "Debit liabilities:funds_held_for_customers 118.000000 USDC@ethereum",
                "Credit revenue:service_fees 1.770000 USDC@ethereum",
                "Credit liabilities:gst_payable 0.318600 USDC@ethereum",
                "Credit liabilities:payable_to_merchants 115.911400 USDC@ethereum",      // what is sent, and the network fee taken from it
            ],
            Describe(entry));
        Assert.Null(entry.External);                                                      // nothing moved on the network, so there is nothing to match
    }

    [Fact]
    public void Settling_ReleasesWhatWasHeldForTheMerchant_TakesTheNetworkFee_AndSendsTheRest()
    {
        var payment = CryptoFixtures.SettlementSent();
        var transfer = payment.SettlementTransfer!;

        var entry = CryptoPaymentPostings.SettlementSent(payment, transfer, At);

        Assert.Equal((EntryKinds.CryptoSent, payment.PaymentId), (entry.Kind, entry.OrderId));
        Assert.Equal(
            [
                "Debit liabilities:payable_to_merchants 115.911400 USDC@ethereum",
                "Credit revenue:network_fee_recovery 1.500000 USDC@ethereum",
                "Credit assets:hot_wallet:test-custody 114.411400 USDC@ethereum",
                "Debit expenses:network_fees 0.000400000000000000 ETH@ethereum",
                "Credit assets:hot_wallet:test-custody 0.000400000000000000 ETH@ethereum",
            ],
            Describe(entry));
        var external = entry.External!;
        Assert.Equal((Custodian, CryptoFixtures.SettlementHash, transfer.Amount, transfer.BroadcastAt), (external.Provider, external.Id, external.Amount, external.OccurredAt));
    }

    [Fact]
    public void WhileTheMerchantWaitsForItsDay_TheGatewayOwesItWhatIsLeftAfterTheFeeAndTheGst()
    {
        var payment = CryptoFixtures.ScheduledToSettle();

        var balances = LedgerBalances.Compute(
                [CryptoPaymentPostings.DepositReceived(payment, Custodian, At), CryptoPaymentPostings.SettlementDue(payment, At)],
                payment.PaymentId)
            .ToDictionary(balance => (balance.Account, balance.Asset.ToString()), balance => balance.DebitMinusCredit);

        Assert.Equal(0m, balances[("liabilities:funds_held_for_customers", "USDC@ethereum")]);       // the customer has paid and is owed nothing
        Assert.Equal(-115.9114m, balances[("liabilities:payable_to_merchants", "USDC@ethereum")]);
        Assert.Equal(-1.77m, balances[("revenue:service_fees", "USDC@ethereum")]);
        Assert.Equal(-0.3186m, balances[("liabilities:gst_payable", "USDC@ethereum")]);
        Assert.Equal(118m, balances[("assets:hot_wallet:test-custody", "USDC@ethereum")]);           // all of it is still in custody
        Assert.DoesNotContain(balances.Keys, key => key.Item1 == "revenue:network_fee_recovery");    // recovered when the send is made, not before
        Assert.All(balances.GroupBy(pair => pair.Key.Item2), asset => Assert.Equal(0m, asset.Sum(pair => pair.Value)));
    }

    [Fact]
    public void AfterTheMerchantIsPaid_NothingIsLeftHeldOrOwed_AndWhatTheGatewayKeepsAddsUp()
    {
        var payment = CryptoFixtures.SettlementSent();
        var entries = new[]
        {
            CryptoPaymentPostings.DepositReceived(payment, Custodian, At),
            CryptoPaymentPostings.SettlementDue(payment, At),
            CryptoPaymentPostings.SettlementSent(payment, payment.SettlementTransfer!, At),
        };

        var balances = LedgerBalances.Compute(entries, payment.PaymentId).ToDictionary(balance => (balance.Account, balance.Asset.ToString()), balance => balance.DebitMinusCredit);

        Assert.Equal(0m, balances[("liabilities:funds_held_for_customers", "USDC@ethereum")]);
        Assert.Equal(0m, balances[("liabilities:payable_to_merchants", "USDC@ethereum")]);
        Assert.Equal(-1.77m, balances[("revenue:service_fees", "USDC@ethereum")]);
        Assert.Equal(-0.3186m, balances[("liabilities:gst_payable", "USDC@ethereum")]);
        Assert.Equal(-1.5m, balances[("revenue:network_fee_recovery", "USDC@ethereum")]);
        Assert.Equal(3.5886m, balances[("assets:hot_wallet:test-custody", "USDC@ethereum")]);    // 1.77 + 0.3186 + 1.5 stays in custody
        Assert.Equal(0.0004m, balances[("expenses:network_fees", "ETH@ethereum")]);
        Assert.Equal(-0.0004m, balances[("assets:hot_wallet:test-custody", "ETH@ethereum")]);
        Assert.All(balances.GroupBy(pair => pair.Key.Item2), asset => Assert.Equal(0m, asset.Sum(pair => pair.Value)));
    }

    [Fact]
    public void ARefund_ReturnsTheDepositLessTheFeeKept_AndLeavesNothingHeld()
    {
        var payment = CryptoFixtures.RefundPending();
        var refund = CryptoFixtures.Refund(payment);

        var entry = CryptoPaymentPostings.Refunded(payment, refund, At);

        Assert.Equal((EntryKinds.CryptoRefunded, payment.PaymentId), (entry.Kind, entry.OrderId));
        Assert.Equal(
            [
                "Debit liabilities:funds_held_for_customers 117.999999 USDC@ethereum",
                "Credit assets:hot_wallet:test-custody 116.499999 USDC@ethereum",
                "Credit revenue:network_fee_recovery 1.500000 USDC@ethereum",
                "Debit expenses:network_fees 0.000400000000000000 ETH@ethereum",
                "Credit assets:hot_wallet:test-custody 0.000400000000000000 ETH@ethereum",
            ],
            Describe(entry));
        var external = entry.External!;
        Assert.Equal((Custodian, refund.TransactionHash, refund.Amount, refund.RefundedAt), (external.Provider, external.Id, external.Amount, external.OccurredAt));

        var balances = LedgerBalances.Compute([CryptoPaymentPostings.DepositReceived(payment, Custodian, At), entry], payment.PaymentId)
            .ToDictionary(balance => (balance.Account, balance.Asset.ToString()), balance => balance.DebitMinusCredit);
        Assert.Equal(0m, balances[("liabilities:funds_held_for_customers", "USDC@ethereum")]);
        Assert.Equal(1.5m, balances[("assets:hot_wallet:test-custody", "USDC@ethereum")]);    // only the fee kept stays in custody
    }

    [Fact]
    public void ARefundWithNoFeeKept_BooksNoFeeLine()
    {
        var payment = CryptoFixtures.RefundPending();

        var entry = CryptoPaymentPostings.Refunded(payment, CryptoFixtures.Refund(payment, feeKept: 0m), At);

        Assert.DoesNotContain(entry.Lines, line => line.Account.Code == "revenue:network_fee_recovery");
        Assert.Contains("Credit assets:hot_wallet:test-custody 117.999999 USDC@ethereum", Describe(entry));
    }

    [Fact]
    public void TheEntries_NeedAPaymentAndATransfer()
    {
        var payment = CryptoFixtures.SettlementSent();

        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.DepositReceived(null!, Custodian, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.SettlementDue(null!, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.SettlementSent(payment, null!, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.SettlementSent(null!, payment.SettlementTransfer!, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.Refunded(payment, null!, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.Refunded(null!, CryptoFixtures.Refund(CryptoFixtures.RefundPending()), At));
    }

    private static List<string> Describe(JournalEntry entry) =>
        [.. entry.Lines.Select(line => $"{line.Side} {line.Account.Code} {line.Amount}")];
}
