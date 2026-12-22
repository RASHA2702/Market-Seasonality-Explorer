using System.Globalization;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What the alert check finds among the money that arrived by bank transfer, with the clock moved on: money not matched, money
/// whose payment cannot be completed, and money the bank will not take back.
/// </summary>
public sealed class BankTransferAlertTests
{
    private const string Client = ProcessorHarness.Client;
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task MoneyThatCannotBeSentBack_IsAWarning_AfterARefundsTime_NamingTheOrderAndNothingElse()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), new Money(order.Quote.SourceAmount.Amount - 1m, Fixtures.Inr), TransferNetwork.Imps, "A Sender xxxx1234");
        h.TransferRail.FailReturns = 1;
        await h.Processor.SweepAsync(None);
        var credit = (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal(BankCreditStatus.ToReturn, credit.Status);

        h.Time.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromSeconds(1));

        var problem = Assert.Single(await ProblemsAsync(h));
        Assert.Equal(($"bank:return:{credit.CreditId:N}", AlertSeverity.Warning), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Money that arrived by bank transfer and pays nothing (order {Short(order.OrderId)} of {Client}) has waited 60 minutes to be sent back. The gateway keeps trying.",
            problem.Text);
    }

    [Fact]
    public async Task MoneyToAnAccountThatIsNoneOfOurs_ThatCannotBeSentBack_SaysSo()
    {
        using var h = new ProcessorHarness();
        h.TransferNetwork.Send("123456789012", new Money(5m, Fixtures.Inr), TransferNetwork.Imps, "A Sender xxxx1234");
        h.TransferRail.FailReturns = 1;
        await h.Processor.SweepAsync(None);

        h.Time.Advance(TimeSpan.FromHours(3));

        var problem = Assert.Single(await ProblemsAsync(h));
        Assert.Equal(
            "Money that arrived by bank transfer and pays nothing (sent to an account that is none of ours) has waited 3 hours to be sent back. The gateway keeps trying.",
            problem.Text);
    }

    [Fact]
    public async Task MoneyWhosePaymentCannotBeCompleted_IsUrgent_AfterAStuckPaymentsTime()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, "A Sender xxxx1234");
        h.TransferRail.FailCaptures = 1;
        await h.Processor.SweepAsync(None);
        var credit = (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!;
        Assert.Equal(BankCreditStatus.Matched, credit.Status);

        h.Time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromSeconds(1));

        var problem = Assert.Single(await ProblemsAsync(h));
        Assert.Equal(($"bank:unapplied:{credit.CreditId:N}", AlertSeverity.Urgent), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Money for order {Short(order.OrderId)} ({Client}) arrived by bank transfer and has waited 30 minutes for its payment to be completed. The gateway keeps trying.",
            problem.Text);
    }

    /// <summary>
    /// The alert for an approval that cannot be captured says it is given up after a day. That is never true of a bank transfer, whose
    /// money has already arrived, so only the money is reported, by its own check: one problem for one payment, however long it lasts.
    /// </summary>
    [Fact]
    public async Task ABankTransferThatCannotBeCaptured_IsReportedOnce_AndNeverAsAnApprovalToBeGivenUp()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var transfer = await h.StartTransferAsync(order);
        var sent = h.TransferNetwork.Send(await h.AccountOfAsync(transfer), order.Quote.SourceAmount, TransferNetwork.Imps, "A Sender xxxx1234");
        h.TransferRail.FailCaptures = int.MaxValue;
        await h.Processor.SweepAsync(None);
        Assert.Equal(PaymentAttemptStatus.Authorized, (await h.Attempts.FindAsync(transfer.AttemptId, None))!.Status);
        var credit = (await h.Credits.FindByBankIdAsync(sent.BankCreditId, None))!;

        h.Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal([$"bank:unapplied:{credit.CreditId:N}"], await KeysOfAsync(h, order.OrderId));

        // A day later a card's or a UPI approval would have been given up; this money is still being tried, and still reported.
        h.Time.Advance(TimeSpan.FromHours(25));
        await h.Processor.SweepAsync(None);
        Assert.Equal(PaymentAttemptStatus.Authorized, (await h.Attempts.FindAsync(transfer.AttemptId, None))!.Status);
        Assert.Equal([$"bank:unapplied:{credit.CreditId:N}"], await KeysOfAsync(h, order.OrderId));

        h.TransferRail.FailCaptures = 0;
        await h.Processor.SweepAsync(None);
        Assert.Empty(await KeysOfAsync(h, order.OrderId));
    }

    [Fact]
    public async Task MoneyNotMatchedToAnything_IsUrgent_CountedFromWhenTheGatewayRecordedIt()
    {
        using var h = new ProcessorHarness();
        // Recorded now, though the bank got it an hour ago: the time counts from when the gateway had it.
        var credit = BankCredit.Receive(
            Guid.NewGuid(), "BANK-1", "123456789012", new Money(5m, Fixtures.Inr), TransferNetwork.Neft, null, h.Time.GetUtcNow().AddHours(-1), h.Time.GetUtcNow());
        await h.Credits.AddIfNewAsync(credit, None);

        h.Time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromMinutes(2));

        var problem = Assert.Single(await ProblemsAsync(h));
        Assert.Equal(($"bank:unmatched:{credit.CreditId:N}", AlertSeverity.Urgent), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Money that arrived by bank transfer (credit {Short(credit.CreditId)}) has waited 31 minutes and has not been matched to a payment or set aside to be sent back. " +
            "Check that the gateway is running, and its log.",
            problem.Text);
    }

    [Fact]
    public async Task MoneyFinishedWith_RaisesNothing_HoweverLongAgo()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var account = await h.AccountOfAsync(await h.StartTransferAsync(order));
        h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, "A Sender xxxx1234"); // pays
        h.TransferNetwork.Send(account, order.Quote.SourceAmount, TransferNetwork.Imps, "A Sender xxxx1234"); // goes back
        await h.Processor.SweepAsync(None);
        Assert.Empty(await h.Credits.ListUnfinishedAsync(10, None));

        h.Time.Advance(TimeSpan.FromDays(30));

        Assert.Empty(await ProblemsAsync(h));
        // Nor is it overdue by the rule itself, which the reviewer's list asks too.
        var sentBack = Assert.Single(await h.Credits.ListLatestReturnedAsync(10, None));
        Assert.False(BankCreditWaits.IsOverdue(sentBack, h.Time.GetUtcNow(), new AlertOptions()));
    }

    [Fact]
    public async Task TheAlertEmailAndTheConsole_HaveTheseProblemsToo()
    {
        using var h = new ProcessorHarness();
        var credit = BankCredit.Receive(
            Guid.NewGuid(), "BANK-1", "123456789012", new Money(5m, Fixtures.Inr), TransferNetwork.Imps, null, h.Time.GetUtcNow(), h.Time.GetUtcNow());
        await h.Credits.AddIfNewAsync(credit, None);
        h.Time.Advance(TimeSpan.FromHours(1));

        var problems = await h.Services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(problems, problem => problem.Key == $"bank:unmatched:{credit.CreditId:N}");
    }

    private static string Short(Guid id) => id.ToString("N", CultureInfo.InvariantCulture)[..8].ToUpperInvariant();

    /// <summary>Everything the alert email and the console say about an order, from every check.</summary>
    private static async Task<IReadOnlyList<string>> KeysOfAsync(ProcessorHarness h, Guid orderId) =>
        [.. (await h.Services.GetRequiredService<IAlertSource>().FindAsync(None))
            .Where(problem => problem.Text.Contains(Short(orderId), StringComparison.Ordinal))
            .Select(problem => problem.Key)];

    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(ProcessorHarness h) =>
        await h.Services.GetServices<IAlertCheck>().OfType<BankTransferAlertChecks>().Single().FindAsync(None);
}
