using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The exchange's and the payout network's own reports compared with the books, day by day: through the real reconciliation, the
/// real payment flow and the simulated partners.
/// </summary>
public sealed class RupeeReconciliationTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ADayOfRupeePayments_MatchesWhatTheExchangeAndThePayoutNetworkReport()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync(SandboxBeneficiaries.UpiPayoutReturned);
        var returned = await world.CreateAsync(10_000m);
        await world.PayAsync(returned);                                               // sold, and the bank sends the payout back
        await world.UseUpiAddressAsync(SandboxBeneficiaries.UpiMatchingOther);
        var upi = await world.CreateAsync(10_000m);
        await world.PayAsync(upi);                                                    // paid at once
        await world.UseBankAccountAsync();
        var imps = await world.CreateAsync(200_000m);
        await world.PayAsync(imps);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.Payments.ProcessPendingAsync(None);                               // confirmed a minute later
        Assert.Equal(
            ["PayoutFailed", "Completed", "Completed"],
            new[] { returned, upi, imps }.Select(payment => payment.Status.ToString()));
        var day = Today(world);
        world.Time.Advance(TimeSpan.FromDays(1));

        var runs = await Reconciliation(world).RunAsync(day, None);

        var exchange = Assert.Single(runs, run => run.Provider == SandboxExchange.ProviderName);
        var network = Assert.Single(runs, run => run.Provider == SandboxPayoutNetwork.ProviderName);
        Assert.Equal((3, 3, 3, true), (exchange.ReportLines, exchange.LedgerEntries, exchange.Matched, exchange.Clean));
        Assert.Equal((2, 2, 2, true), (network.ReportLines, network.LedgerEntries, network.Matched, network.Clean));   // the payout sent back moved nothing
        Assert.All(runs, run => Assert.True(run.Clean, $"{run.Provider}: {run.Discrepancies.Count} differences"));

        // Each payout is reported at the time the network gave the gateway: UPI at once, IMPS a minute later.
        var (start, end) = BusinessDay.Window(day, world.Services.GetRequiredService<IOptions<ReconciliationOptions>>().Value.Zone);
        var report = await Source(world, SandboxPayoutNetwork.ProviderName).GetReportAsync(day, start, end, None);
        Assert.Equal(
            [(upi.Payout!.Reference, upi.Payout.CompletedAt), (imps.Payout!.Reference, imps.Payout.CompletedAt)],
            report.Lines.Select(line => (line.Reference, (DateTimeOffset?)line.OccurredAt)));
        Assert.Equal(upi.Payout.InitiatedAt, upi.Payout.CompletedAt);
        Assert.Equal(imps.Payout.InitiatedAt.AddMinutes(1), imps.Payout.CompletedAt);
    }

    [Fact]
    public async Task ASaleTheBooksDoNotHave_IsADifference()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);
        var sale = await world.Exchange.SellAsync(payment, None);                     // the exchange sold, and the gateway never recorded it
        var day = Today(world);
        world.Time.Advance(TimeSpan.FromDays(1));

        var run = Assert.Single(await Reconciliation(world).RunAsync(day, None), run => run.Provider == SandboxExchange.ProviderName);

        var difference = Assert.Single(run.Discrepancies);
        Assert.Equal(
            (DiscrepancyType.MissingInLedger, EntryKinds.CryptoSold, sale.ExecutionId, (Guid?)payment.PaymentId, (Domain.Assets.Money?)sale.Proceeds, (Domain.Assets.Money?)null),
            (difference.Type, difference.Kind, difference.Reference, difference.OrderId, difference.ReportAmount, difference.LedgerAmount));
    }

    [Fact]
    public async Task APayoutTheGatewayHasNotSeenGoThrough_IsADifference_UntilTheGatewayCatchesUp()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);                                                 // IMPS: on its way
        world.NetworkSwitch.ProgressDown = true;                                       // the gateway cannot ask how it went
        var day = Today(world);
        world.Time.Advance(TimeSpan.FromDays(1));
        await world.Payments.ProcessPendingAsync(None);

        var before = Assert.Single(await Reconciliation(world).RunAsync(day, None), run => run.Provider == SandboxPayoutNetwork.ProviderName);
        world.NetworkSwitch.ProgressDown = false;
        await world.Payments.ProcessPendingAsync(None);                               // the gateway catches up, a day later
        var after = Assert.Single(await Reconciliation(world).RunAsync(day, None), run => run.Provider == SandboxPayoutNetwork.ProviderName);

        var missing = Assert.Single(before.Discrepancies);
        Assert.Equal((DiscrepancyType.MissingInLedger, EntryKinds.RupeePayout, payment.Payout!.Reference), (missing.Type, missing.Kind, missing.Reference));
        Assert.Equal((true, 1), (after.Clean, after.Matched));                          // booked at the network's time, so on the right day
    }

    [Fact]
    public async Task APayoutWhoseAnswerWasLost_IsADifference_UntilItIsSentAgainAndFound()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        world.NetworkSwitch.LoseAnswers = true;
        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));     // the network took it, and the gateway does not know
        var day = Today(world);
        world.Time.Advance(TimeSpan.FromDays(1));

        var before = Assert.Single(await Reconciliation(world).RunAsync(day, None), run => run.Provider == SandboxPayoutNetwork.ProviderName);
        world.NetworkSwitch.LoseAnswers = false;
        await world.Payments.ProcessPendingAsync(None);                               // the gateway asks again and finds it
        var after = Assert.Single(await Reconciliation(world).RunAsync(day, None), run => run.Provider == SandboxPayoutNetwork.ProviderName);

        var missing = Assert.Single(before.Discrepancies);
        Assert.Equal(
            (DiscrepancyType.MissingInLedger, EntryKinds.RupeePayout, payment.Payout!.Reference, (Guid?)payment.PaymentId),
            (missing.Type, missing.Kind, missing.Reference, missing.OrderId));
        Assert.Equal((true, 1), (after.Clean, after.Matched));
    }

    [Fact]
    public async Task TheReports_ListOnlyTheDaysMovements_AndAPayoutOnlyOnceItWentThrough()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);                                                 // sold now; IMPS goes through a minute later
        var exchange = Source(world, SandboxExchange.ProviderName);
        var network = Source(world, SandboxPayoutNetwork.ProviderName);
        var soldAt = payment.Sale!.ExecutedAt;
        var day = Today(world);
        var wide = (Start: soldAt.AddHours(-1), End: soldAt.AddHours(1));

        var onItsWay = await network.GetReportAsync(day, wide.Start, wide.End, None);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        var through = await network.GetReportAsync(day, wide.Start, wide.End, None);
        var sales = await exchange.GetReportAsync(day, soldAt, soldAt.AddTicks(1), None);
        var salesBefore = await exchange.GetReportAsync(day, soldAt.AddHours(-1), soldAt, None);          // the end is not part of the day

        Assert.Empty(onItsWay.Lines);
        var line = Assert.Single(through.Lines);
        var payout = payment.Payout!;
        Assert.Equal(
            (EntryKinds.RupeePayout, payout.Reference, (Guid?)payment.PaymentId, payout.Amount, soldAt.AddMinutes(1)),
            (line.Kind, line.Reference, line.OrderId, line.Amount, line.OccurredAt));
        var sold = Assert.Single(sales.Lines);
        Assert.Equal(
            (EntryKinds.CryptoSold, payment.Sale.ExecutionId, (Guid?)payment.PaymentId, payment.Sale.Proceeds, soldAt),
            (sold.Kind, sold.Reference, sold.OrderId, sold.Amount, sold.OccurredAt));
        Assert.Empty(salesBefore.Lines);
        Assert.Equal((SandboxExchange.ProviderName, day), (sales.Provider, sales.Day));
        Assert.Equal((SandboxPayoutNetwork.ProviderName, day), (through.Provider, through.Day));
    }

    // ---- helpers ----

    private static ReconciliationService Reconciliation(RupeeWorld world) => world.Services.GetRequiredService<ReconciliationService>();

    private static ISettlementReportSource Source(RupeeWorld world, string provider) =>
        world.Services.GetServices<ISettlementReportSource>().Single(source => source.Provider == provider);

    private static DateOnly Today(RupeeWorld world) =>
        BusinessDay.Of(world.Time.GetUtcNow(), world.Services.GetRequiredService<IOptions<ReconciliationOptions>>().Value.Zone);
}
