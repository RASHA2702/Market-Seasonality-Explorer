using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The processor's bank transfers on the real database: money the bank reports pays the payment it was sent to through every step the
/// database checks (the credit's match, the approval that needs matched money, the order's deadline), and money that fits nothing is held
/// and sent back with its books. Each instance has its own sandbox bank, so what one instance's bank reports is only read by that instance.
/// </summary>
/// <remarks>
/// The database is shared with every other test and a sweep reads all of it, so these tests keep to dates no other test uses, check only
/// what they made, and leave every credit paid or sent back where a later sweep would otherwise find it.
/// </remarks>
[Collection(SharedPostgres.Name)]
public sealed class PostgresBankTransferProcessorTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Far = new(2062, 1, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AMatchingTransfer_PaysTheOrder_AndEveryStepIsKept_ForAnotherInstanceToRead()
    {
        var time = new ManualTimeProvider(Far.AddDays(1));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        var sent = services.GetRequiredService<SandboxBankTransferRail>().Send(
            transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, "A Sender xxxx1234");
        time.Advance(TimeSpan.FromMinutes(2));

        await services.GetRequiredService<PaymentProcessor>().SweepAsync(None);

        await using var other = fixture.BuildServices(time, Processor);
        var attempt = (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(transfer.AttemptId, None))!;
        Assert.Equal(PaymentAttemptStatus.Captured, attempt.Status);
        Assert.Equal(PaymentIdentifiers.Payment(transfer.AttemptId), attempt.ProviderPaymentId);
        Assert.NotNull(attempt.RecordedOnOrderAt);
        Assert.Equal(
            [PaymentAttemptStatus.Started, PaymentAttemptStatus.AwaitingAuthentication, PaymentAttemptStatus.Authorized, PaymentAttemptStatus.Captured],
            attempt.Events.Select(entry => entry.To));
        Assert.Equal((sent.ReceivedAt, time.GetUtcNow()), (attempt.CapturedAt, attempt.UpdatedAt)); // dated when its money arrived; the history, when the gateway took it
        var credit = (await other.GetRequiredService<IBankCreditStore>().FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal(
            (BankCreditStatus.Applied, transfer.AttemptId, order.OrderId, order.ClientId, "A Sender xxxx1234"),
            (credit.Status, credit.AttemptId, credit.OrderId, credit.ClientId, credit.SenderLabel));
        Assert.Equal([BankCreditStatus.Received, BankCreditStatus.Matched, BankCreditStatus.Applied], credit.Events.Select(entry => entry.To));
        Assert.Equal(OrderStatus.CryptoSent, (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!.Status);
        var received = Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.FiatReceived);
        Assert.Equal((GatewayProcessorProvider.ProviderName, attempt.ProviderPaymentId), (received.External!.Provider, received.External.Id));
        Assert.Empty(await other.GetRequiredService<ILedgerStore>().ListAsync(credit.CreditId, None)); // money that pays a payment is not held
    }

    [Fact]
    public async Task MoneyThatCameInTime_IsHonoured_WhenTheSweepSeesItAfterTheAttemptAndTheOrderWouldHaveTimedOut()
    {
        var time = new ManualTimeProvider(Far.AddDays(2));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        time.Advance(TimeSpan.FromMinutes(10));
        var sent = services.GetRequiredService<SandboxBankTransferRail>().Send(transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        time.Advance(TimeSpan.FromMinutes(10)); // the sweep comes five minutes after the attempt and the order were to end
        Assert.True(time.GetUtcNow() > order.PaymentDeadline);

        await services.GetRequiredService<PaymentProcessor>().SweepAsync(None);

        await using var other = fixture.BuildServices(time, Processor);
        var attempt = (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(transfer.AttemptId, None))!;
        Assert.Equal((PaymentAttemptStatus.Captured, sent.ReceivedAt), (attempt.Status, attempt.CapturedAt));
        var paid = (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.CryptoSent, paid.Status); // on time by the bank's clock, so not a late payment to be refunded
        Assert.Equal(sent.ReceivedAt, paid.FiatPayment!.CapturedAt);
        Assert.Equal(BankCreditStatus.Applied, (await other.GetRequiredService<IBankCreditStore>().FindByBankIdAsync(sent.BankCreditId, None))!.Status);
    }

    [Fact]
    public async Task MoneyThatFitsNothing_IsHeldAndSentBack_WithItsBooks_AndTheRightAmountThenPays()
    {
        var time = new ManualTimeProvider(Far.AddDays(3));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        var bank = services.GetRequiredService<SandboxBankTransferRail>();
        var wrong = bank.Send(transfer.Account, new Money(order.Quote.SourceAmount.Amount - 1m, order.Quote.SourceAmount.Asset), TransferNetwork.Imps, null);
        var stranger = bank.Send("9200999999999999", new Money(300m, order.Quote.SourceAmount.Asset), TransferNetwork.Imps, "A Stranger xxxx9999");
        var processor = services.GetRequiredService<PaymentProcessor>();

        await processor.SweepAsync(None);

        await using var other = fixture.BuildServices(time, Processor);
        var credits = other.GetRequiredService<IBankCreditStore>();
        var ledger = other.GetRequiredService<ILedgerStore>();
        var wrongCredit = (await credits.FindByBankIdAsync(wrong.BankCreditId, None))!;
        var strangerCredit = (await credits.FindByBankIdAsync(stranger.BankCreditId, None))!;
        Assert.Equal((BankCreditStatus.Returned, BankCreditReturnReasons.WrongAmount, transfer.AttemptId), (wrongCredit.Status, wrongCredit.ReturnReason, wrongCredit.AttemptId));
        Assert.Equal((BankCreditStatus.Returned, BankCreditReturnReasons.UnknownReference, (Guid?)null), (strangerCredit.Status, strangerCredit.ReturnReason, strangerCredit.AttemptId));
        foreach (var credit in new[] { wrongCredit, strangerCredit })
        {
            Assert.False(string.IsNullOrEmpty(credit.ReturnReference));
            Assert.Equal(
                [EntryKinds.BankCreditHeld, EntryKinds.BankCreditReturned],
                (await ledger.ListAsync(credit.CreditId, None)).Select(entry => entry.Kind).Order(StringComparer.Ordinal));
        }

        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(transfer.AttemptId, None))!.Status);
        bank.Send(transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, null); // the customer sends the right amount
        await processor.SweepAsync(None);
        Assert.Equal(PaymentAttemptStatus.Captured, (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(transfer.AttemptId, None))!.Status);
        Assert.Equal(OrderStatus.CryptoSent, (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!.Status);
    }

    [Fact]
    public async Task MoneyThatCameAfterTheAttemptEnded_IsSentBack_AndTheAttemptIsEnded()
    {
        var time = new ManualTimeProvider(Far.AddDays(4));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        time.Advance(TimeSpan.FromMinutes(20));
        var sent = services.GetRequiredService<SandboxBankTransferRail>().Send(transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, null);

        await services.GetRequiredService<PaymentProcessor>().SweepAsync(None);

        await using var other = fixture.BuildServices(time, Processor);
        var credit = (await other.GetRequiredService<IBankCreditStore>().FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal((BankCreditStatus.Returned, BankCreditReturnReasons.LateOrClosed, transfer.AttemptId), (credit.Status, credit.ReturnReason, credit.AttemptId));
        var attempt = (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(transfer.AttemptId, None))!;
        Assert.Equal((PaymentAttemptStatus.Expired, DeclineCodes.TimedOut), (attempt.Status, attempt.DeclineCode));
        Assert.DoesNotContain(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.FiatReceived);
    }

    [Fact]
    public async Task TheMoneySentTwice_PaysOnce_AndTheSecondIsSentBack_WhateverTheDatabaseIsAskedInOneSweep()
    {
        var time = new ManualTimeProvider(Far.AddDays(5));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        var bank = services.GetRequiredService<SandboxBankTransferRail>();
        var first = bank.Send(transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        time.Advance(TimeSpan.FromSeconds(1));
        var second = bank.Send(transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        time.Advance(TimeSpan.FromSeconds(1));

        await services.GetRequiredService<PaymentProcessor>().SweepAsync(None);

        await using var other = fixture.BuildServices(time, Processor);
        var credits = other.GetRequiredService<IBankCreditStore>();
        var paying = (await credits.FindByBankIdAsync(first.BankCreditId, None))!;
        var extra = (await credits.FindByBankIdAsync(second.BankCreditId, None))!;
        Assert.Equal(BankCreditStatus.Applied, paying.Status);
        Assert.Equal((BankCreditStatus.Returned, BankCreditReturnReasons.AlreadyPaid, transfer.AttemptId), (extra.Status, extra.ReturnReason, extra.AttemptId));
        Assert.Single(await other.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.FiatReceived);
        Assert.Equal(OrderStatus.CryptoSent, (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!.Status);
    }

    [Fact]
    public async Task ATransferNoMoneyCameFor_EndsAtItsTime_AndAnotherWayToPayStartsOver()
    {
        var time = new ManualTimeProvider(Far.AddDays(6));
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        var processor = services.GetRequiredService<PaymentProcessor>();
        time.Advance(TimeSpan.FromMinutes(16));

        await processor.SweepAsync(None);

        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var ended = (await attempts.FindAsync(transfer.AttemptId, None))!;
        Assert.Equal((PaymentAttemptStatus.Expired, DeclineCodes.TimedOut), (ended.Status, ended.DeclineCode));
        Assert.Null(await processor.FindBankTransferInstructionsAsync(order.OrderId, transfer.AttemptId, None)); // nothing waits for money any more
    }

    [Fact]
    public async Task TheBanksStatement_IsCheckedAgainstTheRecordsKept_AndADifferenceIsSaved()
    {
        var time = new ManualTimeProvider(Far.AddDays(20)); // 14:30 in India, on a day no other test makes money on
        await using var services = fixture.BuildServices(time, Processor);
        var order = await PostgresOrders.CreateAsync(services);
        var transfer = await StartTransferAsync(services, order);
        var bank = services.GetRequiredService<SandboxBankTransferRail>();
        var rupees = order.Quote.SourceAmount.Asset;
        bank.Send(transfer.Account, new Money(order.Quote.SourceAmount.Amount + 1m, rupees), TransferNetwork.Imps, null); // the wrong amount: sent back
        bank.Send(transfer.Account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        time.Advance(TimeSpan.FromMinutes(1));
        await services.GetRequiredService<PaymentProcessor>().SweepAsync(None);
        var sent = (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(order.ClientId, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        await services.GetRequiredService<MerchantRefundService>().RefundAsync(order.ClientId, order.OrderId, new RefundCommand(100m, "INR", "Returned."), None);
        var lost = bank.Send("000000000001", new Money(7m, rupees), TransferNetwork.Imps, null);
        await bank.AcknowledgeCreditsAsync([lost.BankCreditId], None); // the feed lost it
        time.Advance(TimeSpan.FromDays(1));

        var runs = await services.GetRequiredService<ReconciliationService>().RunAsync(new DateOnly(2062, 1, 21), None);

        // Three credits, the return of one and the refund: all but the lost one match what was recorded.
        var run = Assert.Single(runs, entry => entry.Provider == bank.Name);
        Assert.Equal((5, 4, 4), (run.ReportLines, run.LedgerEntries, run.Matched));
        await using var other = fixture.BuildServices(time, Processor);
        var kept = Assert.Single(await other.GetRequiredService<IReconciliationStore>().ListAsync(run.Day, 10, None), entry => entry.RunId == run.RunId);
        var difference = Assert.Single(kept.Discrepancies);
        Assert.Equal(
            (DiscrepancyType.MissingInLedger, BankStatementKinds.CreditReceived, lost.BankCreditId, (Guid?)null, 7m, (Money?)null),
            (difference.Type, difference.Kind, difference.Reference, difference.OrderId, difference.ReportAmount!.Amount, difference.LedgerAmount));
    }

    private static async Task<StartedTransfer> StartTransferAsync(ServiceProvider services, PaymentOrder order)
    {
        var started = await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, new BankTransferInput(), None);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, started.Status);
        var stored = (await services.GetRequiredService<IPaymentAttemptStore>().FindAsync(started.AttemptId, None))!;
        return new StartedTransfer(started.AttemptId, stored.RailReference!);
    }

    /// <summary>A transfer the customer was told to make: its attempt and the account made for it.</summary>
    private sealed record StartedTransfer(Guid AttemptId, string Account);
}
