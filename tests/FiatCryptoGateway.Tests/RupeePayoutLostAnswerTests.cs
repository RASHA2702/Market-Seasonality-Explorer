using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The payout network takes a payout of rupees and its answer is lost. The gateway records nothing then, so its next send carries the
/// same attempt number, and the network answers with the payout it has already taken, whatever account it is asked for by then. What the
/// gateway records has to be that payout, for the account it goes to.
/// </summary>
public sealed class RupeePayoutLostAnswerTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task APayoutTakenForTheFirstAccount_IsRecordedForIt_ThoughAPersonHasSinceSentItElsewhere()
    {
        await using var world = new RupeeWorld();
        var first = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await SentBackAsync(world);
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await LoseTheAnswerAsync(world, () => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "The bank asked for one more try.", None));

        var outcome = await Record.ExceptionAsync(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None));

        Assert.Equal([first.Display, first.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, first.DestinationId, 2), (payment.Status, payment.PayoutDestinationId, world.Network.PayoutCount));
        var refusal = Assert.IsType<GatewayRuleException>(outcome);
        Assert.Equal("PAYOUT_ALREADY_SENT", refusal.Code);
        Assert.Contains(first.Display, refusal.Message, StringComparison.Ordinal);
        Assert.Empty(payment.ReviewActions);                                           // what the person decided was not done

        // The bank sends that one back as well. Now the same decision sends a payout of its own, to the other account.
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, "PAYOUT_DESTINATION_REJECTED"), (payment.Status, payment.Events[^1].Reason));
        await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);

        Assert.Equal([first.Display, first.Display, second.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.Completed, second.DestinationId, 3), (payment.Status, payment.PayoutDestinationId, world.Network.PayoutCount));
        Assert.Equal(ReviewActionKind.RedirectPayout, Assert.Single(payment.ReviewActions).Kind);
    }

    [Fact]
    public async Task APayoutTheGatewaySentItself_IsRecordedForTheAccountItWentTo_ThoughTheMerchantHasWithdrawnItSince()
    {
        await using var world = new RupeeWorld();
        var withdrawn = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await LoseTheAnswerAsync(world, () => world.PayAsync(payment));
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, withdrawn.DestinationId, None);
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await world.ProcessAsync(payment);
        Assert.Equal((CryptoPaymentStatus.Sold, 1), (payment.Status, world.NetworkSwitch.Requests.Count)); // asking again could pay into a withdrawn account

        var outcome = await Record.ExceptionAsync(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant withdrew its account.", None));

        Assert.Equal([withdrawn.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, withdrawn.DestinationId), (payment.Status, payment.PayoutDestinationId));
        var refusal = Assert.IsType<GatewayRuleException>(outcome);
        Assert.Equal("PAYOUT_ALREADY_SENT", refusal.Code);
        Assert.Contains(withdrawn.Display, refusal.Message, StringComparison.Ordinal);
        Assert.Empty(payment.ReviewActions);

        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        Assert.Equal((CryptoPaymentStatus.Completed, 1), (payment.Status, world.Network.PayoutCount));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        var balances = LedgerBalances.Compute(await world.EntriesAsync(payment));
        Assert.Equal(0m, balances.Where(balance => balance.Account == "liabilities:payable_to_merchants").Sum(balance => balance.DebitMinusCredit));
    }

    [Fact]
    public async Task APayoutTakenForTheNewAccount_IsRecordedForIt_WhenAPersonThenSendsItToTheFirstAgain()
    {
        await using var world = new RupeeWorld();
        var first = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await SentBackAsync(world);
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await LoseTheAnswerAsync(world, () => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None));

        var outcome = await Record.ExceptionAsync(() => Reviews(world).RetryPayoutAsync(payment.PaymentId, "supervisor", "The bank asked for one more try.", None));

        Assert.Equal([first.Display, second.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, second.DestinationId, 2), (payment.Status, payment.PayoutDestinationId, world.Network.PayoutCount));
        var refusal = Assert.IsType<GatewayRuleException>(outcome);
        Assert.Equal("PAYOUT_ALREADY_SENT", refusal.Code);
        Assert.Contains(second.Display, refusal.Message, StringComparison.Ordinal);
        Assert.Empty(payment.ReviewActions);
    }

    [Fact]
    public async Task APayoutTakenForTheNewAccount_IsRecordedForIt_WhenTheGatewayThenSendsItToTheFirst()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        world.NetworkSwitch.SendDown = true;
        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));     // sold, and the first send never reached the network
        world.NetworkSwitch.SendDown = false;
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await LoseTheAnswerAsync(world, () => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant has a new account.", None));

        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal([second.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, second.DestinationId, 1), (payment.Status, payment.PayoutDestinationId, world.Network.PayoutCount));
    }

    [Fact]
    public async Task TheSameDecisionMadeAgain_FindsThePayoutThatWasTaken_AndIsRecordedWithIt()
    {
        await using var world = new RupeeWorld();
        var first = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await SentBackAsync(world);
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await LoseTheAnswerAsync(world, () => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None));
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 1, 0), (payment.Status, payment.PayoutAttempts, payment.ReviewActions.Count));

        await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None);

        Assert.Equal([first.Display, second.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, second.DestinationId, 2), (payment.Status, payment.PayoutDestinationId, world.Network.PayoutCount));
        Assert.Equal(ReviewActionKind.RedirectPayout, Assert.Single(payment.ReviewActions).Kind);
    }

    [Fact]
    public async Task APayoutFoundOnItsWayToAnAccountWithdrawnSince_IsRecordedForIt_ButTheNextOneIsNotSentThere()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:RupeeSettlement:PayoutRetryMinutes"] = "1" });
        var first = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await SentBackAsync(world);
        var withdrawn = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await LoseTheAnswerAsync(world, () => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None));
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, withdrawn.DestinationId, None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(
            () => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "The merchant wants the first account after all.", None));

        Assert.Equal("PAYOUT_ALREADY_SENT", refusal.Code);
        Assert.Equal([first.Display, withdrawn.Display], OnRecord(payment));
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, first.DestinationId), (payment.Status, payment.PayoutDestinationId));

        // It fails for a reason that can pass, so the gateway sends the rupees again by itself, and not to the withdrawn account.
        world.NetworkSwitch.FailEverythingWith = "NETWORK_UNAVAILABLE";
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.Payments.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.PayoutFailed, payment.Status);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal([first.Display, withdrawn.Display, first.Display], PaidByTheNetwork(world));
        Assert.Equal(PaidByTheNetwork(world), OnRecord(payment));
    }

    [Fact]
    public async Task AnAccountWithdrawnAndRegisteredAgain_IsTheSameToTheNetwork_SoTheDecisionIsCarriedOut()
    {
        await using var world = new RupeeWorld();
        var withdrawn = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await LoseTheAnswerAsync(world, () => world.PayAsync(payment));
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, withdrawn.DestinationId, None);
        var again = await world.UseBankAccountAsync();
        Assert.NotEqual(withdrawn.DestinationId, again.DestinationId);

        await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant registered its account again.", None);

        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, again.DestinationId, 1), (payment.Status, payment.PayoutDestinationId, world.Network.PayoutCount));
        Assert.Equal([again.Display], OnRecord(payment));
        Assert.Equal(ReviewActionKind.RedirectPayout, Assert.Single(payment.ReviewActions).Kind);
    }

    [Fact]
    public async Task APayoutHeldForAnotherMerchantsAccount_IsNeverRecorded()
    {
        await using var world = new RupeeWorld();
        var account = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var (others, _) = await world.Destinations.RegisterBankAccountAsync(
            "client-b", "Another Merchant", SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.TestIfsc, null, None);
        var payment = await world.CreateAsync(10_000m);
        world.NetworkSwitch.AnswerNames = others.Reference;

        var gateway = await Assert.ThrowsAsync<GatewayRuleException>(() => world.PayAsync(payment));
        Assert.Equal(("PAYOUT_MISMATCH", CryptoPaymentStatus.Sold, 0), (gateway.Code, payment.Status, payment.PayoutAttempts));

        world.NetworkSwitch.AnswerNames = null;                                        // the partner has put it right
        await world.Payments.ProcessPendingAsync(None);
        Assert.Equal([account.Display], OnRecord(payment));
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);                                             // the bank sends it back, so a person decides
        world.NetworkSwitch.AnswerNames = others.Reference;

        var person = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", None));

        Assert.Equal(("PAYOUT_MISMATCH", CryptoPaymentStatus.PayoutFailed, 1), (person.Code, payment.Status, payment.PayoutAttempts));
        Assert.Matches("UTR[0-9A-F]{12}", person.Message);                              // the payout to ask the partner about
        Assert.DoesNotContain(others.Display, person.Message, StringComparison.Ordinal);
        Assert.Empty(payment.ReviewActions);
        Assert.Equal(account.DestinationId, payment.PayoutDestinationId);
    }

    [Theory]
    [InlineData(true)]                                                                 // the network took the payout, and its answer was lost
    [InlineData(false)]                                                                // it never heard of the payout; the gateway cannot tell
    public async Task APersonWhosePayoutGotNoAnswer_IsToldOnlyWhatIsKnown_AndTheLogKeepsWhoDecidedWhat(bool taken)
    {
        var log = new LogSink();
        await using var world = new RupeeWorld(configure: services =>
            services.AddSingleton<ILogger<CryptoPaymentReviewService>>(new CapturingLogger<CryptoPaymentReviewService>(log)));
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await SentBackAsync(world);
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        (world.NetworkSwitch.LoseAnswers, world.NetworkSwitch.SendDown) = (taken, !taken);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(
            () => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "Asha Rao rang from the new account.", None));

        Assert.Equal("PAYOUT_NETWORK_UNAVAILABLE", refusal.Code);
        Assert.Equal(
            "The payout network did not confirm the payout, and nothing was recorded. The network may still have taken it. " +
            "Try again shortly: a payout it took is found, not sent twice.",
            refusal.Message);
        Assert.Equal((taken ? 2 : 1, 1, 0), (world.Network.PayoutCount, payment.PayoutAttempts, payment.ReviewActions.Count));
        AssertTheLogNamesTheRedirect(log, payment, second, "System.TimeoutException");
    }

    [Fact]
    public async Task AReviewerWhoLeavesBeforeTheAnswer_IsInTheLogToo_ForThePayoutCanBeOnItsWay()
    {
        var log = new LogSink();
        await using var world = new RupeeWorld(configure: services =>
            services.AddSingleton<ILogger<CryptoPaymentReviewService>>(new CapturingLogger<CryptoPaymentReviewService>(log)));
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await SentBackAsync(world);
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        using var officer = new CancellationTokenSource();
        (world.NetworkSwitch.LoseAnswers, world.NetworkSwitch.Failure) = (true, Failures.GivenUpBy(officer));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "Asha Rao rang from the new account.", officer.Token));

        Assert.Equal((2, 1, 0), (world.Network.PayoutCount, payment.PayoutAttempts, payment.ReviewActions.Count));
        AssertTheLogNamesTheRedirect(log, payment, second, "System.OperationCanceledException");
    }

    [Fact]
    public async Task APayoutFoundForAnotherAccount_IsWrittenToTheLog()
    {
        var log = new LogSink();
        await using var world = new RupeeWorld(configure: services =>
            services.AddSingleton<ILogger<CryptoPaymentService>>(new CapturingLogger<CryptoPaymentService>(log)));
        var first = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await LoseTheAnswerAsync(world, () => world.PayAsync(payment));
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        Assert.DoesNotContain(log.Lines, line => line.Contains("had already taken", StringComparison.Ordinal));

        await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant has a new account.", None));

        var line = Assert.Single(log.Lines, line => line.Contains("had already taken", StringComparison.Ordinal));
        Assert.StartsWith("Warning: ", line, StringComparison.Ordinal);
        Assert.Contains($"attempt 1 for crypto payment {payment.PaymentId}, for destination {first.DestinationId} and not for {second.DestinationId}", line, StringComparison.Ordinal);
    }

    // ---- helpers ----

    /// <summary>
    /// The accounts the network pays, one for each payout it took, in order: it takes each attempt once, for the account it was first
    /// asked for. (Every test here has one payment.)
    /// </summary>
    private static IReadOnlyList<string> PaidByTheNetwork(RupeeWorld world) =>
        [.. world.NetworkSwitch.Requests.GroupBy(request => request.Attempt).Select(attempt => attempt.First().DestinationLabel)];

    private static IEnumerable<string> OnRecord(CryptoPaymentOrder payment) => payment.Payouts.Select(payout => payout.DestinationLabel);

    /// <summary>The log's one line says who decided what, for which account, and why there is no answer.</summary>
    private static void AssertTheLogNamesTheRedirect(LogSink log, CryptoPaymentOrder payment, PayoutDestination account, string error)
    {
        var line = Assert.Single(log.Lines);
        Assert.StartsWith(
            $"Warning: Reviewer officer decided RedirectPayout on crypto payment {payment.PaymentId}, but the payout network did not confirm payout attempt 2 " +
            $"to destination {account.DestinationId}. Nothing was recorded; the network may still have taken it. {error}",
            line,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Asha", line, StringComparison.Ordinal);                 // what a person writes can name a customer
    }

    /// <summary>A payment whose first payout, to the account in use, was sent back by the bank: it waits for a person.</summary>
    private static async Task<CryptoPaymentOrder> SentBackAsync(RupeeWorld world)
    {
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, "PAYOUT_DESTINATION_REJECTED"), (payment.Status, payment.Events[^1].Reason));
        return payment;
    }

    /// <summary>Runs <paramref name="send"/> while the network takes what it is sent and its answers are lost.</summary>
    private static async Task LoseTheAnswerAsync(RupeeWorld world, Func<Task> send)
    {
        var taken = world.Network.PayoutCount;
        world.NetworkSwitch.LoseAnswers = true;
        Assert.NotNull(await Record.ExceptionAsync(send));
        world.NetworkSwitch.LoseAnswers = false;
        Assert.Equal(taken + 1, world.Network.PayoutCount);
    }

    private static CryptoPaymentReviewService Reviews(RupeeWorld world) => world.Services.GetRequiredService<CryptoPaymentReviewService>();
}
