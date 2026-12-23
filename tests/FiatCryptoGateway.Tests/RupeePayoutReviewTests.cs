using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Payouts of rupees that the gateway will not send by itself, and a person's decisions on them: send again, or send to the
/// merchant's account in use now. Through the real services and the simulated partners.
/// </summary>
public sealed class RupeePayoutReviewTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task APayoutTheBankSentBack_WaitsForAPerson_AndGoesToTheMerchantsNewAccountWhenRedirected()
    {
        await using var world = new RupeeWorld();
        var closed = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);                                             // the bank sends it back
        var replacement = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);

        var item = Assert.Single(await Reviews(world).GetPayoutQueueAsync(None));
        Assert.Equal((payment.PaymentId, CryptoPayoutProblems.RetriesStopped), (item.Payment.PaymentId, item.Problem));
        Assert.Equal((closed.DestinationId, replacement.DestinationId), (item.Destination!.DestinationId, item.MerchantsCurrent!.DestinationId));
        Assert.Equal(world.Time.GetUtcNow(), item.WaitingSince + item.Waiting);

        var redirected = await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The first account was closed.", None);

        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, replacement.DestinationId, 2), (redirected.Status, redirected.PayoutDestinationId, redirected.PayoutAttempts));
        Assert.Equal(replacement.Display, redirected.Payout!.DestinationLabel);
        Assert.Equal(closed.Display, redirected.Payouts[0].DestinationLabel);
        var action = Assert.Single(redirected.ReviewActions);
        Assert.Equal((ReviewActionKind.RedirectPayout, "officer", "The first account was closed."), (action.Kind, action.Reviewer, action.Reason));
        Assert.Empty(await Reviews(world).GetPayoutQueueAsync(None));
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        var balances = LedgerBalances.Compute(await world.EntriesAsync(payment));
        Assert.Equal(0m, balances.Where(balance => balance.Account == "liabilities:payable_to_merchants").Sum(balance => balance.DebitMinusCredit));
    }

    [Fact]
    public async Task EachDecision_IsKeptAfterTheOnesBefore()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);                                             // the bank sends it back
        await Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "The bank asked for one more try.", None);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);                                             // and sends it back again
        var replacement = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);

        await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "supervisor", "The first account is closed for good.", None);

        Assert.Equal([(1, ReviewActionKind.RetryPayout, "officer"), (2, ReviewActionKind.RedirectPayout, "supervisor")],
            payment.ReviewActions.Select(action => (action.Sequence, action.Kind, action.Reviewer)));
        Assert.Equal((3, replacement.DestinationId), (payment.PayoutAttempts, payment.PayoutDestinationId));
    }

    [Fact]
    public async Task ASoldPaymentWhoseAccountWasWithdrawn_IsListed_AndSentToTheAccountInUse()
    {
        await using var world = new RupeeWorld();
        var withdrawn = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, withdrawn.DestinationId, None);
        var inUse = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await world.PayAsync(payment);
        Assert.Equal(CryptoPaymentStatus.Sold, payment.Status);

        var item = Assert.Single(await Reviews(world).GetPayoutQueueAsync(None));
        Assert.Equal((CryptoPayoutProblems.DestinationWithdrawn, PayoutDestinationStatus.Disabled, inUse.DestinationId),
            (item.Problem, item.Destination!.Status, item.MerchantsCurrent!.DestinationId));

        await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant withdrew its first account.", None);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);

        Assert.Equal((CryptoPaymentStatus.Completed, inUse.Display, 1), (payment.Status, payment.Payout!.DestinationLabel, payment.PayoutAttempts));
    }

    [Fact]
    public async Task AFailedPayout_IsSentAgainByAPerson_ToTheSameAccount()
    {
        await using var world = new RupeeWorld();
        var upi = await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, "PAYOUT_DESTINATION_REJECTED"), (payment.Status, payment.Events[^1].Reason));
        Assert.Equal(CryptoPayoutProblems.RetriesStopped, Assert.Single(await Reviews(world).GetPayoutQueueAsync(None)).Problem);
        world.NetworkSwitch.FailEverythingWith = null;                                // the merchant's bank has mended the account

        var retried = await Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "The bank says the account works again.", None);

        Assert.Equal((CryptoPaymentStatus.Completed, upi.DestinationId, 2), (retried.Status, retried.PayoutDestinationId, retried.PayoutAttempts));
        Assert.Equal([upi.Display, upi.Display], retried.Payouts.Select(payout => payout.DestinationLabel));
        Assert.Equal(ReviewActionKind.RetryPayout, Assert.Single(retried.ReviewActions).Kind);
        Assert.Contains(retried.Events, step => step.Reason == "PAYOUT_RETRIED");
    }

    [Fact]
    public async Task APayoutOutOfAttempts_IsListed_ButOneTheGatewayStillRetries_IsNot()
    {
        await using var world = new RupeeWorld(new()
        {
            ["Gateway:RupeeSettlement:MaximumPayoutAttempts"] = "2",
            ["Gateway:RupeeSettlement:PayoutRetryMinutes"] = "1",
        });
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "NETWORK_UNAVAILABLE";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);

        Assert.Empty(await Reviews(world).GetPayoutQueueAsync(None));                // one attempt left: the gateway will try again
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.Payments.ProcessPendingAsync(None);
        var item = Assert.Single(await Reviews(world).GetPayoutQueueAsync(None));

        Assert.Equal((CryptoPayoutProblems.RetriesStopped, 2, "PAYOUT_NETWORK_UNAVAILABLE"), (item.Problem, item.Payment.PayoutAttempts, item.Payment.Events[^1].Reason));
    }

    [Fact]
    public async Task ThePayoutsWaitingForAPerson_AreListedLongestWaitingFirst()
    {
        await using var world = new RupeeWorld();
        var withdrawn = await world.UseBankAccountAsync();
        var sold = await world.CreateAsync(10_000m);
        var upi = await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var returned = await world.CreateAsync(10_000m);
        await world.PayAsync(returned);                                               // over UPI: sent back at once
        world.Time.Advance(TimeSpan.FromMinutes(5));
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, withdrawn.DestinationId, None);
        await world.PayAsync(sold);                                                    // sold, five minutes later, with nowhere to go
        world.Time.Advance(TimeSpan.FromMinutes(5));

        var queue = await Reviews(world).GetPayoutQueueAsync(None);

        Assert.Equal([returned.PaymentId, sold.PaymentId], queue.Select(item => item.Payment.PaymentId));
        Assert.Equal([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5)], queue.Select(item => item.Waiting));
        Assert.Equal([CryptoPayoutProblems.RetriesStopped, CryptoPayoutProblems.DestinationWithdrawn], queue.Select(item => item.Problem));
        Assert.Equal(upi.DestinationId, queue[0].MerchantsCurrent!.DestinationId);      // a UPI payout can go only to a UPI address
        Assert.Null(queue[1].MerchantsCurrent);                                        // the merchant has no bank account in use now
    }

    [Fact]
    public async Task APaymentTheGatewayIsStillSending_IsNotListed()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        world.NetworkSwitch.SendDown = true;
        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));
        Assert.Equal(CryptoPaymentStatus.Sold, payment.Status);

        Assert.Empty(await Reviews(world).GetPayoutQueueAsync(None));
    }

    [Fact]
    public async Task ARedirect_NeedsAnotherDestinationOfTheRightKindInUse_AndRecordsNothingOtherwise()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await world.CreateAsync(200_000m);                               // IMPS, so it has to go to a bank account
        await world.UseUpiAddressAsync();
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);

        var same = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "Elsewhere.", None));
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, bank.DestinationId, None);
        var none = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "Elsewhere.", None));

        Assert.Equal("SAME_PAYOUT_DESTINATION", same.Code);
        Assert.Equal("NO_PAYOUT_DESTINATION", none.Code);                              // the UPI address is the wrong kind
        Assert.Contains("bank account", none.Message, StringComparison.Ordinal);
        Assert.Empty(payment.ReviewActions);
        Assert.Equal((1, 1, bank.DestinationId), (world.NetworkSwitch.Requests.Count, payment.PayoutAttempts, payment.PayoutDestinationId));
    }

    [Fact]
    public async Task ARedirect_WaitsUntilTheMerchantsNewAccountHasCooledOff()
    {
        // The cooling-off period protects a merchant whose login was taken over: money is not sent to an account added minutes ago.
        await using var world = new RupeeWorld(new() { ["Gateway:Payouts:CoolingOffHours"] = "24" });
        var (first, _) = await world.Destinations.RegisterBankAccountAsync(
            RupeeWorld.Client, RupeeWorld.MerchantName, SandboxBeneficiaries.BankPayoutReturned, SandboxBeneficiaries.TestIfsc, null, None);
        world.Time.Advance(TimeSpan.FromHours(24));
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);                                             // the bank sends it back
        var (second, _) = await world.Destinations.RegisterBankAccountAsync(
            RupeeWorld.Client, RupeeWorld.MerchantName, SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.TestIfsc, null, None);

        Assert.Equal(first.DestinationId, Assert.Single(await Reviews(world).GetPayoutQueueAsync(None)).MerchantsCurrent!.DestinationId);
        var early = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "Elsewhere.", None));
        Assert.Equal(("SAME_PAYOUT_DESTINATION", 1), (early.Code, world.NetworkSwitch.Requests.Count));

        world.Time.Advance(TimeSpan.FromHours(24));
        await Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant's new account is in use now.", None);

        Assert.Equal((second.DestinationId, 2, CryptoPaymentStatus.PayoutInitiated), (payment.PayoutDestinationId, payment.PayoutAttempts, payment.Status));
    }

    [Fact]
    public async Task SendingAgainToAWithdrawnAccount_IsRefused_AndNothingIsSentOrRecorded()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, bank.DestinationId, None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", None));

        Assert.Equal("PAYOUT_DESTINATION_NOT_USABLE", refusal.Code);
        Assert.Equal(CryptoPayoutProblems.DestinationWithdrawn, Assert.Single(await Reviews(world).GetPayoutQueueAsync(None)).Problem);
        Assert.Empty(payment.ReviewActions);
        Assert.Equal((1, CryptoPaymentStatus.PayoutFailed), (world.NetworkSwitch.Requests.Count, payment.Status));
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task WhenTheNetworkCannotBeReached_ADecisionSendsAndRecordsNothing_AndCanBeMadeAgain(Type error)
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.NetworkSwitch.FailEverythingWith = null;
        world.NetworkSwitch.SendDown = true;
        world.NetworkSwitch.Failure = Failures.Of(error);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", None));

        Assert.Equal("PAYOUT_NETWORK_UNAVAILABLE", refusal.Code);
        Assert.Empty(payment.ReviewActions);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 1), (payment.Status, payment.PayoutAttempts));
        world.NetworkSwitch.SendDown = false;
        await Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again, now that the network is back.", None);
        Assert.Equal((CryptoPaymentStatus.Completed, 1), (payment.Status, payment.ReviewActions.Count));
    }

    [Fact]
    public async Task ARefusalWhileThePayoutIsSent_ReachesThePersonAsItIs_AndIsNotTakenForAnOutage()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.NetworkSwitch.SendDown = true;
        world.NetworkSwitch.Failure = () => new GatewayRuleException("NETWORK_SAYS_NO", "The network refuses this payout.");

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", None));

        Assert.Equal("NETWORK_SAYS_NO", refusal.Code);
        Assert.Empty(payment.ReviewActions);
    }

    [Fact]
    public async Task ADecisionGivenUpWhileTheNetworkIsAsked_IsNotRecorded_AndCanBeMadeAgain()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.NetworkSwitch.FailEverythingWith = null;
        using var officer = new CancellationTokenSource();
        world.NetworkSwitch.SendDown = true;
        world.NetworkSwitch.Failure = Failures.GivenUpBy(officer);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", officer.Token));

        Assert.Empty(payment.ReviewActions);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 1), (payment.Status, payment.PayoutAttempts));
        world.NetworkSwitch.SendDown = false;
        await Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", None);
        Assert.Equal((CryptoPaymentStatus.Completed, 1), (payment.Status, payment.ReviewActions.Count));
    }

    [Fact]
    public async Task ADecisionOnAPaymentNotWaiting_OrWithoutAReason_IsRefusedBeforeAnythingIsSent()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var completed = await world.CreateAsync(10_000m);
        await world.PayAsync(completed);
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var failed = await world.CreateAsync(10_000m);
        await world.PayAsync(failed);
        var sends = world.NetworkSwitch.Requests.Count;

        Assert.Equal("PAYMENT_STATE_CONFLICT", (await Assert.ThrowsAsync<GatewayRuleException>(
            () => Reviews(world).RetryPayoutAsync(completed.PaymentId, "officer", "Again.", None))).Code);
        Assert.Equal("PAYMENT_STATE_CONFLICT", (await Assert.ThrowsAsync<GatewayRuleException>(
            () => Reviews(world).RedirectPayoutAsync(completed.PaymentId, "officer", "Elsewhere.", None))).Code);
        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<GatewayRuleException>(
            () => Reviews(world).RetryPayoutAsync(failed.PaymentId, "officer", " ", None))).Code);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Reviews(world).RetryPayoutAsync(Guid.NewGuid(), "officer", "Again.", None));
        Assert.Equal(sends, world.NetworkSwitch.Requests.Count);
        Assert.Empty(completed.ReviewActions);
        Assert.Empty(failed.ReviewActions);
    }

    [Fact]
    public async Task APaymentPaidInTheStablecoin_HasNoPayoutToDecideOn()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:Settlement:CoolingOffHours"] = "0" });
        await world.UseWalletAsync("0x1111111111111111111111111111111111111111");
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m, settleIn: null);

        var retry = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RetryPayoutAsync(payment.PaymentId, "officer", "Again.", None));
        var redirect = await Assert.ThrowsAsync<GatewayRuleException>(() => Reviews(world).RedirectPayoutAsync(payment.PaymentId, "officer", "Elsewhere.", None));

        Assert.Equal(("PAYMENT_STATE_CONFLICT", "PAYMENT_STATE_CONFLICT"), (retry.Code, redirect.Code));
    }

    [Fact]
    public async Task TwoPeopleDecidingAtOnce_SendThePayoutOnce()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        world.NetworkSwitch.FailEverythingWith = "BENEFICIARY_RETURNED";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        world.NetworkSwitch.FailEverythingWith = null;
        world.NetworkSwitch.SendDelay = TimeSpan.FromMilliseconds(100);               // so that the four really overlap

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(async () =>
        {
            try
            {
                await Reviews(world).RetryPayoutAsync(payment.PaymentId, $"officer-{index}", "Again.", None);
                return "sent";
            }
            catch (GatewayRuleException exception)
            {
                return exception.Code;
            }
        })));

        Assert.Equal(1, outcomes.Count(outcome => outcome == "sent"));
        Assert.All(outcomes.Where(outcome => outcome != "sent"), outcome => Assert.Equal("PAYMENT_STATE_CONFLICT", outcome));
        Assert.Equal((2, 2, 1), (world.NetworkSwitch.Requests.Count, payment.PayoutAttempts, payment.ReviewActions.Count));
    }

    private static CryptoPaymentReviewService Reviews(RupeeWorld world) => world.Services.GetRequiredService<CryptoPaymentReviewService>();
}
