using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>The gateway's own processor on the real database: its records, its locks across instances, and its books.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresProcessorTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ACardPaymentWithACode_IsStoredWithItsHistory_CapturedAndRecordedOnTheOrder()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var processor = services.GetRequiredService<PaymentProcessor>();
        var order = await PostgresOrders.CreateAsync(services);

        var waiting = await processor.StartAsync(order.OrderId, new CardInput("4242 4242 4242 4242", 12, DateTime.UtcNow.Year + 2, "737", null), None);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, waiting.Status);
        var paid = await processor.AuthenticateAsync(order.OrderId, waiting.AttemptId, new OtpResponse(SandboxTestInstruments.Otp), None);

        Assert.True(paid.IsPaid);
        var stored = (await services.GetRequiredService<IPaymentAttemptStore>().FindAsync(paid.AttemptId, None))!;
        Assert.Equal(PaymentIdentifiers.Payment(paid.AttemptId), stored.ProviderPaymentId);
        Assert.NotNull(stored.RecordedOnOrderAt);
        Assert.Equal(
            [PaymentAttemptStatus.Started, PaymentAttemptStatus.AwaitingAuthentication, PaymentAttemptStatus.Authorized, PaymentAttemptStatus.Captured],
            stored.Events.Select(entry => entry.To));
        Assert.Equal(OrderStatus.CryptoSent, (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!.Status);
        var entry = Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), line => line.Kind == EntryKinds.FiatReceived);
        Assert.Equal((GatewayProcessorProvider.ProviderName, stored.ProviderPaymentId), (entry.External!.Provider, entry.External.Id));
    }

    [Fact]
    public async Task ALargePayment_IsHeldForAReviewer_AndStaysHeldWhenReadBack()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var processor = services.GetRequiredService<PaymentProcessor>();
        var order = await PostgresOrders.CreateAsync(services, amount: 20_000m);

        var paid = await processor.StartAsync(order.OrderId, new CardInput("4111 1111 1111 1111", 12, DateTime.UtcNow.Year + 2, "737", null), None);

        Assert.True(paid.IsPaid);
        await using var other = fixture.BuildServices(TimeProvider.System, Processor);
        var held = (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);
        var decision = held.ComplianceHistory[^1];
        Assert.Equal((ComplianceOutcome.ManualReview, "sandbox-wallet-screening+risk-rules"), (decision.Outcome, decision.Screener));
        Assert.Equal([RiskHoldReasons.LargePayment], decision.Reasons);
    }

    [Fact]
    public async Task APaymentHeldForRisk_IsRefundedByAReviewer_AndTheDecisionIsKept()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await PostgresOrders.CreateAsync(services, amount: 20_000m);
        var paid = await services.GetRequiredService<PaymentProcessor>().StartAsync(
            order.OrderId, new CardInput("4111 1111 1111 1111", 12, DateTime.UtcNow.Year + 2, "737", null), None);

        var refunded = await services.GetRequiredService<ComplianceReviewService>().ReviewAsync(
            order.OrderId, ReviewActionKind.RefundRiskHold, "officer", "The card's owner says it was not them.", null, None);

        Assert.Equal(OrderStatus.Refunded, refunded.Status);
        await using var other = fixture.BuildServices(TimeProvider.System, Processor);
        var stored = (await other.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.Refunded, stored.Status);
        var action = Assert.Single(stored.ReviewActions);
        Assert.Equal((ReviewActionKind.RefundRiskHold, "officer", (string?)null), (action.Kind, action.Reviewer, action.ReportReference));
        Assert.Contains(stored.Events, step => step.From == OrderStatus.ComplianceReview && step.To == OrderStatus.RefundPending);
        Assert.Equal(PaymentAttemptStatus.Refunded, (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(paid.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task TheDeclinesBeforeAPayment_AreCountedFromTheDatabase_AsTheRuleDefinesThem()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await PostgresOrders.CreateAsync(services);
        var at = new DateTimeOffset(2035, 6, 1, 9, 0, 0, TimeSpan.Zero);                  // far from any other test's times
        var label = $"Visa ····{Random.Shared.Next(1000, 9999)}";
        var card = new PaymentInstrument(PaymentMethod.Card, label, "Visa", label[^4..], "IN");
        async Task TryAsync(PaymentInstrument instrument, DateTimeOffset when, string code, bool failedTheBanksCheck = false)
        {
            var attempt = PaymentAttempt.Start(Guid.NewGuid(), order.OrderId, order.ClientId, order.Quote.SourceAmount, instrument, when, TimeSpan.FromMinutes(10));
            await store.AddAsync(attempt, None);
            if (failedTheBanksCheck)
            {
                attempt.RequireAuthentication("card_1", ChallengeKind.Otp, 3, when);
                attempt.FailAuthentication(code, when);
            }
            else
            {
                attempt.Decline(code, when);
            }

            await store.SaveAsync(attempt, None);
        }

        await TryAsync(card, at.AddMinutes(-61), DeclineCodes.DoNotHonor);                   // before the window
        await TryAsync(card, at.AddMinutes(-60), DeclineCodes.DoNotHonor);                   // at its start
        await TryAsync(card, at.AddMinutes(-2), DeclineCodes.AuthenticationFailed, failedTheBanksCheck: true);
        await TryAsync(card, at.AddMinutes(-1), DeclineCodes.CustomerDeclined);              // the customer said no: not counted
        await TryAsync(card, at, DeclineCodes.InsufficientFunds);                            // at its end
        await TryAsync(card, at.AddSeconds(1), DeclineCodes.DoNotHonor);                     // after it
        await TryAsync(new PaymentInstrument(PaymentMethod.Card, "Mastercard ····" + label[^4..], "Mastercard", label[^4..], "IN"), at, DeclineCodes.DoNotHonor);   // another card

        Assert.Equal(3, await store.CountDeclinesAsync(PaymentMethod.Card, label, at.AddMinutes(-60), at, None));
        Assert.Equal(0, await store.CountDeclinesAsync(PaymentMethod.Upi, label, at.AddMinutes(-60), at, None));
    }

    [Fact]
    public async Task TwoGatewayInstancesPayingTheSameOrderAtOnce_ChargeItOnce()
    {
        await using var first = fixture.BuildServices(TimeProvider.System, Processor);
        await using var second = fixture.BuildServices(TimeProvider.System, Processor);

        for (var round = 0; round < 10; round++)
        {
            var order = await PostgresOrders.CreateAsync(first);

            var outcomes = await Task.WhenAll(Task.Run(() => TryPayAsync(first, order)), Task.Run(() => TryPayAsync(second, order)));

            // The second customer is turned away, or finds their attempt ended: the instances share locks and records.
            Assert.All(
                outcomes.OfType<GatewayRuleException>(),
                refusal => Assert.Contains(refusal.Code, new[] { "ORDER_NOT_PAYABLE", "ORDER_ALREADY_PAID", "PAYMENT_IN_PROGRESS" }));
            var attempts = await first.GetRequiredService<IPaymentAttemptStore>().ListForOrderAsync(order.OrderId, None);
            Assert.Single(attempts, attempt => attempt.WasCaptured);
            Assert.Equal(1, (await first.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None)).Count(line => line.Kind == EntryKinds.FiatReceived));
        }
    }

    [Fact]
    public async Task TwoGatewayInstancesStartingAtOnce_LeaveOneAttemptWaiting_AndEndTheOther()
    {
        await using var first = fixture.BuildServices(TimeProvider.System, Processor);
        await using var second = fixture.BuildServices(TimeProvider.System, Processor);
        var year = DateTime.UtcNow.Year + 2;

        for (var round = 0; round < 10; round++)
        {
            var order = await PostgresOrders.CreateAsync(first);

            await Task.WhenAll(
                Task.Run(() => first.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, new CardInput("4242 4242 4242 4242", 12, year, "737", null), None)),
                Task.Run(() => second.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, new CardInput("4242 4242 4242 4242", 12, year, "737", null), None)));

            // One live attempt per order: only the payment lock shared through the database keeps two instances from both starting.
            var attempts = await first.GetRequiredService<IPaymentAttemptStore>().ListForOrderAsync(order.OrderId, None);
            Assert.Equal(2, attempts.Count);
            Assert.Single(attempts, attempt => attempt.Status == PaymentAttemptStatus.AwaitingAuthentication);
            Assert.Single(attempts, attempt => attempt is { Status: PaymentAttemptStatus.Expired, DeclineCode: DeclineCodes.Superseded });
        }
    }

    [Fact]
    public async Task AnOrderAndItsAttempts_ReadWhileTheyAreBeingSaved_AreNeverHalfOldAndHalfNew()
    {
        // One gateway instance pays orders while another reads them without a lock, as a merchant polling its order or a
        // customer's page does. A read must never mix an order's row from before a save with its history from after it.
        await using var writer = fixture.BuildServices(TimeProvider.System, Processor);
        await using var reader = fixture.BuildServices(TimeProvider.System, Processor);
        var orders = reader.GetRequiredService<IOrderStore>();
        var attempts = reader.GetRequiredService<IPaymentAttemptStore>();
        var processor = writer.GetRequiredService<PaymentProcessor>();
        var reads = 0;

        for (var round = 0; round < 20; round++)
        {
            var order = await PostgresOrders.CreateAsync(writer);
            using var done = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    await orders.FindAsync(order.OrderId, None); // throws if the row and the history disagree
                    await attempts.ListForOrderAsync(order.OrderId, None);
                    Interlocked.Increment(ref reads);
                }
            })).ToList();

            await processor.PayWithTestUpiAsync(order.OrderId, None); // the attempt moves through its steps, then the order moves on in several saves
            await done.CancelAsync();
            await Task.WhenAll(readers);
        }

        Assert.True(reads > 20, "The readers hardly ran, so this proved nothing.");
    }

    [Fact]
    public async Task RejectedMoney_IsRefundedThroughTheProcessor_AfterTheReview()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var order = await PostgresOrders.CreateAsync(services, wallet: SandboxWalletScreening.HighRiskAddress);
        var paid = await services.GetRequiredService<PaymentProcessor>().PayWithTestUpiAsync(order.OrderId, None);
        Assert.True(paid.IsPaid);

        await ReviewAndReleaseAsync(services, order);

        Assert.Equal(OrderStatus.Refunded, (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!.Status);
        var stored = (await services.GetRequiredService<IPaymentAttemptStore>().FindAsync(paid.AttemptId, None))!;
        Assert.Equal((PaymentAttemptStatus.Refunded, PaymentIdentifiers.Refund(paid.AttemptId)), (stored.Status, stored.RefundId));
        var refund = Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(order.OrderId, None), line => line.Kind == EntryKinds.FiatRefunded);
        Assert.Equal((GatewayProcessorProvider.ProviderName, stored.RefundId), (refund.External!.Provider, refund.External.Id));
    }

    [Fact]
    public async Task ADayOfPaymentsAndARefund_ReconcilesCleanly_AgainstTheRealLedger()
    {
        // A day far from every other test's, so only this test's payments are in its report and its books.
        var time = new ManualTimeProvider(new DateTimeOffset(2033, 3, 10, 12, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var processor = services.GetRequiredService<PaymentProcessor>();
        var paid = await PostgresOrders.CreateAsync(services);
        await processor.PayWithTestUpiAsync(paid.OrderId, None);
        var held = await PostgresOrders.CreateAsync(services, wallet: SandboxWalletScreening.HighRiskAddress);
        await processor.PayWithTestUpiAsync(held.OrderId, None);
        await ReviewAndReleaseAsync(services, held);

        time.Advance(TimeSpan.FromHours(13)); // 06:30 IST the next day
        var runs = await services.GetRequiredService<ReconciliationService>().RunAsync(new DateOnly(2033, 3, 10), None);
        var run = Assert.Single(runs, entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.True(Assert.Single(runs, entry => entry.Provider == "sandbox-custody").Clean);       // and the crypto sent for the paid order matches too

        // Two payments and one refund, in the processor's own records and in the books.
        Assert.Equal((GatewayProcessorProvider.ProviderName, 3, 3, 3), (run.Provider, run.ReportLines, run.LedgerEntries, run.Matched));
        Assert.Empty(run.Discrepancies);
    }

    private static async Task ReviewAndReleaseAsync(ServiceProvider services, PaymentOrder order)
    {
        var reviews = services.GetRequiredService<ComplianceReviewService>();
        await reviews.ReviewAsync(order.OrderId, ReviewActionKind.Reject, "analyst-1", "Source of funds not explained.", null, None);
        await reviews.ReviewAsync(order.OrderId, ReviewActionKind.FreezeAndReport, "analyst-1", "Reported as suspicious.", "STR-2026-0001", None);
        await reviews.ReviewAsync(order.OrderId, ReviewActionKind.ReleaseForRefund, "analyst-1", "Release instructed in writing.", null, None);
    }

    private static async Task<Exception?> TryPayAsync(ServiceProvider instance, PaymentOrder order)
    {
        try
        {
            await instance.GetRequiredService<PaymentProcessor>().PayWithTestUpiAsync(order.OrderId, None);
            return null;
        }
        catch (GatewayRuleException exception)
        {
            return exception;
        }
    }
}
