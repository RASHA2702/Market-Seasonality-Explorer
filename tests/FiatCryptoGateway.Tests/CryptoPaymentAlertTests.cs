using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>What the alert check finds among payments in crypto, with the clock moved on and the custody partner made to fail.</summary>
public sealed partial class CryptoPaymentServiceTests
{
    // ---- held for a person ----

    [Fact]
    public async Task AHeldPayment_IsReportedOnceItHasWaitedLong_AndAsUrgentOncePastTheLimit()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        var id = payment.PaymentId.ToString("N");
        var shortId = Short(payment);
        Assert.Empty(await CryptoProblemsAsync());

        _time.Advance(TimeSpan.FromHours(18) - TimeSpan.FromSeconds(1));
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromSeconds(1));
        var due = Assert.Single(await CryptoProblemsAsync());
        Assert.Equal(($"crypto:held:{id}:due", AlertSeverity.Warning), (due.Key, due.Severity));
        Assert.Equal($"Held payment in crypto {shortId} for client-a has waited 18 hours; the limit is 24 hours.", due.Text);

        _time.Advance(TimeSpan.FromHours(6));                                       // exactly at the limit: not yet overdue
        Assert.Equal(($"crypto:held:{id}:due", "Held payment in crypto " + shortId + " for client-a has waited 24 hours; the limit is 24 hours."), SingleKeyAndText(await CryptoProblemsAsync()));
        _time.Advance(TimeSpan.FromSeconds(1));
        var overdue = Assert.Single(await CryptoProblemsAsync());
        Assert.Equal(($"crypto:held:{id}:overdue", AlertSeverity.Urgent), (overdue.Key, overdue.Severity));
        Assert.Equal($"Held payment in crypto {shortId} for client-a has waited 24 hours, past the 24-hour limit.", overdue.Text);
        AssertNoDetails(overdue.Text, payment);

        await Reviews.ReviewAsync(payment.PaymentId, ReviewActionKind.Approve, "officer", "Checked.", null, None);
        Assert.Empty(await CryptoProblemsAsync());
    }

    // ---- the sweep cannot move a payment on ----

    [Fact]
    public async Task AnApprovedPaymentThatCannotBePaidOut_IsReportedUrgently_UntilItIsPaid()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment);
        Chain.Mine(Required);
        Flaky.FailSettlement = true;
        await Service.ProcessPendingAsync(None);                                    // screened and approved, then the custody partner does not answer
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);

        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(1));
        var problem = Assert.Single(await CryptoProblemsAsync());

        Assert.Equal(($"crypto:stuck:{payment.PaymentId:N}:payout", AlertSeverity.Urgent), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Payment {Short(payment)} (client-a) was paid in crypto and approved, and the merchant fell due to be paid 30 minutes ago, but has not been paid. The gateway keeps trying.",
            problem.Text);
        AssertNoDetails(problem.Text, payment);

        Flaky.FailSettlement = false;
        await Service.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
        Assert.Empty(await CryptoProblemsAsync());
    }

    [Fact]
    public async Task APaymentWaitingForTheDayItsMerchantFallsDue_IsNotStuck_UntilThatDayHasPassedForTheUsualTime()
    {
        var waiting = CryptoFixtures.ReadyToSettle();                                // approved three minutes after it was made
        waiting.ScheduleSettlement(Fixtures.Start.AddDays(2), Fixtures.Start.AddMinutes(3));
        await Store.AddAsync(waiting, None);

        _time.Advance(TimeSpan.FromDays(1));                                         // a day after the approval: well past the usual time, and nothing is wrong
        Assert.Empty(await CryptoProblemsAsync());

        _time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(29));              // the merchant's day has come, and 29 minutes of it have gone
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(1));
        var problem = Assert.Single(await CryptoProblemsAsync());

        Assert.Equal(($"crypto:stuck:{waiting.PaymentId:N}:payout", AlertSeverity.Urgent), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Payment {Short(waiting)} (client-a) was paid in crypto and approved, and the merchant fell due to be paid 30 minutes ago, but has not been paid. The gateway keeps trying.",
            problem.Text);
        AssertNoDetails(problem.Text, waiting);
    }

    [Fact]
    public async Task AnApprovedPaymentWithNoDayFixedForItsMerchantYet_IsCountedFromItsApproval()
    {
        var approved = CryptoFixtures.ReadyToSettle();                               // approved at 12:03, the sweep has not looked at it since
        await Store.AddAsync(approved, None);

        _time.Advance(TimeSpan.FromMinutes(32));                                     // 29 minutes after the approval
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(1));

        var problem = Assert.Single(await CryptoProblemsAsync());
        Assert.Equal(($"crypto:stuck:{approved.PaymentId:N}:payout", AlertSeverity.Urgent), (problem.Key, problem.Severity));
    }

    [Fact]
    public async Task ADepositThatCannotBeScreened_IsReportedUrgently()
    {
        // Screening answers "unavailable" rather than failing, so the sweep does not leave a payment here by itself; this is one
        // that was left in the received state (the database was down between two steps, say).
        var stuck = CryptoFixtures.Received();
        await Store.AddAsync(stuck, None);
        Assert.Equal(CryptoPaymentStatus.Received, stuck.Status);

        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(3));                                     // the payment reached this state two minutes after it was made
        var problem = Assert.Single(await CryptoProblemsAsync());

        Assert.Equal((AlertSeverity.Urgent, $"crypto:stuck:{stuck.PaymentId:N}:screening"), (problem.Severity, problem.Key));
        Assert.Equal(
            $"The crypto for payment {Short(stuck)} (client-a) was received 30 minutes ago, and the gateway has not been able to screen it. It keeps trying.",
            problem.Text);
        AssertNoDetails(problem.Text, stuck);
    }

    [Fact]
    public async Task ARefundThatCannotBeSent_IsReportedUrgently_AndOneTooSmallToSendAsAWarning()
    {
        var refundable = await CreateAsync(10_000m);
        var dust = await CreateAsync(10_000m);
        await SendDepositAsync(refundable, new Money(100m, Usdc));                  // the wrong amount, and worth sending back
        await SendDepositAsync(dust, new Money(1.5m, Usdc));                        // worth exactly what the network charges (1.5 USDC), so nothing would be left
        Chain.Mine(Required);
        Flaky.FailRefund = true;
        await Service.ProcessPendingAsync(None);
        Assert.Equal((CryptoPaymentStatus.RefundPending, CryptoPaymentStatus.RefundPending), (refundable.Status, dust.Status));

        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(1));
        var problems = (await CryptoProblemsAsync()).ToDictionary(problem => problem.Key);

        Assert.Equal(2, problems.Count);
        var urgent = problems[$"crypto:refund:{refundable.PaymentId:N}"];
        Assert.Equal(AlertSeverity.Urgent, urgent.Severity);
        Assert.Equal($"The refund for payment {Short(refundable)} (client-a) has not gone out for 30 minutes. The gateway keeps trying.", urgent.Text);
        var small = problems[$"crypto:dust:{dust.PaymentId:N}"];
        Assert.Equal(AlertSeverity.Warning, small.Severity);
        Assert.Equal(
            $"The refund for payment {Short(dust)} (client-a) has waited 30 minutes: it is worth less than what the network charges to send it, so nothing is sent until a person decides.",
            small.Text);
        AssertNoDetails(urgent.Text, refundable);
        AssertNoDetails(small.Text, dust);

        Flaky.FailRefund = false;
        await Service.ProcessPendingAsync(None);
        Assert.Equal((CryptoPaymentStatus.Refunded, CryptoPaymentStatus.RefundPending), (refundable.Status, dust.Status));
        Assert.Equal([$"crypto:dust:{dust.PaymentId:N}"], (await CryptoProblemsAsync()).Select(problem => problem.Key));  // only the one nobody can send is left
    }

    // ---- a transfer that does not confirm ----

    [Fact]
    public async Task ATransferWithTooFewConfirmations_IsReportedAfterTheSetting_AndSoIsAPayoutThatStaysUnconfirmed()
    {
        var paid = await CreateAsync(10_000m);
        await SendDepositAsync(paid);
        Chain.Mine(Required);
        await Service.ProcessAsync(paid.PaymentId, None);                           // paid out; the payout has no blocks yet
        var waiting = await CreateAsync(10_000m);
        await SendDepositAsync(waiting);
        await Service.ProcessAsync(waiting.PaymentId, None);                        // seen, without blocks
        Assert.Equal((CryptoPaymentStatus.SettlementSent, CryptoPaymentStatus.Confirming), (paid.Status, waiting.Status));

        _time.Advance(TimeSpan.FromMinutes(119));
        Assert.Empty(await CryptoProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(1));
        var problems = (await CryptoProblemsAsync()).ToDictionary(problem => problem.Key);

        Assert.Equal(2, problems.Count);
        var deposit = problems[$"crypto:deposit:{waiting.PaymentId:N}"];
        Assert.Equal(AlertSeverity.Warning, deposit.Severity);
        Assert.Equal(
            $"The transfer for payment {Short(waiting)} (client-a) has had too few confirmations for 2 hours. It may have been dropped or replaced on the network.",
            deposit.Text);
        var payout = problems[$"crypto:payout:{paid.PaymentId:N}"];
        Assert.Equal(AlertSeverity.Warning, payout.Severity);
        Assert.Equal(
            $"The payout to client-a for payment {Short(paid)} has had too few confirmations for 2 hours. It may have been dropped or replaced on the network.",
            payout.Text);
        AssertNoDetails(deposit.Text, waiting);
        AssertNoDetails(payout.Text, paid);

        Chain.Mine(Required);                                                       // the blocks come after all
        await Service.ProcessPendingAsync(None);
        Assert.Empty(await CryptoProblemsAsync());
    }

    [Fact]
    public async Task APaymentWaitingForItsCustomer_OrDone_OrExpired_RaisesNothing()
    {
        await CreateAsync(10_000m);                                                 // the customer has not paid yet
        var expired = await CreateAsync(10_000m);
        var completed = await PayInFullAsync(10_000m);
        _time.Advance(TimeSpan.FromMinutes(31));                                    // past the payment window
        await Service.ProcessPendingAsync(None);
        Assert.Equal((CryptoPaymentStatus.Expired, CryptoPaymentStatus.Completed), (expired.Status, completed.Status));

        _time.Advance(TimeSpan.FromDays(3));

        Assert.Empty(await CryptoProblemsAsync());
    }

    [Fact]
    public async Task NoMoreThan200PaymentsOfAKind_AreNamed_TheLongestWaitingFirst()
    {
        var all = new List<CryptoPaymentOrder>();
        for (var index = 0; index < 201; index++)
        {
            var payment = await CreateAsync(1_000m);
            await SendDepositAsync(payment);
            await Service.ProcessAsync(payment.PaymentId, None);                    // seen, without blocks
            all.Add(payment);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        _time.Advance(TimeSpan.FromHours(3));
        var problems = await CryptoProblemsAsync();

        Assert.Equal(200, problems.Count);
        Assert.DoesNotContain(problems, problem => problem.Key == $"crypto:deposit:{all[^1].PaymentId:N}");   // the newest is the one left out
        Assert.Contains(problems, problem => problem.Key == $"crypto:deposit:{all[0].PaymentId:N}");
    }

    [Fact]
    public async Task APaymentThatMovedOnSinceTheListWasMade_IsNotReported()
    {
        var completed = await PayInFullAsync(10_000m);
        var checks = new CryptoPaymentAlertChecks(
            new StaleList(Store, [completed.PaymentId]),           // names a completed payment under every status it is asked about
            Reviews,
            _services.GetRequiredService<ICustodyProvider>(),
            _services.GetRequiredService<IOptions<AlertOptions>>(),
            _services.GetRequiredService<IOptions<ComplianceOptions>>(),
            _services.GetRequiredService<IOptions<RupeeSettlementOptions>>(),
            _time);
        _time.Advance(TimeSpan.FromDays(3));

        var problems = await checks.FindAsync(None);

        Assert.Equal(CryptoPaymentStatus.Completed, completed.Status);
        Assert.Empty(problems);
    }

    [Fact]
    public async Task TheCryptoProblems_AreAddedToTheOnesTheGatewayAlreadyFinds()
    {
        var payment = await HeldAsync(SandboxWalletScreening.HighRiskAddress);
        _time.Advance(TimeSpan.FromHours(19));

        var all = await _services.GetRequiredService<AlertChecks>().FindAsync(None);
        var viaTheSource = await _services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(all, problem => problem.Key == $"crypto:held:{payment.PaymentId:N}:due");
        Assert.Equal(all.Select(problem => problem.Key), viaTheSource.Select(problem => problem.Key));
    }

    // ---- helpers ----

    private FlakyDeposits Flaky => _services.GetRequiredService<FlakyDeposits>();

    private async Task<IReadOnlyList<AlertProblem>> CryptoProblemsAsync() =>
        [.. (await _services.GetRequiredService<AlertChecks>().FindAsync(None)).Where(problem => problem.Key.StartsWith("crypto:", StringComparison.Ordinal))];

    private static string Short(CryptoPaymentOrder payment) => payment.PaymentId.ToString("N")[..8].ToUpperInvariant();

    private static (string Key, string Text) SingleKeyAndText(IReadOnlyList<AlertProblem> problems)
    {
        var problem = Assert.Single(problems);
        return (problem.Key, problem.Text);
    }

    /// <summary>An alert carries no customer, no wallet and no address: only a short ID, the merchant and times.</summary>
    private static void AssertNoDetails(string text, CryptoPaymentOrder payment)
    {
        Assert.DoesNotContain(SandboxCustomerDirectory.Verified, text, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.DepositAddress!, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Payer, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Merchant, text, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.PaymentId.ToString("N"), text, StringComparison.Ordinal);
    }
}
