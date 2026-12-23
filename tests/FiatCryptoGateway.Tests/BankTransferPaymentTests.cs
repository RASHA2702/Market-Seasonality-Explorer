using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// A bank transfer through the processor: the customer is given an account made for their payment alone, sends the money from their
/// own bank, and the sweep pays the payment when the money is reported by the bank, matched by the account and nothing else. Money
/// that fits no payment (wrong amount, too late, a payment already taken, an order that is closed, an account that is none of ours)
/// is held and sent back, with books that show it, and matched money is never left half done.
/// </summary>
public sealed class BankTransferPaymentTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateOnly Day = new(2026, 11, 24); // the day (in India) of the harness's clock at its start

    [Fact]
    public async Task StartingATransfer_MakesTheCustomersOwnAccount_AndTakesNothing()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();

        var started = await h.StartTransferAsync(order);

        Assert.Equal((PaymentMethod.BankTransfer, PaymentAttemptStatus.AwaitingAuthentication, ChallengeKind.BankTransfer), (started.Method, started.Status, started.Challenge));
        Assert.Equal("Bank transfer", started.InstrumentLabel);
        var stored = await h.StoredAsync(started);
        Assert.Matches("^[0-9]{16}$", stored.RailReference!);
        Assert.Null(stored.ProviderPaymentId);
        Assert.Equal(OrderStatus.AwaitingFiatPayment, await StatusAsync(h, order));
        Assert.Equal(0, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
        Assert.Equal(0, h.TransferRail.CaptureCalls);
    }

    [Fact]
    public async Task EachTransferGetsItsOwnAccount_AndTheInstructionsNameItAndTheAmount()
    {
        using var h = new ProcessorHarness();
        var first = await h.StartTransferAsync(await h.CreateOrderAsync());
        var secondOrder = await h.CreateOrderAsync();
        var second = await h.StartTransferAsync(secondOrder);

        var instructions = await h.Processor.FindBankTransferInstructionsAsync(secondOrder.OrderId, second.AttemptId, None);

        Assert.NotEqual(await h.AccountOfAsync(first), await h.AccountOfAsync(second));
        Assert.NotNull(instructions);
        Assert.Equal(await h.AccountOfAsync(second), instructions.AccountNumber);
        Assert.Equal(secondOrder.Quote.SourceAmount, instructions.Amount);
        Assert.Equal(SandboxBankTransferRail.Ifsc, instructions.Ifsc);
        Assert.Contains(TransferNetwork.Imps, instructions.Networks);
    }

    [Fact]
    public async Task TheInstructions_AreOnlyForAWaitingTransferOfThatOrder()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var other = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);

        Assert.NotNull(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, transfer.AttemptId, None));
        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(other.OrderId, transfer.AttemptId, None)); // another order's
        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, Guid.NewGuid(), None)); // an attempt that is not there

        h.Time.Advance(TimeSpan.FromMinutes(16)); // past the order's own deadline: the account no longer waits for money
        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, transfer.AttemptId, None));
    }

    [Fact]
    public async Task TheInstructions_AreGoneOnceTheTransferIsPaid()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, transfer.AttemptId, None)); // nothing more is to be sent
    }

    [Fact]
    public async Task TheInstructions_AreNotGivenForAnythingButATransfer()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var netbanking = await h.StartNetbankingAsync(order);

        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, netbanking.AttemptId, None));
    }

    [Fact]
    public async Task ATransferHasItsOwnWindow_WhichTheOrdersDeadlineStillCaps()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?>
        {
            ["Gateway:Pricing:PaymentWindowMinutes"] = "120",
            ["Gateway:Processor:TransferWindowMinutes"] = "45",
        });
        var transferOrder = await h.CreateOrderAsync();
        var upiOrder = await h.CreateOrderAsync();

        var transfer = await h.StartTransferAsync(transferOrder);
        var upi = await h.StartUpiAsync(upiOrder);

        Assert.Equal(h.Time.GetUtcNow().AddMinutes(45), transfer.ExpiresAt); // its own setting
        Assert.Equal(h.Time.GetUtcNow().AddMinutes(10), upi.ExpiresAt); // the others keep theirs

        using var shortOrder = new ProcessorHarness(); // the order's own 15 minutes are shorter than the transfer's 30
        var capped = await shortOrder.StartTransferAsync(await shortOrder.CreateOrderAsync());
        Assert.Equal(shortOrder.Time.GetUtcNow().AddMinutes(15), capped.ExpiresAt);
    }

    [Fact]
    public async Task MoneyThatMatches_PaysTheOrder_AndTheCreditIsApplied()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, "A Sender xxxx1234");

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 3), result); // kept, matched, applied
        var stored = await h.StoredAsync(transfer);
        Assert.Equal(PaymentAttemptStatus.Captured, stored.Status);
        Assert.Equal(PaymentIdentifiers.Payment(transfer.AttemptId), stored.ProviderPaymentId);
        Assert.NotNull(stored.RecordedOnOrderAt);
        var credit = (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal(
            (BankCreditStatus.Applied, transfer.AttemptId, order.OrderId, ProcessorHarness.Client, "A Sender xxxx1234"),
            (credit.Status, credit.AttemptId, credit.OrderId, credit.ClientId, credit.SenderLabel));
        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, order));
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
        Assert.Empty(await h.Ledger.ListAsync(credit.CreditId, None)); // it paid its order: nothing is held for it
        Assert.Equal(1, h.TransferRail.CaptureCalls);
        Assert.Empty(await h.TransferNetwork.PollCreditsAsync(10, None)); // the bank was told it is kept
        Assert.Equal(new SweepResult(0, 0, 0, 0, 0), await h.Processor.SweepAsync(None)); // and there is nothing left to do
    }

    [Fact]
    public async Task APaymentIsDatedWhenItsMoneyArrived_NotWhenTheSweepNoticedIt()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.Time.Advance(TimeSpan.FromMinutes(5)); // the sweep notices it five minutes later

        await h.Processor.SweepAsync(None);

        var stored = await h.StoredAsync(transfer);
        Assert.Equal(sent.ReceivedAt, stored.CapturedAt); // the payment is dated when the money arrived
        Assert.Equal(h.Time.GetUtcNow(), stored.UpdatedAt); // and its history says when the gateway took it
        Assert.Equal(sent.ReceivedAt, (await h.Orders.FindAsync(order.OrderId, None))!.FiatPayment!.CapturedAt);
    }

    [Fact]
    public async Task MoneyThatCameInTime_IsHonoured_EvenWhenTheSweepSeesItAfterTheAttemptWouldHaveTimedOut()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order); // it times out at 12:15
        h.Time.Advance(TimeSpan.FromMinutes(14));
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        Assert.True(sent.ReceivedAt < transfer.ExpiresAt);
        h.Time.Advance(TimeSpan.FromMinutes(2)); // the sweep comes at 12:16, after the time the attempt ends

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 3), result); // paid, not expired
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, order)); // on time, so the order is not made late by the sweep
    }

    [Fact]
    public async Task MoneyThatCameAfterTheAttemptTimedOut_IsSentBack_AndTheAttemptEnds()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.Time.Advance(TimeSpan.FromMinutes(16));
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(Expired: 1, 0, 0, 0, 0, Credits: 3), result); // kept, held, sent back, and the attempt ended
        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.LateOrClosed, transfer);
        Assert.Equal(PaymentAttemptStatus.Expired, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(0, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    [Fact]
    public async Task MoneyForAnAttemptTheCustomerReplaced_IsSentBack()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        var replacement = await h.StartUpiAsync(order); // paying another way ends the transfer
        Assert.Equal(PaymentAttemptStatus.Expired, (await h.StoredAsync(transfer)).Status);
        var sent = h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);

        await h.Processor.SweepAsync(None);

        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.LateOrClosed, transfer);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(replacement)).Status); // the other payment is untouched
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task AWrongAmount_IsSentBack_AndTheSamePaymentCanStillBePaid(int difference)
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        var wrong = new Money(order.Quote.SourceAmount.Amount + difference, order.Quote.SourceAmount.Asset);

        var sent = h.TransferNetwork.Send(account, wrong, TransferNetwork.Imps, null);
        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 3), result); // kept, held, sent back
        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.WrongAmount, transfer);
        Assert.Contains(h.Logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("pays nothing (WRONG_AMOUNT)", StringComparison.Ordinal));
        Assert.Contains(h.Logs.Lines, line => line.StartsWith("Information:", StringComparison.Ordinal) && line.Contains("was sent back (WRONG_AMOUNT)", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Logs.Lines, line => line.Contains(wrong.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)); // no amount is written down
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status); // still waiting for the right amount

        h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, order));
    }

    [Fact]
    public async Task ASecondCreditForTheSameAccount_InTheSameSweep_IsSentBackAsAlreadyPaid()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        var first = h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var second = h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 6), result); // two kept, one matched and applied, one held and sent back
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(first.BankCreditId, None))!.Status);
        await AssertSentBackAsync(h, second, BankCreditReturnReasons.AlreadyPaid, transfer);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived)); // the order was paid once
        Assert.Equal(1, h.TransferRail.CaptureCalls);
    }

    [Fact]
    public async Task ACreditForAPaymentThatWasAlreadyTaken_IsSentBackLaterToo()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);
        h.Time.Advance(TimeSpan.FromHours(1));

        var again = h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null); // the customer sends it twice
        await h.Processor.SweepAsync(None);

        await AssertSentBackAsync(h, again, BankCreditReturnReasons.AlreadyPaid, transfer);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    [Fact]
    public async Task MoneyForAnOrderThatCannotBePaidAnyMore_IsSentBack()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        // Something else paid the order (the earlier partner's webhook, say), so it no longer waits for a payment.
        await h.OnRamp.RecordFiatPaymentAsync(
            new FiatPaymentConfirmation("sandbox-partner", "pay_elsewhere", order.OrderId, order.Quote.SourceAmount, h.Time.GetUtcNow()), None);
        var sent = h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);

        await h.Processor.SweepAsync(None);

        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.OrderClosed, transfer);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status);
    }

    [Fact]
    public async Task MoneySentToAnAccountThatIsNoneOfOurs_IsSentBack_WithBooksThatShowItWasHeldAndReturned()
    {
        using var h = new ProcessorHarness();
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(2_500m, Fixtures.Inr), TransferNetwork.Neft, "A Stranger xxxx9999");
        h.Time.Advance(TimeSpan.FromMinutes(30)); // NEFT credits at the next half hour

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 3), result);
        var credit = await AssertSentBackAsync(h, sent, BankCreditReturnReasons.UnknownReference, null);
        Assert.Null(credit.AttemptId);
        Assert.Null(credit.OrderId);
        Assert.Equal(0m, await UnmatchedBalanceAsync(h)); // held, then sent back: nothing is left held
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task ADuplicateDelivery_IsKeptOnce_AndOnlyPaysOnce(Type error)
    {
        using var h = new ProcessorHarness();
        h.TransferRail.Failure = Failures.Of(error);
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.TransferRail.FailAcknowledgements = 1; // the bank is not told it is kept, so it reports it again

        var first = await h.Processor.SweepAsync(None);
        var second = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 1, Credits: 3), first); // kept, matched, applied; and the acknowledgement failed
        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 0), second); // reported again, kept once, nothing new
        Assert.Empty(await h.TransferNetwork.PollCreditsAsync(10, None)); // now acknowledged
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task ABankThatDoesNotAnswer_IsRetriedOnTheNextSweep_AndTheRestOfTheSweepGoesOn(Type error)
    {
        using var h = new ProcessorHarness();
        h.TransferRail.Failure = Failures.Of(error);
        var held = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null); // an account that is none of ours
        h.TransferRail.FailReturns = 1;
        await h.Processor.SweepAsync(None); // kept and held, but not sent back yet
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        var upiOrder = await h.CreateOrderAsync();
        var upi = await h.StartUpiAsync(upiOrder); // its ten minutes run out before the transfer's fifteen
        h.Time.Advance(TimeSpan.FromMinutes(11));
        h.TransferRail.FailPolls = 1;

        var down = await h.Processor.SweepAsync(None);
        var up = await h.Processor.SweepAsync(None);

        // The bank did not say what came in. The money held before was still sent back, and the UPI attempt was still ended.
        Assert.Equal(new SweepResult(Expired: 1, 0, 0, 0, Failed: 1, Credits: 1), down);
        await AssertSentBackAsync(h, held, BankCreditReturnReasons.UnknownReference, null);
        Assert.Equal(PaymentAttemptStatus.Expired, (await h.StoredAsync(upi)).Status);
        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 3), up); // the credit is still there to be read next time
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
    }

    [Fact]
    public async Task ACreditTheGatewayCannotKeep_IsNotAcknowledged_IsLoggedWithoutItsValues_AndTheOthersAreStillKept()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.TransferRail.Injected.Add(new IncomingBankCredit("BAD-ACCOUNT", "??", new Money(5m, Fixtures.Inr), TransferNetwork.Imps, null, h.Time.GetUtcNow()));
        h.TransferRail.Injected.Add(new IncomingBankCredit("bad id with spaces", "9200000000000001", new Money(5m, Fixtures.Inr), TransferNetwork.Imps, null, h.Time.GetUtcNow()));

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 2, Credits: 3), result);
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status); // the good credit was kept and paid
        Assert.Equal(2, h.TransferRail.Injected.Count); // neither bad one was acknowledged, so the bank keeps reporting them
        var errors = h.Logs.Lines.Where(line => line.StartsWith("Error:", StringComparison.Ordinal)).ToList();
        Assert.Contains(errors, line => line.Contains("BAD-ACCOUNT", StringComparison.Ordinal) && line.Contains("accountNumber", StringComparison.Ordinal));
        Assert.Contains(errors, line => line.Contains("(unusable identifier)", StringComparison.Ordinal) && line.Contains("bankCreditId", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, line => line.Contains("bad id with spaces", StringComparison.Ordinal)); // an identifier of no known shape is never written down
        Assert.DoesNotContain(h.Logs.Lines, line => line.Contains("??", StringComparison.Ordinal)); // nor the value of the field that is wrong
    }

    [Theory]
    [InlineData("A Sender xxxx1234", "A Sender xxxx1234")]
    [InlineData("  padded  ", "padded")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 64 characters is the longest kept
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null)] // 65 is not
    [InlineData("4111 1111 1111 1111", null)] // a full number is never kept
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public async Task TheSender_IsKeptAsTheBankDescribesThem_ButNeverAsAFullNumber(string? label, string? expected)
    {
        using var h = new ProcessorHarness();
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(1m, Fixtures.Inr), TransferNetwork.Imps, label);

        await h.Processor.SweepAsync(None);

        Assert.Equal(expected, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.SenderLabel);
    }

    [Fact]
    public async Task ASenderLabelOfTheWrongShape_NeverStopsTheMoneyFromBeingKept()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferRail.Injected.Add(new IncomingBankCredit(
            "LONG-LABEL", await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, new string('x', 65), h.Time.GetUtcNow()));

        await h.Processor.SweepAsync(None);

        var credit = (await h.Credits.FindByBankIdAsync("LONG-LABEL", None))!;
        Assert.Equal(BankCreditStatus.Applied, credit.Status);
        Assert.Null(credit.SenderLabel);
    }

    [Fact]
    public async Task ACaptureThatFails_LeavesTheCreditMatchedAndThePaymentApproved_UntilTheBankAnswers()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.TransferRail.FailCaptures = 2;

        var first = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 1, Credits: 2), first); // kept and matched; finishing failed
        Assert.Equal(PaymentAttemptStatus.Authorized, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(BankCreditStatus.Matched, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.Equal(OrderStatus.AwaitingFiatPayment, await StatusAsync(h, order));

        var second = await h.Processor.SweepAsync(None);
        Assert.Equal(1, second.Failed);

        var third = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 1), third);
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.Equal(3, h.TransferRail.CaptureCalls);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
        Assert.DoesNotContain(h.Logs.Lines, line => line.Contains("cannot be paid", StringComparison.Ordinal)); // an approved payment that is only waiting is not a stuck one
    }

    [Fact]
    public async Task ACaptureThatFailsForALongTime_IsNeverGivenUp_ForItsMoneyHasArrived()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.TransferRail.FailCaptures = 1_000;
        await h.Processor.SweepAsync(None);
        h.Time.Advance(TimeSpan.FromHours(25)); // far past the time a card's approval is given up

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(0, result.Lapsed);
        Assert.True(result.Failed >= 1); // still failing, still counted, never given up
        var stored = await h.StoredAsync(transfer);
        Assert.Equal(PaymentAttemptStatus.Authorized, stored.Status);
        Assert.Equal(BankCreditStatus.Matched, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);

        h.TransferRail.FailCaptures = 0;
        await h.Processor.SweepAsync(None);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status); // and it completes the moment the bank answers
    }

    [Fact]
    public async Task AnApprovalThatWasSavedBeforeTheProcessStopped_IsFinishedByTheNextSweep()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.AttemptStore.FailNextSaveWhen = attempt => attempt.Status == PaymentAttemptStatus.Authorized; // the approval is not saved: the process "stops" there

        var first = await h.Processor.SweepAsync(None);

        Assert.Equal(1, first.Failed);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(BankCreditStatus.Matched, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);

        await h.Processor.SweepAsync(None);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
    }

    [Fact]
    public async Task MatchedMoney_IsNotLeftToTimeOut_AndIsAppliedWhenItCan()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.AttemptStore.FailNextSaveWhen = attempt => attempt.Status == PaymentAttemptStatus.Authorized; // matched, but the approval is not saved
        await h.Processor.SweepAsync(None);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status);
        h.Time.Advance(TimeSpan.FromMinutes(20)); // the attempt's own time is over
        h.AttemptStore.FailNextSaveWhen = attempt => attempt.Status == PaymentAttemptStatus.Authorized; // and finishing fails again in this sweep

        var expiry = await h.Processor.SweepAsync(None); // a sweep that would end the attempt, were its money not matched

        Assert.Equal(0, expiry.Expired);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(BankCreditStatus.Matched, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);

        await h.Processor.SweepAsync(None);

        var stored = await h.StoredAsync(transfer);
        Assert.Equal((PaymentAttemptStatus.Captured, sent.ReceivedAt), (stored.Status, stored.CapturedAt)); // paid, and dated when its money arrived
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
    }

    [Fact]
    public async Task AnotherAttempt_CannotStartOverMoneyThatIsBeingMatched()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.AttemptStore.FailNextSaveWhen = attempt => attempt.Status == PaymentAttemptStatus.Authorized; // matched, but the approval did not get saved
        await h.Processor.SweepAsync(None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => h.StartUpiAsync(order));

        Assert.Equal("PAYMENT_IN_PROGRESS", refusal.Code);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status); // it was not replaced
    }

    [Fact]
    public async Task ATransferNoMoneyCameFor_IsEndedByTheSweepAtItsTime()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.Time.Advance(TimeSpan.FromMinutes(16));

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(Expired: 1, 0, 0, 0, 0), result);
        Assert.Equal((PaymentAttemptStatus.Expired, DeclineCodes.TimedOut), ((await h.StoredAsync(transfer)).Status, (await h.StoredAsync(transfer)).DeclineCode));
    }

    [Fact]
    public async Task StartingAnotherWayToPay_ReplacesAWaitingTransfer_WhenNoMoneyHasComeForIt()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);

        await h.StartUpiAsync(order);

        Assert.Equal((PaymentAttemptStatus.Expired, DeclineCodes.Superseded), ((await h.StoredAsync(transfer)).Status, (await h.StoredAsync(transfer)).DeclineCode));
    }

    [Fact]
    public async Task AnsweringATransfer_OnlyReportsIt_EvenAfterItsTime()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.Time.Advance(TimeSpan.FromMinutes(20));

        var answered = await h.Processor.AuthenticateAsync(order.OrderId, transfer.AttemptId, new ApprovalResponse(approved: true), None);

        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, answered.Status); // nothing the customer types pays or ends a transfer
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(0, h.TransferRail.CaptureCalls);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task AReturnThatFails_IsRetried_AndTheMoneyIsHeldInTheBooksUntilItIsSentBack(Type error)
    {
        using var h = new ProcessorHarness();
        h.TransferRail.Failure = Failures.Of(error);
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null);
        h.TransferRail.FailReturns = 1;

        var first = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 1, Credits: 2), first); // kept and held; sending it back failed
        Assert.Equal(BankCreditStatus.ToReturn, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.Equal(300m, await UnmatchedBalanceAsync(h)); // owed back to its sender, and the books say so

        var second = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 1), second);
        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.UnknownReference, null);
        Assert.Equal(0m, await UnmatchedBalanceAsync(h));
        Assert.Equal(2, h.TransferRail.ReturnCalls);
    }

    [Fact]
    public async Task AReturnTheBankAlreadyMade_IsRecordedAsItWas_NotMadeASecondTime()
    {
        using var h = new ProcessorHarness();
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null);
        // The process stopped after the bank sent the money back and before it saved that: the bank answers the same request the same way.
        var alreadyMade = await h.TransferNetwork.ReturnCreditAsync(sent.BankCreditId, sent.Amount, BankCreditReturnReasons.UnknownReference, None);
        h.Time.Advance(TimeSpan.FromMinutes(7)); // the process was down for a while: the bank's time is not the time of the sweep

        await h.Processor.SweepAsync(None);

        var credit = (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal((BankCreditStatus.Returned, alreadyMade.ReturnReference, alreadyMade.ReturnedAt), (credit.Status, credit.ReturnReference, credit.ReturnedAt));
    }

    [Fact]
    public async Task ANeftTransfer_IsPaidWhenTheBanksBatchCredits_NotBefore()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?>
        {
            ["Gateway:Pricing:PaymentWindowMinutes"] = "120",
            ["Gateway:Processor:TransferWindowMinutes"] = "60",
        });
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order); // 12:00
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Neft, null);
        Assert.Equal(h.Time.GetUtcNow().AddMinutes(30), sent.ReceivedAt); // NEFT credits at the next half hour

        h.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(new SweepResult(0, 0, 0, 0, 0), await h.Processor.SweepAsync(None)); // the bank has not credited it yet
        h.Time.Advance(TimeSpan.FromMinutes(21));
        await h.Processor.SweepAsync(None);

        var stored = await h.StoredAsync(transfer);
        Assert.Equal(PaymentAttemptStatus.Captured, stored.Status);
        Assert.Equal(sent.ReceivedAt, stored.CapturedAt);
    }

    [Fact]
    public async Task ANeftTransfer_ThatTheBankCreditsAfterTheAttemptEnded_IsSentBack()
    {
        using var h = new ProcessorHarness(); // the order's 15 minutes end before NEFT's half-hour batch
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Neft, null);
        h.Time.Advance(TimeSpan.FromMinutes(31));

        await h.Processor.SweepAsync(None);

        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.LateOrClosed, transfer);
    }

    [Fact]
    public async Task TheDailyReport_ListsThePaymentTheHeldMoneyAndTheMoneySentBack_AndReconciles()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.TransferNetwork.Send("9200999999999999", new Money(700m, Fixtures.Inr), TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);
        h.Time.Advance(TimeSpan.FromHours(13)); // 06:30 IST the next day: the day of the payment has ended
        var reconciliation = h.Services.GetRequiredService<ReconciliationService>();

        var run = Assert.Single(await reconciliation.RunAsync(Day, None), entry => entry.Provider == GatewayProcessorProvider.ProviderName);

        Assert.Equal((3, 3, 3), (run.ReportLines, run.LedgerEntries, run.Matched)); // the payment, the held money and the money sent back
        Assert.Empty(run.Discrepancies);
    }

    [Fact]
    public async Task APayment_IsReportedOnTheDayItsMoneyArrived_NotTheDayTheSweepNoticedIt()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order); // 17:30 IST on the 24th
        h.Time.Advance(TimeSpan.FromMinutes(10));
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null); // arrives at 17:40 IST
        h.Time.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(30)); // the sweep notices it at 00:10 IST on the 25th
        await h.Processor.SweepAsync(None);
        h.Time.Advance(TimeSpan.FromDays(1)); // both days have ended
        var reconciliation = h.Services.GetRequiredService<ReconciliationService>();

        var firstDay = Assert.Single(await reconciliation.RunAsync(Day, None), entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        var secondDay = Assert.Single(await reconciliation.RunAsync(Day.AddDays(1), None), entry => entry.Provider == GatewayProcessorProvider.ProviderName);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Equal((1, 1, 1), (firstDay.ReportLines, firstDay.LedgerEntries, firstDay.Matched)); // the day the money arrived, in the report and the books alike
        Assert.Empty(firstDay.Discrepancies);
        Assert.Equal((0, 0, 0), (secondDay.ReportLines, secondDay.LedgerEntries, secondDay.Matched)); // and not the day it was noticed
        Assert.Empty(secondDay.Discrepancies);
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task ACreditTheStoreCannotKeep_IsNotAcknowledged_SoTheBankReportsItAgain_AndNothingIsLost(Type error)
    {
        using var h = new ProcessorHarness();
        h.CreditStore.Failure = Failures.Of(error);
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var other = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null); // an account that is none of ours
        h.CreditStore.FailAdds = 1; // the database does not answer when the first credit is to be kept

        var first = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 1, Credits: 3), first); // the other one was kept, held and sent back
        await AssertSentBackAsync(h, other, BankCreditReturnReasons.UnknownReference, null);
        Assert.Null(await h.Credits.FindByBankIdAsync(sent.BankCreditId, None));
        Assert.Single(await h.TransferNetwork.PollCreditsAsync(10, None)); // not acknowledged: the bank still reports it

        var second = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 3), second);
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task AStoreThatCannotBeListed_IsLoggedAndCounted_AndTheRestOfTheSweepGoesOn(Type error)
    {
        using var h = new ProcessorHarness();
        h.CreditStore.Failure = Failures.Of(error);
        var upi = await h.StartUpiAsync(await h.CreateOrderAsync()); // its ten minutes run out in this sweep
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.Time.Advance(TimeSpan.FromMinutes(11));
        h.CreditStore.FailLists = 1;

        var first = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(Expired: 1, 0, 0, 0, Failed: 1, Credits: 1), first); // the credit was kept; the lists failed; the UPI attempt was ended
        Assert.Equal(PaymentAttemptStatus.Expired, (await h.StoredAsync(upi)).Status);
        Assert.Contains(h.Logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal) && line.Contains("Sweeping the bank credits failed", StringComparison.Ordinal));

        var second = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 2), second); // matched, then applied
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task ACreditThatFails_IsLogged_AndDoesNotStopTheOthers_AndIsDecidedNextTime(Type error)
    {
        using var h = new ProcessorHarness();
        h.CreditStore.Failure = Failures.Of(error);
        var first = h.TransferNetwork.Send("9200999999999991", new Money(100m, Fixtures.Inr), TransferNetwork.Imps, null);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var second = h.TransferNetwork.Send("9200999999999992", new Money(200m, Fixtures.Inr), TransferNetwork.Imps, null);
        h.CreditStore.FailNextSaveWhen = credit => credit.Status == BankCreditStatus.ToReturn && credit.BankCreditId == first.BankCreditId; // holding the first fails

        var one = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 1, Credits: 4), one); // both kept, the second held and sent back, the first failed
        Assert.Equal(BankCreditStatus.Received, (await h.Credits.FindByBankIdAsync(first.BankCreditId, None))!.Status);
        await AssertSentBackAsync(h, second, BankCreditReturnReasons.UnknownReference, null);
        Assert.Contains(h.Logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal) && line.Contains("failed; it will be retried", StringComparison.Ordinal));

        var two = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 2), two); // held and sent back
        await AssertSentBackAsync(h, first, BankCreditReturnReasons.UnknownReference, null);
    }

    [Theory]
    [InlineData("reading what the bank reports")]
    [InlineData("keeping a credit")]
    [InlineData("telling the bank what is kept")]
    [InlineData("listing the credits kept")]
    [InlineData("sending a credit back")]
    public async Task AStopInTheMiddleOfASweep_EndsItThere_IsNotAFailure_AndTheNextSweepFinishesTheWork(string underWay)
    {
        using var h = new ProcessorHarness();
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null); // an account that is none of ours
        using var stop = new CancellationTokenSource();
        h.TransferRail.Failure = h.CreditStore.Failure = Failures.GivenUpBy(stop);
        h.TransferRail.FailPolls = underWay == "reading what the bank reports" ? 1 : 0;
        h.CreditStore.FailAdds = underWay == "keeping a credit" ? 1 : 0;
        h.TransferRail.FailAcknowledgements = underWay == "telling the bank what is kept" ? 1 : 0;
        h.CreditStore.FailLists = underWay == "listing the credits kept" ? 1 : 0;
        h.TransferRail.FailReturns = underWay == "sending a credit back" ? 1 : 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Processor.SweepAsync(stop.Token));

        Assert.DoesNotContain(h.Logs.Lines, line => line.Contains(nameof(OperationCanceledException), StringComparison.Ordinal));
        await h.Processor.SweepAsync(None);
        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.UnknownReference, null);
    }

    [Fact]
    public async Task ACreditAnotherSweepChangedMeanwhile_IsLeftAlone_NotCountedAsAFailure()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.CreditStore.ConflictNextSaveWhen = credit => credit.Status == BankCreditStatus.Matched; // another sweep got there first

        var first = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 1), first); // only kept: the step another sweep took is not ours to count
        Assert.Equal(BankCreditStatus.Received, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.DoesNotContain(h.Logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));

        var second = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, 0, Credits: 2), second);
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
    }

    [Fact]
    public async Task AMoneyNoAccountOwns_DecidedByAnotherSweepAfterItWasListed_IsNotDecidedAgain()
    {
        using var h = new ProcessorHarness();
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null);
        h.CreditStore.AfterList = async (status, listed) =>
        {
            if (status == BankCreditStatus.Received && listed.Count > 0)
            {
                var other = (await h.Credits.FindAsync(listed[0].CreditId, None))!; // a second sweep holds it first
                other.Hold(BankCreditReturnReasons.UnknownReference, null, h.Time.GetUtcNow());
                await h.Credits.SaveAsync(other, [BankCreditPostings.Held(other, GatewayProcessorProvider.ProviderName, h.Time.GetUtcNow())], None);
            }
        };

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(0, result.Failed);
        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.UnknownReference, null); // held once, sent back once
    }

    [Fact]
    public async Task AMoneyForAPayment_DecidedByAnotherSweepAfterItWasListed_IsNotDecidedAgain()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.CreditStore.AfterList = async (status, listed) =>
        {
            if (status == BankCreditStatus.Received && listed.Count > 0)
            {
                var other = (await h.Credits.FindAsync(listed[0].CreditId, None))!; // a second sweep matches it first
                other.Match((await h.StoredAsync(transfer)), h.Time.GetUtcNow());
                await h.Credits.SaveAsync(other, [], None);
            }
        };

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(0, result.Failed);
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status); // matched once, and applied
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    [Fact]
    public async Task AMatchedCredit_AppliedByAnotherSweepAfterItWasListed_IsNotAppliedAgain()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        var nested = false;
        h.CreditStore.AfterList = async (status, _) =>
        {
            if (status == BankCreditStatus.Matched && !nested)
            {
                nested = true;
                await h.Processor.SweepAsync(None); // a second sweep finishes the credit while this one still holds the list
            }
        };

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(0, result.Failed);
        Assert.Equal(1, h.TransferRail.CaptureCalls);
        Assert.Equal(BankCreditStatus.Applied, (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!.Status);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    [Fact]
    public async Task AReturnAnotherSweepAlreadyMade_IsNotMadeAgain()
    {
        using var h = new ProcessorHarness();
        var sent = h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null);
        var nested = false;
        h.CreditStore.AfterList = async (status, _) =>
        {
            if (status == BankCreditStatus.ToReturn && !nested)
            {
                nested = true;
                await h.Processor.SweepAsync(None); // a second sweep sends the money back while this one still holds the list
            }
        };

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(0, result.Failed);
        Assert.Equal(1, h.TransferRail.ReturnCalls); // the bank was asked once
        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.UnknownReference, null);
    }

    [Fact]
    public async Task AGatewayWithoutABank_SweepsEverythingElseAsBefore()
    {
        using var h = new ProcessorHarness(configure: (services, _) =>
            services.Remove(services.Single(descriptor => descriptor.ImplementationInstance is FlakyTransferRail)));
        var upi = await h.StartUpiAsync(await h.CreateOrderAsync());
        h.Time.Advance(TimeSpan.FromMinutes(11));

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(Expired: 1, 0, 0, 0, 0), result);
        Assert.Equal(PaymentAttemptStatus.Expired, (await h.StoredAsync(upi)).Status);
        Assert.DoesNotContain(h.Logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMatchedCreditWhosePaymentCannotBePaid_IsFlaggedForAPerson_AndRetried()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        h.AttemptStore.FailNextSaveWhen = attempt => attempt.Status == PaymentAttemptStatus.Authorized; // matched, but the approval is not saved
        await h.Processor.SweepAsync(None);
        var ended = await h.StoredAsync(transfer);
        ended.Expire(DeclineCodes.TimedOut, h.Time.GetUtcNow()); // something the processor never does: the payment is ended under the matched money
        await h.AttemptStore.SaveAsync(ended, None);

        var result = await h.Processor.SweepAsync(None);

        Assert.Equal(new SweepResult(0, 0, 0, 0, Failed: 1), result);
        Assert.Contains(
            h.Logs.Lines,
            line => line.StartsWith("Error:", StringComparison.Ordinal) && line.Contains(transfer.AttemptId.ToString(), StringComparison.Ordinal) && line.Contains("cannot be paid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMoneyTheBankSaysCameBeforeTheGatewayCapturedIt_IsNeverDatedAfterTheCapture()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.Time.Advance(TimeSpan.FromMinutes(10));
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null); // 12:10 by the bank's clock
        h.TransferRail.CaptureClockShift = TimeSpan.FromMinutes(-5); // the bank's clock, when it captures, is five minutes behind its own feed
        var captureAt = h.Time.GetUtcNow() + h.TransferRail.CaptureClockShift;

        await h.Processor.SweepAsync(None);

        var stored = await h.StoredAsync(transfer);
        Assert.Equal((PaymentAttemptStatus.Captured, captureAt), (stored.Status, stored.CapturedAt)); // never later than the capture it was taken by
        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, order));
    }

    [Fact]
    public async Task MoneyForATransferWhoseOrderWasPaidByAnotherAttempt_IsSentBackAsAlreadyPaid()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        await h.SeedCapturedAsync(order); // another attempt took the money (and the order has not heard yet)
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);

        await h.Processor.SweepAsync(None);

        await AssertSentBackAsync(h, sent, BankCreditReturnReasons.AlreadyPaid, transfer);
        Assert.Equal(0, h.TransferRail.CaptureCalls);
    }

    [Fact]
    public void ASweepsTotal_CountsEveryStepItTook()
    {
        Assert.Equal(21, new SweepResult(1, 2, 3, 4, 5, 6).Total);
    }

    [Fact]
    public async Task MatchedMoney_IsNoLongerAwaited_ButHasArrived_UntilItIsApplied()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.TransferRail.FailCaptures = 1; // the money is matched and approved, but the capture fails once

        Assert.False(await h.Processor.HasTransferArrivedAsync(transfer.AttemptId, None));
        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        Assert.True(await h.Processor.HasTransferArrivedAsync(transfer.AttemptId, None));
        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, transfer.AttemptId, None)); // nothing more is to be sent

        await h.Processor.SweepAsync(None);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.False(await h.Processor.HasTransferArrivedAsync(transfer.AttemptId, None)); // applied: the payment is done
    }

    [Fact]
    public async Task MoneyMatchedToAnAttemptStillAwaitingIt_IsNotAskedForAgain()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        h.AttemptStore.FailNextSaveWhen = attempt => attempt.Status == PaymentAttemptStatus.Authorized; // matched, but the approval is not saved

        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(transfer)).Status);
        Assert.True(await h.Processor.HasTransferArrivedAsync(transfer.AttemptId, None));
        Assert.Null(await h.Processor.FindBankTransferInstructionsAsync(order.OrderId, transfer.AttemptId, None));
    }

    [Fact]
    public async Task HeldMoney_IsFoundForItsOrder_WithWhyItIsHeld_AndItsReturnOnceMade()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var short1 = new Money(order.Quote.SourceAmount.Amount - 1, Fixtures.Inr);
        h.TransferRail.FailReturns = 1;

        Assert.Null(await h.Processor.FindHeldTransferAsync(order.OrderId, None));
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), short1, TransferNetwork.Imps, "A. Sender");
        h.Time.Advance(TimeSpan.FromSeconds(30)); // noticed later than the bank received it, which is the time shown
        await h.Processor.SweepAsync(None);
        var held = await h.Processor.FindHeldTransferAsync(order.OrderId, None);
        await h.Processor.SweepAsync(None);
        var returned = await h.Processor.FindHeldTransferAsync(order.OrderId, None);

        Assert.Equal(new HeldTransfer(short1, BankCreditReturnReasons.WrongAmount, sent.ReceivedAt, null, null), held);
        Assert.NotNull(returned);
        Assert.Equal((short1, BankCreditReturnReasons.WrongAmount), (returned.Amount, returned.Reason));
        Assert.NotNull(returned.ReturnedAt);
        Assert.False(string.IsNullOrEmpty(returned.ReturnReference));
    }

    [Fact]
    public async Task OfSeveralHeldPayments_TheOneThatArrivedLast_IsShown()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        var due = order.Quote.SourceAmount.Amount;

        h.TransferNetwork.Send(account, new Money(due + 1, Fixtures.Inr), TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        h.TransferNetwork.Send(account, new Money(due - 2, Fixtures.Inr), TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        Assert.Equal(due - 2, (await h.Processor.FindHeldTransferAsync(order.OrderId, None))!.Amount.Amount);
    }

    [Fact]
    public async Task HeldMoney_IsOnlyThatOfTheOrder_AndOnlyMoneyThatPaysNothing()
    {
        using var h = new ProcessorHarness();
        var paid = await h.CreateOrderAsync();
        var other = await h.CreateOrderAsync();
        var paidTransfer = await h.StartTransferAsync(paid);
        var otherTransfer = await h.StartTransferAsync(other);

        h.TransferNetwork.Send(await h.AccountOfAsync(paidTransfer), paid.Quote.SourceAmount, TransferNetwork.Imps, null); // pays
        h.TransferNetwork.Send("9200999999999999", new Money(300m, Fixtures.Inr), TransferNetwork.Imps, null); // no account of ours
        h.TransferNetwork.Send(await h.AccountOfAsync(otherTransfer), new Money(1m, Fixtures.Inr), TransferNetwork.Imps, null); // held for the other order
        await h.Processor.SweepAsync(None);

        Assert.Null(await h.Processor.FindHeldTransferAsync(paid.OrderId, None));
        Assert.Equal(1m, (await h.Processor.FindHeldTransferAsync(other.OrderId, None))!.Amount.Amount);
    }

    [Fact]
    public async Task ASecondPaymentOfAPaidOrder_IsFoundAsHeld()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var account = await h.AccountOfAsync(transfer);
        h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.SweepAsync(None);

        Assert.Equal(BankCreditReturnReasons.AlreadyPaid, (await h.Processor.FindHeldTransferAsync(order.OrderId, None))!.Reason);
    }

    [Fact]
    public async Task TakingTheBanksCreditsNow_PaysAtOnce_WithoutRunningTheRestOfASweep()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var stale = await h.StartNetbankingAsync(await h.CreateOrderAsync());
        h.Time.Advance(TimeSpan.FromMinutes(11)); // past the netbanking attempt's time, within the transfer's

        h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, null);
        await h.Processor.TakeBankCreditsAsync(None);

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(transfer)).Status);
        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, order));
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(stale)).Status); // ending attempts is the sweep's work
    }

    private static async Task<OrderStatus> StatusAsync(ProcessorHarness h, PaymentOrder order) =>
        (await h.Orders.FindAsync(order.OrderId, None))!.Status;

    /// <summary>What the gateway holds, in the books, for money that paid nothing and has not been sent back yet.</summary>
    private static async Task<decimal> UnmatchedBalanceAsync(ProcessorHarness h)
    {
        var account = LedgerAccount.UnmatchedBankCredits(Fixtures.Inr.Id);
        return (await h.Ledger.ListAsync(null, None))
            .SelectMany(entry => entry.Lines)
            .Where(line => line.Account == account)
            .Sum(line => line.Side == EntrySide.Credit ? line.Amount.Amount : -line.Amount.Amount);
    }

    /// <summary>
    /// The credit was held for <paramref name="reason"/> and then sent back, with the books of both steps, and names the payment it was
    /// sent to (none, for an account that is none of ours).
    /// </summary>
    private static async Task<BankCredit> AssertSentBackAsync(ProcessorHarness h, IncomingBankCredit sent, string reason, PaymentAttemptView? payment)
    {
        var credit = (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal((BankCreditStatus.Returned, reason), (credit.Status, credit.ReturnReason));
        Assert.False(string.IsNullOrEmpty(credit.ReturnReference));
        Assert.Equal(payment?.AttemptId, credit.AttemptId);
        Assert.Equal(
            [EntryKinds.BankCreditHeld, EntryKinds.BankCreditReturned],
            (await h.Ledger.ListAsync(credit.CreditId, None)).Select(entry => entry.Kind).Order(StringComparer.Ordinal).ToArray());
        return credit;
    }
}
