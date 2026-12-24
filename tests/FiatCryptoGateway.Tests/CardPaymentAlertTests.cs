using System.Globalization;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What the alert check finds among card disputes and the refunds merchants asked for, with the clock moved on: a dispute whose
/// merchant has little time left to answer, one left open past its deadline (the sweep that closes it is not running), and a
/// refund the card network has not confirmed for long.
/// </summary>
public sealed class CardPaymentAlertTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private readonly List<ProcessorHarness> _harnesses = [];

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            harness.Dispose();
        }
    }

    [Theory]
    [InlineData(172_801, null)] // a second more than the warning time
    [InlineData(172_800, "48 hours")]
    [InlineData(172_799, "47 hours")] // whole hours, never rounded up
    [InlineData(7_200, "2 hours")]
    [InlineData(7_199, "119 minutes")]
    [InlineData(3_600, "60 minutes")]
    [InlineData(60, "1 minute")]
    [InlineData(59, "under a minute")]
    [InlineData(1, "under a minute")]
    [InlineData(0, null)] // the deadline itself: too late to answer, too soon to say the sweep is not running
    public async Task ADisputeWaitingForTheMerchant_IsReportedOnceItsDeadlineIsWithinTheWarningTime_WithTheTimeLeftInWords(int secondsLeft, string? left)
    {
        var h = Harness();
        var dispute = await OpenDisputeAsync(h);
        h.Time.Advance(dispute.RespondBy - TimeSpan.FromSeconds(secondsLeft) - h.Time.GetUtcNow());

        var problems = await ProblemsAsync(h);

        if (left is null)
        {
            Assert.Empty(problems);
            return;
        }

        var problem = Assert.Single(problems);
        Assert.Equal(($"dispute:{dispute.DisputeId:N}:due", AlertSeverity.Warning), (problem.Key, problem.Severity));
        Assert.Equal($"Card dispute {Short(dispute.DisputeId)} of {Client} has {left} left for the merchant to answer, and it has not.", problem.Text);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(1_799, null)] // the sweep closes it within seconds, so a short while past is only a sweep that has not come round yet
    [InlineData(1_800, "30 minutes")]
    [InlineData(7_199, "119 minutes")]
    [InlineData(7_200, "2 hours")]
    [InlineData(90_000, "25 hours")]
    public async Task ADisputePastItsDeadline_ThatIsStillOpen_IsUrgentOnceTheSweepShouldLongHaveClosedIt(int secondsPast, string? past)
    {
        var h = Harness();
        var dispute = await OpenDisputeAsync(h);
        h.Time.Advance(dispute.RespondBy + TimeSpan.FromSeconds(secondsPast) - h.Time.GetUtcNow());

        var problems = await ProblemsAsync(h);

        if (past is null)
        {
            Assert.Empty(problems);
            return;
        }

        var problem = Assert.Single(problems);
        Assert.Equal(($"dispute:{dispute.DisputeId:N}:late", AlertSeverity.Urgent), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Card dispute {Short(dispute.DisputeId)} of {Client} is {past} past the merchant's deadline and still open. The gateway closes it by itself, so check that the gateway is running.",
            problem.Text);
        Assert.Equal(1, await h.Disputes.CloseExpiredAsync(10, None)); // what the sweep does
        Assert.Empty(await ProblemsAsync(h));
    }

    [Fact]
    public async Task AnAnsweredDispute_AnAcceptedOne_AndOneTheNetworkRuledOn_AreNeverReported_OnlyOneStillWaitingForTheMerchantIs()
    {
        var h = Harness();
        var answered = await OpenDisputeAsync(h);
        var accepted = await OpenDisputeAsync(h);
        var ruled = await OpenDisputeAsync(h);
        var waiting = await OpenDisputeAsync(h);
        await h.Disputes.AnswerAsync(Client, answered.DisputeId, "Delivered on 12 February.", None);
        await h.Disputes.AcceptAsync(Client, accepted.DisputeId, None);
        await h.Disputes.AnswerAsync(Client, ruled.DisputeId, "The customer kept the goods.", None);
        await h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(ruled.NetworkCaseId, CardDisputeOutcome.Won, h.Time.GetUtcNow()), None);
        h.Time.Advance(Week - TimeSpan.FromHours(1)); // an hour before the deadline of all four

        var problem = Assert.Single(await ProblemsAsync(h));

        Assert.Equal($"dispute:{waiting.DisputeId:N}:due", problem.Key);
    }

    [Fact]
    public async Task TheWarningTimeAndTheTimeAfterWhichAnOpenDisputeIsUrgent_ComeFromTheSettings()
    {
        var h = Harness(new() { ["Gateway:Alerts:DisputeDeadlineWarnHours"] = "24", ["Gateway:Alerts:StuckPaymentAfterMinutes"] = "60" });
        var dispute = await OpenDisputeAsync(h);

        h.Time.Advance(dispute.RespondBy - TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1) - h.Time.GetUtcNow());
        Assert.Empty(await ProblemsAsync(h)); // 48 hours would have reported it by now
        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal($"dispute:{dispute.DisputeId:N}:due", Assert.Single(await ProblemsAsync(h)).Key);

        h.Time.Advance(dispute.RespondBy + TimeSpan.FromMinutes(59) - h.Time.GetUtcNow());
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        var late = Assert.Single(await ProblemsAsync(h));
        Assert.Equal(($"dispute:{dispute.DisputeId:N}:late", AlertSeverity.Urgent), (late.Key, late.Severity));
    }

    [Fact]
    public async Task OnlyTheTwoHundredDisputesNearestTheirDeadlinesAreNamed_AFloodIsWorthOneLookNotHundredsOfLines()
    {
        var h = Harness(new() { ["Gateway:Alerts:DisputeDeadlineWarnHours"] = "168" });
        var disputes = new List<CardDispute>();
        for (var minute = 205; minute >= 1; minute--)
        {
            disputes.Add(await SeedDisputeAsync(h, Fixtures.Start + Week + TimeSpan.FromMinutes(minute - 205))); // stored the farthest deadline first
        }

        var problems = await ProblemsAsync(h);

        var nearest = disputes.OrderBy(dispute => dispute.RespondBy).Take(200).Select(dispute => $"dispute:{dispute.DisputeId:N}:due");
        Assert.Equal(nearest, problems.Select(problem => problem.Key));
    }

    [Fact]
    public async Task ARefundTheCardNetworkHasNotConfirmed_IsReportedOnceItHasWaitedTheSettingsTime_UntilTheNetworkTakesIt()
    {
        var h = Harness();
        var order = await h.CompletedOrderAsync();
        h.CardRail.FailRefunds = 100; // the network is down
        var refund = await h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), None);
        Assert.Equal(MerchantRefundStatus.Pending, refund.Status);

        h.Time.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var problem = Assert.Single(await ProblemsAsync(h));

        Assert.Equal(($"refund:pending:{refund.RefundId:N}", AlertSeverity.Warning), (problem.Key, problem.Severity));
        Assert.Equal($"A refund for order {Short(order.OrderId)} ({Client}) has waited 60 minutes for the payment network. The gateway keeps sending it again.", problem.Text);
        Assert.DoesNotContain("2500", problem.Text, StringComparison.Ordinal);
        h.Time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(
            $"A refund for order {Short(order.OrderId)} ({Client}) has waited 4 hours for the payment network. The gateway keeps sending it again.",
            Assert.Single(await ProblemsAsync(h)).Text);

        h.CardRail.FailRefunds = 0; // the network is back, and the gateway's own sweep sends it
        Assert.Equal(new RefundSweepResult(1, 0), await h.Refunds.SendPendingAsync(None));
        Assert.Empty(await ProblemsAsync(h));
    }

    [Fact]
    public async Task RefundsAreCheckedOldestFirst_AndTheFirstOneThatHasNotWaitedLongEndsTheList()
    {
        var h = Harness(new() { ["Gateway:Alerts:RefundPendingAfterMinutes"] = "30" });
        var order = await h.CompletedOrderAsync();
        h.CardRail.FailRefunds = 100;
        var older = await h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(1_000m, "INR", "Item returned."), None);
        h.Time.Advance(TimeSpan.FromMinutes(20));
        var newer = await h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(1_500m, "INR", "Another item returned."), None);

        h.Time.Advance(TimeSpan.FromMinutes(10)); // the older has waited 30 minutes, the newer 10
        Assert.Equal([$"refund:pending:{older.RefundId:N}"], (await ProblemsAsync(h)).Select(problem => problem.Key));

        h.Time.Advance(TimeSpan.FromMinutes(20)); // 50 and 30
        Assert.Equal([$"refund:pending:{older.RefundId:N}", $"refund:pending:{newer.RefundId:N}"], (await ProblemsAsync(h)).Select(problem => problem.Key));
    }

    [Fact]
    public async Task OnlyTheTwoHundredLongestWaitingRefundsAreNamed()
    {
        var h = Harness();
        var refunds = new List<MerchantRefund>();
        for (var minutes = 1; minutes <= 205; minutes++)
        {
            var refund = MerchantRefund.Request(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Client, new Money(100m, Fixtures.Inr), "Item returned.", $"gp_rfd_{Guid.NewGuid():N}",
                Fixtures.Start - TimeSpan.FromMinutes(60 + minutes));
            await h.RefundStore.AddAsync(refund, None);
            refunds.Add(refund);
        }

        var problems = await ProblemsAsync(h);

        Assert.Equal(refunds.OrderBy(refund => refund.CreatedAt).Take(200).Select(refund => $"refund:pending:{refund.RefundId:N}"), problems.Select(problem => problem.Key));
    }

    [Fact]
    public async Task TheGatewaysOwnAlertCheck_IncludesThem_NextToEverythingItAlreadyWatches()
    {
        var h = Harness();
        var dispute = await OpenDisputeAsync(h);
        h.Time.Advance(Week - TimeSpan.FromHours(2));

        var all = await h.Services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(all, problem => problem.Key == $"dispute:{dispute.DisputeId:N}:due");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(48, true)]
    [InlineData(168, true)]
    [InlineData(169, false)]
    public void TheDisputeWarningTime_MustBeInRange(int hours, bool accepted)
    {
        var result = new AlertOptionsValidator().Validate(null, new AlertOptions { DisputeDeadlineWarnHours = hours });

        Assert.Equal(accepted, result.Succeeded);
        if (!accepted)
        {
            Assert.Contains("DisputeDeadlineWarnHours", string.Join(' ', result.Failures!), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(60, true)]
    [InlineData(1_440, true)]
    [InlineData(1_441, false)]
    public void TheRefundWaitingTime_MustBeInRange(int minutes, bool accepted)
    {
        var result = new AlertOptionsValidator().Validate(null, new AlertOptions { RefundPendingAfterMinutes = minutes });

        Assert.Equal(accepted, result.Succeeded);
        if (!accepted)
        {
            Assert.Contains("RefundPendingAfterMinutes", string.Join(' ', result.Failures!), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheDefaults_AreTwoDaysAndAnHour()
    {
        var options = new AlertOptions();

        Assert.Equal((48, 60), (options.DisputeDeadlineWarnHours, options.RefundPendingAfterMinutes));
    }

    private static string Short(Guid id) => id.ToString("N", CultureInfo.InvariantCulture)[..8].ToUpperInvariant();

    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(ProcessorHarness h) =>
        await h.Services.GetServices<IAlertCheck>().OfType<CardPaymentAlertChecks>().Single().FindAsync(None);

    private static async Task<CardDispute> OpenDisputeAsync(ProcessorHarness h)
    {
        var order = await h.CompletedOrderAsync();
        return await h.DisputeSimulator.OpenAsync(Client, order.OrderId, null, CardDisputeReason.Fraud, None);
    }

    /// <summary>A dispute stored without a payment behind it, opened as the harness clock starts and due when given.</summary>
    private static async Task<CardDispute> SeedDisputeAsync(ProcessorHarness h, DateTimeOffset respondBy)
    {
        var payment = PaymentAttempt.Start(
            Guid.NewGuid(), Guid.NewGuid(), Client, new Money(10_000m, Fixtures.Inr),
            new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", "IN"), Fixtures.Start.AddDays(-1), TimeSpan.FromMinutes(10));
        payment.Authorize($"card_{payment.AttemptId:N}", Fixtures.Start.AddDays(-1));
        payment.Capture(PaymentIdentifiers.Payment(payment.AttemptId), Fixtures.Start.AddDays(-1));
        var notice = new CardDisputeNotice(
            $"sbx_cbk_{Guid.NewGuid():N}", payment.RailReference!, new Money(4_000m, Fixtures.Inr), CardDisputeReason.Fraud, Fixtures.Start, respondBy);
        var dispute = CardDispute.Open(Guid.NewGuid(), payment, notice, Fixtures.Start);
        await h.DisputeStore.AddAsync(dispute, [], None);
        return dispute;
    }

    private ProcessorHarness Harness(Dictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?>
        {
            // These tests pay many orders of one merchant with one test card; the limits on that have their own tests.
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
            ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
            ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
            ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
        };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

        var harness = new ProcessorHarness(values);
        _harnesses.Add(harness);
        return harness;
    }
}
