using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The daily check of the bank's statement against what the gateway recorded of each transfer: it is clean when they agree, and
/// finds money, returns and refunds that only one of the two knows of.
/// </summary>
public sealed class BankStatementTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Bank = "sandbox-bank-transfer-network";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateOnly Day = new(2026, 11, 24); // the day (in India) of the harness's clock at its start
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    private readonly ProcessorHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ADayWhereEveryTransferIsRecorded_IsClean_WithEveryMovementMatched()
    {
        var paid = await PaidByTransferAsync();
        await _h.Refunds.RefundAsync(Client, paid.OrderId, new RefundCommand(2_500m, "INR", "Returned."), None);
        var short_ = await _h.CreateOrderAsync();
        var account = await _h.AccountOfAsync(await _h.StartTransferAsync(short_));
        Send(account, 9_999m);                      // the wrong amount: sent back
        Send("123456789012", 5m);                   // to an account that is none of ours: sent back
        Send("123456789012", 7m, TransferNetwork.Neft); // arrives in the next batch, which has run by the time the day is checked
        await _h.Processor.SweepAsync(None);
        var held = await HeldForRiskByTransferAsync();
        await _h.Services.GetRequiredService<GatewayProcessorProvider>().RefundAsync(held, held.Quote.SourceAmount, None);
        _h.Time.Advance(TimeSpan.FromMinutes(31));
        await _h.Processor.SweepAsync(None);        // the NEFT money has arrived, and goes back
        // Money refunded by card or UPI is not the bank's: neither a merchant's refund nor the whole refund of a held payment.
        var card = await _h.CompletedOrderAsync();
        await _h.Refunds.RefundAsync(Client, card.OrderId, new RefundCommand(100m, "INR", "Returned."), None);
        var heldUpi = await _h.CreateOrderAsync(20_000m);
        await _h.ApproveAsync(heldUpi, await _h.StartUpiAsync(heldUpi));
        await _h.Services.GetRequiredService<GatewayProcessorProvider>().RefundAsync(heldUpi, heldUpi.Quote.SourceAmount, None);

        var run = await RunAsync();

        // 5 credits, 3 sent back, 1 merchant's refund and 1 whole refund: 10 movements, each in both.
        Assert.Equal((10, 10, 10, true), (run.ReportLines, run.LedgerEntries, run.Matched, run.Clean));
    }

    [Fact]
    public async Task MoneyTheFeedLost_IsMissingFromOurRecords()
    {
        var sent = Send("123456789012", 500m);
        await _h.TransferNetwork.AcknowledgeCreditsAsync([sent.BankCreditId], None); // the bank thinks it was read; we never saw it
        await _h.Processor.SweepAsync(None);

        var difference = Assert.Single((await RunAsync()).Discrepancies);

        Assert.Equal(
            (DiscrepancyType.MissingInLedger, BankStatementKinds.CreditReceived, sent.BankCreditId, (Guid?)null, "500.00", (string?)null),
            (difference.Type, difference.Kind, difference.Reference, difference.OrderId, Text(difference.ReportAmount), Text(difference.LedgerAmount)));
    }

    [Fact]
    public async Task MoneyWeRecorded_ThatTheStatementDoesNotShow_IsMissingFromIt()
    {
        var order = await _h.CreateOrderAsync();
        await RecordAsync("BANK-NOT-THEIRS", 25m, order.OrderId);

        var difference = Assert.Single((await RunAsync()).Discrepancies);

        Assert.Equal(
            (DiscrepancyType.MissingInReport, BankStatementKinds.CreditReceived, "BANK-NOT-THEIRS", "25.00", (string?)null),
            (difference.Type, difference.Kind, difference.Reference, Text(difference.LedgerAmount), Text(difference.ReportAmount)));
    }

    [Fact]
    public async Task ADifferentAmountForTheSameCredit_IsReported()
    {
        var sent = Send("123456789012", 500m);
        await RecordAsync(sent.BankCreditId, 50m, null); // kept wrongly before the sweep reads it
        await _h.Processor.SweepAsync(None);

        var difference = Assert.Single((await RunAsync()).Discrepancies, d => d.Kind == BankStatementKinds.CreditReceived);

        Assert.Equal(
            (DiscrepancyType.AmountMismatch, sent.BankCreditId, "500.00", "50.00"),
            (difference.Type, difference.Reference, Text(difference.ReportAmount), Text(difference.LedgerAmount)));
    }

    [Fact]
    public async Task AReturnTheBankMade_ThatWeNeverRecorded_IsMissingFromOurRecords()
    {
        var order = await _h.CreateOrderAsync();
        var sent = Send(await _h.AccountOfAsync(await _h.StartTransferAsync(order)), 1m);
        _h.TransferRail.FailReturns = 1; // so the gateway has not asked for it
        await _h.Processor.SweepAsync(None);
        var made = await _h.TransferNetwork.ReturnCreditAsync(sent.BankCreditId, sent.Amount, BankCreditReturnReasons.WrongAmount, None);

        var difference = Assert.Single((await RunAsync()).Discrepancies);

        Assert.Equal(
            (DiscrepancyType.MissingInLedger, EntryKinds.BankCreditReturned, made.ReturnReference, "1.00"),
            (difference.Type, difference.Kind, difference.Reference, Text(difference.ReportAmount)));
    }

    [Fact]
    public async Task ARefundTheBankMade_ThatWeNeverRecorded_IsMissingFromOurRecords()
    {
        var order = await PaidByTransferAsync();
        var account = Assert.Single(await _h.Attempts.ListForOrderAsync(order.OrderId, None)).RailReference!;
        await _h.TransferNetwork.RefundAsync(account, new Money(100m, Fixtures.Inr), "made-by-hand", None);

        var difference = Assert.Single((await RunAsync()).Discrepancies);

        Assert.Equal(
            (DiscrepancyType.MissingInLedger, EntryKinds.FiatRefunded, "made-by-hand", "100.00"),
            (difference.Type, difference.Kind, difference.Reference, Text(difference.ReportAmount)));
    }

    [Fact]
    public async Task ARefundWeRecorded_ThatTheStatementDoesNotShow_IsMissingFromIt()
    {
        var order = await PaidByTransferAsync();
        var attempt = Assert.Single(await _h.Attempts.ListForOrderAsync(order.OrderId, None));
        attempt.Refund("gp_rfd_never_sent", _h.Time.GetUtcNow());
        await _h.Attempts.SaveAsync(attempt, None);

        var difference = Assert.Single((await RunAsync()).Discrepancies);

        Assert.Equal(
            (DiscrepancyType.MissingInReport, EntryKinds.FiatRefunded, "gp_rfd_never_sent", (Guid?)order.OrderId),
            (difference.Type, difference.Kind, difference.Reference, difference.OrderId));
    }

    [Fact]
    public async Task EachDayHasItsOwnMoney_ByTheBanksClock()
    {
        // 18:30 UTC is midnight in India, so the money a second before is the 24th's and the money at it the 25th's.
        _h.Time.Advance(new DateTimeOffset(2026, 11, 24, 18, 29, 59, TimeSpan.Zero) - _h.Time.GetUtcNow());
        var before = Send("123456789012", 1m);
        await _h.TransferNetwork.AcknowledgeCreditsAsync([before.BankCreditId], None);
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        var at = Send("123456789012", 2m);
        await _h.TransferNetwork.AcknowledgeCreditsAsync([at.BankCreditId], None);
        _h.Time.Advance(OneDay);

        Assert.Equal(before.BankCreditId, Assert.Single((await RunAsync(Day, advance: false)).Discrepancies).Reference);
        Assert.Equal(at.BankCreditId, Assert.Single((await RunAsync(Day.AddDays(1), advance: false)).Discrepancies).Reference);
    }

    [Fact]
    public async Task MoneyRecordedAfterMidnight_IsStillThatDaysByTheBanksClock()
    {
        _h.Time.Advance(new DateTimeOffset(2026, 11, 24, 18, 29, 59, TimeSpan.Zero) - _h.Time.GetUtcNow());
        Send("123456789012", 3m);                  // the 24th in India, by a second
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.Processor.SweepAsync(None);       // recorded on the 25th, and sent back then

        var run = await RunAsync();

        Assert.Equal((1, 1, 1, true), (run.ReportLines, run.LedgerEntries, run.Matched, run.Clean));
    }

    [Fact]
    public async Task NeftMoneyIsOnTheStatement_OnlyOnceItsBatchHasRun()
    {
        var sent = Send("123456789012", 7m, TransferNetwork.Neft); // 12:00: the next batch is at 12:30
        var (start, end) = (_h.Time.GetUtcNow().AddHours(-1), _h.Time.GetUtcNow().AddHours(1));

        Assert.Empty(await _h.TransferNetwork.GetStatementAsync(start, end, None));
        _h.Time.Advance(TimeSpan.FromMinutes(30));
        var line = Assert.Single(await _h.TransferNetwork.GetStatementAsync(start, end, None));

        Assert.Equal(
            (BankStatementKinds.CreditReceived, sent.BankCreditId, (Guid?)null, "7.00", sent.ReceivedAt),
            (line.Kind, line.Reference, line.OrderId, Text(line.Amount), line.OccurredAt));
    }

    private static string? Text(Money? money) => money?.ToFixedString();

    private IncomingBankCredit Send(string account, decimal rupees, TransferNetwork network = TransferNetwork.Imps) =>
        _h.TransferNetwork.Send(account, new Money(rupees, Fixtures.Inr), network, "A Sender xxxx1234");

    private async Task RecordAsync(string bankCreditId, decimal rupees, Guid? orderId)
    {
        var credit = BankCredit.Receive(
            orderId ?? Guid.NewGuid(), bankCreditId, "123456789012", new Money(rupees, Fixtures.Inr), TransferNetwork.Imps, null,
            _h.Time.GetUtcNow(), _h.Time.GetUtcNow());
        await _h.Credits.AddIfNewAsync(credit, None);
    }

    private async Task<PaymentOrder> PaidByTransferAsync()
    {
        var order = await _h.CreateOrderAsync();
        var account = await _h.AccountOfAsync(await _h.StartTransferAsync(order));
        Send(account, order.Quote.SourceAmount.Amount);
        await _h.Processor.SweepAsync(None);
        var sent = (await _h.Orders.FindAsync(order.OrderId, None))!;
        var completed = await _h.OnRamp.RecordConfirmationsAsync(Client, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(OrderStatus.Completed, completed.Status);
        return completed;
    }

    private async Task<PaymentOrder> HeldForRiskByTransferAsync()
    {
        var order = await _h.CreateOrderAsync(20_000m);
        var account = await _h.AccountOfAsync(await _h.StartTransferAsync(order));
        Send(account, order.Quote.SourceAmount.Amount);
        await _h.Processor.SweepAsync(None);
        var held = (await _h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);
        return held;
    }

    private async Task<ReconciliationRun> RunAsync(DateOnly? day = null, bool advance = true)
    {
        if (advance)
        {
            _h.Time.Advance(OneDay);
        }

        var runs = await _h.Services.GetRequiredService<ReconciliationService>().RunAsync(day ?? Day, None);
        return Assert.Single(runs, run => run.Provider == Bank);
    }
}
