using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>The custody partner's report for a day, compared with the books, after payments in crypto have run their course.</summary>
public sealed partial class CryptoPaymentServiceTests
{
    private ReconciliationService Reconciliation => _services.GetRequiredService<ReconciliationService>();

    /// <summary>The day the test started, in India: the day reconciled once it has ended.</summary>
    private static DateOnly TestDay => BusinessDay.Of(Fixtures.Start, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));

    /// <summary>Lets the day end, reconciles it, and returns the custody partner's run.</summary>
    private async Task<ReconciliationRun> CustodyRunAsync()
    {
        _time.Advance(TimeSpan.FromDays(1));
        return Assert.Single(await Reconciliation.RunAsync(TestDay, None), run => run.Provider == SandboxCustodyProvider.ProviderName);
    }

    [Fact]
    public async Task AFullPaymentAndARefund_ReconcileCleanly_AgainstTheCustodyPartnersReport()
    {
        var paid = await PayInFullAsync(10_000m);
        var wrongAmount = await CreateAsync(10_000m);
        await SendDepositAsync(wrongAmount, new Money(100m, Usdc));
        Chain.Mine(Required);
        await Service.ProcessAsync(wrongAmount.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.Completed, CryptoPaymentStatus.Refunded), (paid.Status, wrongAmount.Status));

        var run = await CustodyRunAsync();

        Assert.Equal((4, 4, 4), (run.ReportLines, run.LedgerEntries, run.Matched));            // two deposits, one payout, one refund
        Assert.True(run.Clean);
    }

    [Fact]
    public async Task ATransferNoPaymentAccepted_IsReportedAsMoneyTheBooksDoNotHave()
    {
        var payment = await PayInFullAsync(10_000m);
        var second = Chain.Send(Payer, payment.DepositAddress!, new Money(5m, Usdc));                     // a second transfer, after the payment was settled
        var otherCoin = Chain.Send(Payer, payment.DepositAddress!, new Money(7m, CryptoFixtures.Usdt));   // another coin altogether

        var run = await CustodyRunAsync();

        Assert.Equal((4, 2, 2), (run.ReportLines, run.LedgerEntries, run.Matched));            // the deposit and the payout, and the two strays
        var differences = run.Discrepancies.ToDictionary(difference => difference.Reference);
        Assert.Equal(2, differences.Count);
        var stray = differences[second.Hash];
        Assert.Equal(
            (DiscrepancyType.MissingInLedger, EntryKinds.CryptoReceived, (Guid?)payment.PaymentId, "5.000000 USDC@ethereum"),
            (stray.Type, stray.Kind, stray.OrderId, stray.ReportAmount!.ToString()));
        var other = differences[otherCoin.Hash];
        Assert.Equal((DiscrepancyType.MissingInLedger, "7.000000 USDT@ethereum"), (other.Type, other.ReportAmount!.ToString()));
        Assert.Null(other.LedgerAmount);
    }

    [Fact]
    public async Task ADepositNotYetConfirmed_IsReportedUntilItIsBooked()
    {
        var payment = await CreateAsync(10_000m);
        var deposit = await SendDepositAsync(payment);
        await Service.ProcessAsync(payment.PaymentId, None);                                   // seen: the books record a deposit only once it is confirmed

        var before = await CustodyRunAsync();

        Assert.Equal((1, 0, 0), (before.ReportLines, before.LedgerEntries, before.Matched));
        var missing = Assert.Single(before.Discrepancies);
        Assert.Equal((DiscrepancyType.MissingInLedger, EntryKinds.CryptoReceived, deposit.Hash), (missing.Type, missing.Kind, missing.Reference));

        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);                                   // confirmed and booked
        var after = Assert.Single(await Reconciliation.RunAsync(TestDay, None), run => run.Provider == SandboxCustodyProvider.ProviderName);

        Assert.Equal((1, 1, 1), (after.ReportLines, after.LedgerEntries, after.Matched));
        Assert.True(after.Clean);
    }

    [Fact]
    public async Task ABookedMovementTheCustodyPartnerDoesNotReport_IsFlagged()
    {
        var ghost = CryptoFixtures.ReadyToSettle();                                            // a payout only the books know of
        var transfer = new CryptoTransfer(
            SandboxCustodyProvider.ProviderName, "0xghost", ghost.PaymentId, CryptoFixtures.Terms(ghost).Amount, Merchant, new Money(0.0004m, Fixtures.Ether), Fixtures.Start.AddMinutes(4));
        await Ledger.AppendAsync(CryptoPaymentPostings.SettlementSent(ghost, transfer, Fixtures.Start.AddMinutes(4)), None);

        var run = await CustodyRunAsync();

        Assert.Equal((0, 1, 0), (run.ReportLines, run.LedgerEntries, run.Matched));
        var difference = Assert.Single(run.Discrepancies);
        Assert.Equal((DiscrepancyType.MissingInReport, EntryKinds.CryptoSent, "0xghost"), (difference.Type, difference.Kind, difference.Reference));
    }

    [Fact]
    public async Task ABookingMadeTwice_IsReportedAsADuplicate()
    {
        var payment = await PayInFullAsync(10_000m);
        await Ledger.AppendAsync(CryptoPaymentPostings.DepositReceived(payment, SandboxCustodyProvider.ProviderName, _time.GetUtcNow()), None);

        var run = await CustodyRunAsync();

        var difference = Assert.Single(run.Discrepancies);
        Assert.Equal((DiscrepancyType.DuplicateInLedger, EntryKinds.CryptoReceived, payment.Deposit!.TransactionHash), (difference.Type, difference.Kind, difference.Reference));
    }

    [Fact]
    public async Task TheOrderFlowsCryptoSends_AreReconciledAlongsidePaymentsInCrypto()
    {
        var order = await ApprovedOrderAsync();
        var payment = await PayInFullAsync(10_000m);

        var run = await CustodyRunAsync();

        Assert.Equal((3, 3, 3), (run.ReportLines, run.LedgerEntries, run.Matched));            // the order's payout, and the payment's deposit and payout
        Assert.True(run.Clean);
        Assert.Contains(await Ledger.ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.CryptoSent);
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
    }

    /// <summary>An order paid by card or UPI (here by the simulated partner) and taken as far as the crypto being sent to the merchant.</summary>
    private async Task<PaymentOrder> ApprovedOrderAsync()
    {
        await UseWalletAsync(Merchant);
        var onRamp = _services.GetRequiredService<OnRampService>();
        var quote = await onRamp.CreateQuoteAsync(Client, new CreateQuoteCommand("INR", 10_000m, "USDC@ethereum"), None);
        var order = await onRamp.CreateOrderAsync(Client, new CreateOrderCommand(quote.QuoteId, SandboxCustomerDirectory.Verified), None);
        var webhooks = _services.GetRequiredService<SandboxFiatWebhookHandler>();
        var (body, signature) = webhooks.CreateSignedPaymentEvent(order);
        Assert.Equal(WebhookResult.Accepted, await webhooks.HandleAsync(body, signature, None));
        var sent = await onRamp.GetOrderAsync(Client, order.OrderId, None);
        Assert.Equal(OrderStatus.CryptoSent, sent.Status);
        return sent;
    }
}
