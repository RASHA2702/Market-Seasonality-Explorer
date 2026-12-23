using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What the alert check finds among payouts of rupees: one waiting for a person, one the gateway cannot send, and one the payout
/// network never confirms. Through the real services, with the clock moved on and the simulated network made to fail.
/// </summary>
public sealed class RupeePayoutAlertTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task APayoutTheBankSentBack_IsReportedAtOnce_AndAsUrgentOncePastTheReviewLimit()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutReturned);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);                                             // the bank sends it back
        var id = payment.PaymentId;

        var waiting = Assert.Single(await ProblemsAsync(world));
        Assert.Equal(($"crypto:rupees:{id:N}:waiting", AlertSeverity.Warning), (waiting.Key, waiting.Severity));
        Assert.Equal(
            $"The payout for payment {Short(id)} (client-a) has waited 0 minutes: the bank sent it back, and the gateway will not send it again by itself. " +
            "A person must send it again, or to the account the merchant has in use now.",
            waiting.Text);

        world.Time.Advance(TimeSpan.FromHours(24));                                   // exactly at the limit: not yet overdue
        var atTheLimit = Assert.Single(await ProblemsAsync(world));
        Assert.Equal(($"crypto:rupees:{id:N}:waiting", AlertSeverity.Warning), (atTheLimit.Key, atTheLimit.Severity));
        Assert.StartsWith($"The payout for payment {Short(id)} (client-a) has waited 24 hours: the bank sent it back, ", atTheLimit.Text, StringComparison.Ordinal);
        world.Time.Advance(TimeSpan.FromSeconds(1));
        var overdue = Assert.Single(await ProblemsAsync(world));
        Assert.Equal(($"crypto:rupees:{id:N}:overdue", AlertSeverity.Urgent), (overdue.Key, overdue.Severity));
        Assert.StartsWith($"The payout for payment {Short(id)} (client-a) has waited 24 hours, past the 24-hour limit: the bank sent it back, ", overdue.Text, StringComparison.Ordinal);
        AssertNoDetails(overdue.Text, payment, bank);

        await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        await Reviews(world).RedirectPayoutAsync(id, "officer", "The first account was closed.", None);
        Assert.Empty(await ProblemsAsync(world));                                     // on its way again
    }

    [Theory]
    [InlineData("BENEFICIARY_RETURNED", "the bank sent it back")]
    [InlineData("ACCOUNT_CLOSED", "the bank sent it back")]
    [InlineData("LIMIT_EXCEEDED", "it went over a limit of the payout network")]
    public async Task APayoutWaitingForAPerson_SaysWhyItFailed(string networkCode, string why)
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = networkCode;
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);                                                 // over UPI: fails at once
        world.Time.Advance(TimeSpan.FromMinutes(5));

        var problem = Assert.Single(await ProblemsAsync(world));

        Assert.Equal(
            $"The payout for payment {Short(payment.PaymentId)} (client-a) has waited 5 minutes: {why}, and the gateway will not send it again by itself. " +
            "A person must send it again, or to the account the merchant has in use now.",
            problem.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASoldPaymentWhoseAccountWasWithdrawn_IsReported_SayingWhetherTheMerchantHasAnother(bool upi)
    {
        await using var world = new RupeeWorld();
        var withdrawn = upi ? await world.UseUpiAddressAsync() : await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, withdrawn.DestinationId, None);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromHours(2));                                    // well past the time a stuck sale is reported
        var account = upi ? "UPI address" : "bank account";

        var none = Assert.Single(await ProblemsAsync(world));
        var replacement = upi
            ? await world.UseUpiAddressAsync(SandboxBeneficiaries.UpiMatchingOther)
            : await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);
        var another = Assert.Single(await ProblemsAsync(world));

        Assert.Equal(($"crypto:rupees:{payment.PaymentId:N}:waiting", AlertSeverity.Warning), (none.Key, none.Severity));
        Assert.Equal(
            $"The payout for payment {Short(payment.PaymentId)} (client-a) has waited 2 hours: the merchant withdrew the {account} it was for and has no other in use. " +
            "The merchant has to add one before a person can send it.",
            none.Text);
        Assert.Equal(none.Key, another.Key);
        Assert.Equal(
            $"The payout for payment {Short(payment.PaymentId)} (client-a) has waited 2 hours: the merchant withdrew the {account} it was for. " +
            $"A person must send it to the {account} in use now.",
            another.Text);
        AssertNoDetails(another.Text, payment, withdrawn);
        AssertNoDetails(another.Text, payment, replacement);
    }

    [Fact]
    public async Task ASoldPaymentTheGatewayCannotSend_IsReportedUrgently_UntilItIsSent()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        world.NetworkSwitch.SendDown = true;
        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));
        Assert.Equal(CryptoPaymentStatus.Sold, payment.Status);

        world.Time.Advance(TimeSpan.FromMinutes(29));
        await world.Payments.ProcessPendingAsync(None);                               // the sweep tries, and cannot reach the network
        Assert.Empty(await ProblemsAsync(world));
        world.Time.Advance(TimeSpan.FromMinutes(1));
        var stuck = Assert.Single(await ProblemsAsync(world));

        Assert.Equal(($"crypto:stuck:{payment.PaymentId:N}:rupees", AlertSeverity.Urgent), (stuck.Key, stuck.Severity));
        Assert.Equal(
            $"Payment {Short(payment.PaymentId)} (client-a) was sold 30 minutes ago, but the payout network has not confirmed a payout to the merchant. " +
            "The gateway keeps trying; the payout network may be unreachable.",
            stuck.Text);
        AssertNoDetails(stuck.Text, payment, bank);
        world.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.StartsWith($"Payment {Short(payment.PaymentId)} (client-a) was sold 1 hour ago,", Assert.Single(await ProblemsAsync(world)).Text, StringComparison.Ordinal);

        world.NetworkSwitch.SendDown = false;
        await world.Payments.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, payment.Status);
        Assert.Empty(await ProblemsAsync(world));
    }

    [Theory]
    [InlineData(null, 45)]                                                             // retried after 15 minutes, then the usual 30
    [InlineData("5", 35)]
    public async Task AFailedPayoutTheGatewayCannotSendAgain_IsReportedUrgently_ThoughItUsesUpNoAttempt(string? retryMinutes, int reportedAfter)
    {
        await using var world = new RupeeWorld(retryMinutes is null ? null : new() { ["Gateway:RupeeSettlement:PayoutRetryMinutes"] = retryMinutes });
        var upi = await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "NETWORK_UNAVAILABLE";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);                                                 // over UPI: fails at once, to be tried again later
        world.NetworkSwitch.FailEverythingWith = null;
        world.NetworkSwitch.SendDown = true;                                           // and then the network cannot be reached at all

        for (var minute = 1; minute < reportedAfter; minute++)
        {
            world.Time.Advance(TimeSpan.FromMinutes(1));
            await world.Payments.ProcessPendingAsync(None);
        }

        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 1), (payment.Status, payment.PayoutAttempts));
        Assert.Empty(await ProblemsAsync(world));                                     // not yet the retry's wait plus the usual 30 minutes
        Assert.Empty(await Reviews(world).GetPayoutQueueAsync(None));                 // and never a person's, as no attempt is used up
        world.Time.Advance(TimeSpan.FromMinutes(1));
        var stuck = Assert.Single(await ProblemsAsync(world));

        Assert.Equal(($"crypto:stuck:{payment.PaymentId:N}:rupee-retry", AlertSeverity.Urgent), (stuck.Key, stuck.Severity));
        Assert.Equal(
            $"The payout to client-a for payment {Short(payment.PaymentId)} failed {reportedAfter} minutes ago, and the payout network has not confirmed another one. " +
            "The gateway keeps trying; the payout network may be unreachable.",
            stuck.Text);
        AssertNoDetails(stuck.Text, payment, upi);

        world.NetworkSwitch.SendDown = false;
        await world.Payments.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Empty(await ProblemsAsync(world));
    }

    [Fact]
    public async Task APayoutTheGatewayStillRetries_RaisesNothing_UntilItsAttemptsRunOut()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:RupeeSettlement:MaximumPayoutAttempts"] = "3" });
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "NETWORK_UNAVAILABLE";
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);

        var seen = new List<(int Attempts, int Problems)>();
        for (var minute = 0; minute < 45; minute++)
        {
            world.Time.Advance(TimeSpan.FromMinutes(1));
            await world.Payments.ProcessPendingAsync(None);
            seen.Add((payment.PayoutAttempts, (await ProblemsAsync(world)).Count));
        }

        Assert.Equal([1, 2, 3], seen.Select(entry => entry.Attempts).Prepend(1).Distinct());        // tried again every 15 minutes
        Assert.All(seen.Where(entry => entry.Attempts < 3), entry => Assert.Equal(0, entry.Problems));
        Assert.All(seen.Where(entry => entry.Attempts == 3), entry => Assert.Equal(1, entry.Problems));
        var stopped = Assert.Single(await ProblemsAsync(world));
        Assert.Equal(($"crypto:rupees:{payment.PaymentId:N}:waiting", AlertSeverity.Warning), (stopped.Key, stopped.Severity));
        Assert.EndsWith(
            ": it failed 3 times, and the gateway will not send it again by itself. A person must send it again, or to the account the merchant has in use now.",
            stopped.Text,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 120, "2 hours")]
    [InlineData("10", 10, "10 minutes")]
    public async Task APayoutTheNetworkNeverConfirms_IsAWarning_AfterTheSetting(string? setting, int minutes, string ago)
    {
        await using var world = new RupeeWorld(setting is null ? null : new() { ["Gateway:Alerts:RupeePayoutUnconfirmedAfterMinutes"] = setting });
        var bank = await world.UseBankAccountAsync();                                // IMPS: confirmed a minute after it is sent
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.NetworkSwitch.ProgressDown = true;                                       // as when the network has lost the payout

        world.Time.Advance(TimeSpan.FromMinutes(minutes - 1));
        await world.Payments.ProcessPendingAsync(None);
        Assert.Empty(await ProblemsAsync(world));
        world.Time.Advance(TimeSpan.FromMinutes(1));
        var unconfirmed = Assert.Single(await ProblemsAsync(world));

        Assert.Equal(($"crypto:rupees:{payment.PaymentId:N}:unconfirmed", AlertSeverity.Warning), (unconfirmed.Key, unconfirmed.Severity));
        Assert.Equal(
            $"The payout of rupees to client-a for payment {Short(payment.PaymentId)} was sent {ago} ago and the payout network has not confirmed it. " +
            "Check it with the payout partner by its reference; the gateway keeps asking.",
            unconfirmed.Text);
        AssertNoDetails(unconfirmed.Text, payment, bank);
        Assert.DoesNotContain(payment.Payout!.Reference, unconfirmed.Text, StringComparison.Ordinal);

        world.NetworkSwitch.ProgressDown = false;
        await world.Payments.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Empty(await ProblemsAsync(world));
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(120, true)]
    [InlineData(1_440, true)]
    [InlineData(1_441, false)]
    public void TheUnconfirmedPayoutThreshold_MustBeInRange(int minutes, bool accepted)
    {
        var result = new AlertOptionsValidator().Validate(null, new AlertOptions { RupeePayoutUnconfirmedAfterMinutes = minutes });

        Assert.Equal(accepted, result.Succeeded);
        if (!accepted)
        {
            Assert.Contains("RupeePayoutUnconfirmedAfterMinutes", string.Join(' ', result.Failures!), StringComparison.Ordinal);
        }
    }

    // ---- helpers ----

    private static CryptoPaymentReviewService Reviews(RupeeWorld world) => world.Services.GetRequiredService<CryptoPaymentReviewService>();

    /// <summary>Every problem among payments in crypto, so a check that fires where it should not is seen too.</summary>
    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(RupeeWorld world) =>
        [.. (await world.Services.GetRequiredService<AlertChecks>().FindAsync(None)).Where(problem => problem.Key.StartsWith("crypto:", StringComparison.Ordinal))];

    private static string Short(Guid id) => id.ToString("N")[..8].ToUpperInvariant();

    /// <summary>An alert names no customer, no wallet and no account: only a short payment ID, the merchant and times.</summary>
    private static void AssertNoDetails(string text, CryptoPaymentOrder payment, PayoutDestination destination)
    {
        Assert.DoesNotContain(SandboxCustomerDirectory.Verified, text, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.DepositAddress!, text, StringComparison.Ordinal);
        Assert.DoesNotContain(RupeeWorld.Payer, text, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.PaymentId.ToString("N"), text, StringComparison.Ordinal);
        Assert.DoesNotContain(destination.Display, text, StringComparison.Ordinal);
        Assert.DoesNotContain(destination.Reference, text, StringComparison.Ordinal);
        Assert.DoesNotContain(destination.HolderName, text, StringComparison.Ordinal);
    }
}
