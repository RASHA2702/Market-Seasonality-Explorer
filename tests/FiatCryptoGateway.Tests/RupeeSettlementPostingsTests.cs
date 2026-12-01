using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;

namespace FiatCryptoGateway.Tests;

/// <summary>The books for a merchant paid in rupees: the stablecoin sold for rupees, and the rupees paid out.</summary>
public sealed class RupeeSettlementPostingsTests
{
    private const string Custodian = "test-custody";
    private const string Exchange = "test-exchange";
    private static readonly DateTimeOffset At = Fixtures.Start.AddMinutes(9);

    [Fact]
    public void Selling_MovesTheCustomersCoinOut_AndSplitsTheRupeesTheExchangePaid()
    {
        var payment = CryptoFixtures.Sold();
        var sale = payment.Sale!;

        var entry = CryptoPaymentPostings.Sold(payment, sale, Custodian, At);

        Assert.Equal((EntryKinds.CryptoSold, payment.PaymentId, At), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(
            [
                "Debit liabilities:funds_held_for_customers 118.000000 USDC@ethereum",
                "Credit assets:hot_wallet:test-custody 118.000000 USDC@ethereum",
                "Debit assets:exchange_clearing:test-exchange 9994.60 INR",
                "Credit liabilities:payable_to_merchants 9773.00 INR",
                "Credit revenue:service_fees 150.00 INR",
                "Credit liabilities:gst_payable 27.00 INR",
                "Credit revenue:spread 50.00 INR",
                "Debit revenue:fx_gain_loss 5.40 INR",
            ],
            Describe(entry));
        var external = entry.External!;
        Assert.Equal((Exchange, "sale_0001", sale.Proceeds, sale.ExecutedAt), (external.Provider, external.Id, external.Amount, external.OccurredAt));
    }

    [Fact]
    public void WhenTheExchangePaysMoreThanThePrice_TheDifferenceIsAGain()
    {
        var payment = CryptoFixtures.RupeeReadyToSell();
        var sale = CryptoFixtures.Sale(payment, rate: 84.80m);                       // 118 x 84.80 = 10,006.40

        var entry = CryptoPaymentPostings.Sold(payment, sale, Custodian, At);

        Assert.Contains("Debit assets:exchange_clearing:test-exchange 10006.40 INR", Describe(entry));
        Assert.Contains("Credit revenue:fx_gain_loss 6.40 INR", Describe(entry));
        Assert.Contains("Credit liabilities:payable_to_merchants 9773.00 INR", Describe(entry));        // the merchant's share does not move
    }

    [Fact]
    public void WhenTheExchangePaysExactlyThePrice_NoGainOrLossLineIsBooked()
    {
        var payment = CryptoFixtures.RupeeReadyToSell();
        var sale = CryptoFixtures.Sale(payment) with { Proceeds = payment.Quote.Price };

        var entry = CryptoPaymentPostings.Sold(payment, sale, Custodian, At);

        Assert.DoesNotContain(entry.Lines, line => line.Account.Code == "revenue:fx_gain_loss");
    }

    [Fact]
    public void ThePayoutCharge_TheMerchantIsBilled_IsBookedAsRevenue()
    {
        // 150,000 goes over IMPS, which costs 5: the merchant is billed 5, and that is revenue until the network is paid.
        var payment = CryptoFixtures.RupeeReadyToSell(CryptoFixtures.RupeeQuote(150_000m));
        var sale = CryptoFixtures.Sale(payment);

        var entry = CryptoPaymentPostings.Sold(payment, sale, Custodian, At);

        Assert.Contains("Credit revenue:network_fee_recovery 5.00 INR", Describe(entry));
        Assert.Contains("Credit liabilities:payable_to_merchants 146590.00 INR", Describe(entry));
    }

    [Fact]
    public void ThePayout_PaysWhatWasOwed_AndTheNetworksChargeIsAnExpense()
    {
        var payment = CryptoFixtures.PayoutInitiated();
        payment.RecordPayoutCompleted("UTR0001", Fixtures.Start.AddMinutes(8));
        var payout = payment.Payout!;
        payout = payout with { NetworkFeePaid = new Money(2.5m, Fixtures.Inr) };

        var entry = CryptoPaymentPostings.PayoutCompleted(payment, payout, Exchange, At);

        Assert.Equal((EntryKinds.RupeePayout, payment.PaymentId, At), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(
            [
                "Debit liabilities:payable_to_merchants 9773.00 INR",
                "Debit expenses:payout_network_fees 2.50 INR",
                "Credit assets:exchange_clearing:test-exchange 9775.50 INR",
            ],
            Describe(entry));
        var external = entry.External!;
        Assert.Equal(("test-bank", "UTR0001", payout.Amount, payout.CompletedAt), (external.Provider, external.Id, external.Amount, external.OccurredAt));
    }

    [Fact]
    public void AFreePayout_BooksNoExpenseLine()
    {
        var payment = CryptoFixtures.PayoutInitiated();
        payment.RecordPayoutCompleted("UTR0001", Fixtures.Start.AddMinutes(8));

        var entry = CryptoPaymentPostings.PayoutCompleted(payment, payment.Payout!, Exchange, At);

        Assert.DoesNotContain(entry.Lines, line => line.Account.Code == "expenses:payout_network_fees");
        Assert.Equal(["Debit liabilities:payable_to_merchants 9773.00 INR", "Credit assets:exchange_clearing:test-exchange 9773.00 INR"], Describe(entry));
    }

    [Fact]
    public void AfterTheMerchantIsPaid_NothingIsOwedAndNothingIsHeld_AndWhatTheGatewayKeepsAddsUp()
    {
        var payment = CryptoFixtures.PayoutInitiated();
        payment.RecordPayoutCompleted("UTR0001", Fixtures.Start.AddMinutes(8));
        var entries = new[]
        {
            CryptoPaymentPostings.DepositReceived(payment, Custodian, At),
            CryptoPaymentPostings.Sold(payment, payment.Sale!, Custodian, At),
            CryptoPaymentPostings.PayoutCompleted(payment, payment.Payout!, Exchange, At),
        };

        var balances = LedgerBalances.Compute(entries, payment.PaymentId).ToDictionary(balance => (balance.Account, balance.Asset.ToString()), balance => balance.DebitMinusCredit);

        Assert.Equal(0m, balances[("liabilities:funds_held_for_customers", "USDC@ethereum")]);
        Assert.Equal(0m, balances[("assets:hot_wallet:test-custody", "USDC@ethereum")]);              // the whole deposit left custody
        Assert.Equal(0m, balances[("liabilities:payable_to_merchants", "INR")]);                       // the merchant was paid in full
        Assert.Equal(-150m, balances[("revenue:service_fees", "INR")]);
        Assert.Equal(-27m, balances[("liabilities:gst_payable", "INR")]);
        Assert.Equal(-50m, balances[("revenue:spread", "INR")]);
        Assert.Equal(5.4m, balances[("revenue:fx_gain_loss", "INR")]);                                 // a loss: the exchange paid less than the price
        Assert.Equal(221.6m, balances[("assets:exchange_clearing:test-exchange", "INR")]);             // 150 + 27 + 50 - 5.40 stays with the exchange
        Assert.All(balances.GroupBy(pair => pair.Key.Item2), asset => Assert.Equal(0m, asset.Sum(pair => pair.Value)));
    }

    [Fact]
    public void WhateverTheExchangePays_EveryEntryBalancesInEachAsset()
    {
        foreach (var rate in new[] { 1m, 70m, 84.7457m, 84.80m, 90m, 150m })
        {
            var payment = CryptoFixtures.RupeeReadyToSell();
            var entry = CryptoPaymentPostings.Sold(payment, CryptoFixtures.Sale(payment, rate), Custodian, At);

            Assert.All(entry.Lines.GroupBy(line => line.Amount.Asset), asset =>
                Assert.Equal(0m, asset.Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount)));
        }
    }

    [Fact]
    public void TheEntries_OnlyApplyToTheirOwnKindOfPayment_AndToAConfirmedPayout()
    {
        var stablecoin = CryptoFixtures.SettlementSent();
        var sold = CryptoFixtures.Sold();
        var unconfirmed = CryptoFixtures.PayoutInitiated();

        Assert.Throws<InvalidOperationException>(() => CryptoPaymentPostings.Sold(stablecoin, CryptoFixtures.Sale(stablecoin), Custodian, At));
        Assert.Throws<InvalidOperationException>(() => CryptoPaymentPostings.PayoutCompleted(unconfirmed, unconfirmed.Payout!, Exchange, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.Sold(null!, sold.Sale!, Custodian, At));
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentPostings.Sold(sold, null!, Custodian, At));
        Assert.Throws<ArgumentException>(() => CryptoPaymentPostings.Sold(sold, sold.Sale!, " ", At));
        Assert.Throws<ArgumentException>(() => CryptoPaymentPostings.PayoutCompleted(unconfirmed, unconfirmed.Payout! with { CompletedAt = At }, " ", At));
    }

    private static List<string> Describe(JournalEntry entry) =>
        [.. entry.Lines.Select(line => $"{line.Side} {line.Account.Code} {line.Amount}")];
}
