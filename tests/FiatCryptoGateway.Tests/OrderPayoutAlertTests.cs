using System.Globalization;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What the alert check finds among card and UPI orders whose merchant should have been paid and has not been (M4, fifth part): one
/// that waits for its due time is fine however long that is, and one still unsent a good while after it fell due means the sweep that
/// sends it cannot finish.
/// </summary>
public sealed class OrderPayoutAlertTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string OtherClient = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    // Paid at 12:00 on 24 November, before the 18:00 cut-off, so it falls due at the 24th's cut-off plus a day.
    private static readonly DateTimeOffset Due = new(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);

    private readonly List<ProcessorHarness> _harnesses = [];

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            harness.Dispose();
        }
    }

    [Fact]
    public async Task AnOrderWaitingForADueTimeStillToCome_IsNotReported_HoweverLongItHasWaited()
    {
        var h = Harness(Daily("18:00", 1));
        var order = await PaidAsync(h);
        Assert.Equal(Due, order.SettlementDueAt);

        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromHours(1));
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(Due - h.Time.GetUtcNow() - TimeSpan.FromSeconds(1)); // the last second before the merchant falls due, a day and a bit after it sold
        Assert.Empty(await ProblemsAsync(h));
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(1_799, null)] // the sweep sends it within seconds, so a short while past is only a sweep that has not come round yet
    [InlineData(1_800, "30 minutes")]
    [InlineData(3_599, "59 minutes")]
    [InlineData(7_199, "119 minutes")] // whole units, never rounded up
    [InlineData(7_200, "2 hours")]
    [InlineData(90_000, "25 hours")]
    public async Task AnOrderTheMerchantFellDueFor_IsUrgentOnceTheSweepShouldLongHaveSentIt_WithTheTimeInWordsAndNoAmount(int secondsPastDue, string? past)
    {
        var h = Harness(Daily("18:00", 1));
        var order = await PaidAsync(h);
        h.Time.Advance(Due + TimeSpan.FromSeconds(secondsPastDue) - h.Time.GetUtcNow());

        var problems = await ProblemsAsync(h);

        if (past is null)
        {
            Assert.Empty(problems);
            return;
        }

        var problem = Assert.Single(problems);
        Assert.Equal(($"order:stuck:{order.OrderId:N}:payout", AlertSeverity.Urgent), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Order {Short(order.OrderId)} ({Client}) was paid for and its crypto bought, and the merchant fell due to be paid {past} ago, but has not been paid. " +
            "The gateway keeps trying.",
            problem.Text);
        Assert.DoesNotContain("10000", problem.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTimeAnOrderMayBePastDueBeforeItIsReported_ComesFromTheSettings()
    {
        var h = Harness(Daily("18:00", 1), new() { ["Gateway:Alerts:StuckPaymentAfterMinutes"] = "10" });
        await PaidAsync(h);

        h.Time.Advance(Due + TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1) - h.Time.GetUtcNow());
        Assert.Empty(await ProblemsAsync(h));

        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("fell due to be paid 10 minutes ago", Assert.Single(await ProblemsAsync(h)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOrderTheSweepSends_IsNoLongerReported_AndNeitherIsOneThatIsComplete()
    {
        var h = Harness(Daily("18:00", 1));
        var order = await PaidAsync(h);
        h.Time.Advance(Due + TimeSpan.FromHours(2) - h.Time.GetUtcNow());
        Assert.Single(await ProblemsAsync(h));

        await h.OnRamp.ProcessPendingOrdersAsync(None);
        Assert.Equal(OrderStatus.CryptoSent, (await h.Orders.FindAsync(order.OrderId, None))!.Status);
        Assert.Empty(await ProblemsAsync(h));

        var sent = (await h.Orders.FindAsync(order.OrderId, None))!;
        await h.OnRamp.RecordConfirmationsAsync(Client, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        h.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(OrderStatus.Completed, (await h.Orders.FindAsync(order.OrderId, None))!.Status);
        Assert.Empty(await ProblemsAsync(h));
    }

    [Fact]
    public async Task AnOrderStillAwaitingItsPayment_IsNotReported()
    {
        var h = Harness(Daily("18:00", 1));
        await h.CreateOrderAsync(); // created, never paid
        h.Time.Advance(TimeSpan.FromHours(20));

        Assert.Empty(await ProblemsAsync(h));
    }

    [Fact]
    public async Task AnOrderOnTheImmediateSchedule_WhoseSendFails_IsReportedFromItsLastChange_AndNotOnceTheCustodianIsBack()
    {
        var h = Harness(configure: (services, _) =>
        {
            services.AddSingleton<SendSwitch>();
            services.AddSingleton<ICustodyProvider>(provider => new SendDownCustody(
                provider.GetRequiredService<SandboxCustodyProvider>(), provider.GetRequiredService<SendSwitch>()));
        });
        var sends = h.Services.GetRequiredService<SendSwitch>();
        sends.Down = true;
        var order = await PaidAsync(h);
        var stuck = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.CryptoPurchased, stuck.Status);
        Assert.True(stuck.IsSettlementDue(h.Time.GetUtcNow())); // nothing but the custodian keeps it from the merchant

        h.Time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await ProblemsAsync(h));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Contains("fell due to be paid 30 minutes ago", Assert.Single(await ProblemsAsync(h)).Text, StringComparison.Ordinal);

        sends.Down = false;
        await h.OnRamp.ProcessPendingOrdersAsync(None);
        Assert.Empty(await ProblemsAsync(h));
    }

    [Fact]
    public async Task EachOrderIsNamedWithItsMerchant_TheLongestWaitFirst_AndTheOnesNotYetDueAreLeftOut()
    {
        var h = Harness(Daily("18:00", 1));
        var first = await PaidAsync(h);                                                    // 12:00 on the 24th: due 18:00 on the 25th
        h.Time.Advance(TimeSpan.FromHours(7));                                             // 19:00, after the cut-off
        var second = await PaidAsync(h, OtherClient, ProcessorHarness.OtherAddress);       // due 18:00 on the 26th
        h.Time.Advance(TimeSpan.FromDays(1));                                              // 19:00 on the 25th, after the cut-off again
        var third = await PaidAsync(h);                                                    // due 18:00 on the 27th

        h.Time.Advance(TimeSpan.FromHours(2));                                             // 21:00 on the 25th: the first has waited 3 hours past due, the others are not due
        Assert.Equal([$"order:stuck:{first.OrderId:N}:payout"], (await ProblemsAsync(h)).Select(problem => problem.Key));

        h.Time.Advance(TimeSpan.FromHours(22));                                            // 19:00 on the 26th: 25 hours and 1 hour past due, and the third not due
        var two = await ProblemsAsync(h);
        Assert.Equal([$"order:stuck:{first.OrderId:N}:payout", $"order:stuck:{second.OrderId:N}:payout"], two.Select(problem => problem.Key));

        h.Time.Advance(TimeSpan.FromDays(1));                                              // 19:00 on the 27th: 49 hours, 25 hours and 1 hour past due
        var problems = await ProblemsAsync(h);

        Assert.Equal(
            [$"order:stuck:{first.OrderId:N}:payout", $"order:stuck:{second.OrderId:N}:payout", $"order:stuck:{third.OrderId:N}:payout"],
            problems.Select(problem => problem.Key));
        Assert.Contains($"({Client}) was paid for", problems[0].Text, StringComparison.Ordinal);
        Assert.Contains("49 hours ago", problems[0].Text, StringComparison.Ordinal);
        Assert.Contains($"({OtherClient}) was paid for", problems[1].Text, StringComparison.Ordinal);
        Assert.Contains("25 hours ago", problems[1].Text, StringComparison.Ordinal);
        Assert.Contains($"({Client}) was paid for", problems[2].Text, StringComparison.Ordinal);
        Assert.Contains("60 minutes ago", problems[2].Text, StringComparison.Ordinal); // hours are written from two hours on
    }

    [Fact]
    public async Task AnOrderWithNoDueTime_BoughtBeforePayoutSchedulesExisted_IsCountedFromItsPurchase_NotFromWhenItWasCreated()
    {
        var h = Harness(Daily("18:00", 1));
        var bought = await PaidAsync(h, waitBeforePaying: TimeSpan.FromMinutes(5)); // created five minutes before it was paid for and bought
        var legacy = PaymentOrder.Restore(
            bought.OrderId, bought.ClientId, bought.CustomerId, bought.Quote, bought.DestinationAddress, bought.CreatedAt, bought.UpdatedAt, bought.PaymentDeadline,
            bought.FiatSessionId, bought.CheckoutUrl, bought.FiatPayment, bought.Purchase, bought.Transfer, bought.Refund, settlementDueAt: null, bought.Confirmations,
            bought.ComplianceHistory, bought.ReviewActions, bought.Events, bought.Version, bought.SetOff);
        Assert.Null(legacy.SettlementDueAt);
        var check = new OrderPayoutAlertChecks(new OneOrder(legacy), h.Services.GetRequiredService<IOptions<AlertOptions>>(), h.Time);

        h.Time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await check.FindAsync(None));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Contains("fell due to be paid 30 minutes ago", Assert.Single(await check.FindAsync(None)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOrderTheSweepSendsAfterTheListWasMade_IsNotReported()
    {
        var h = Harness(Daily("18:00", 1));
        await PaidAsync(h);
        h.Time.Advance(Due + TimeSpan.FromHours(2) - h.Time.GetUtcNow());
        // With nothing allowed to wait, an order the sweep has just sent would be reported on its time alone (it changed this very moment):
        // only reading it again and finding it sent keeps it out.
        var noWait = Options.Create(new AlertOptions { StuckPaymentAfterMinutes = 0 });
        Assert.Single(await new OrderPayoutAlertChecks(h.Orders, noWait, h.Time).FindAsync(None)); // while it waits it is reported
        var racing = new OrderPayoutAlertChecks(new SweepsAfterListing(h.Orders, _ => h.OnRamp.ProcessPendingOrdersAsync(None)), noWait, h.Time);

        Assert.Empty(await racing.FindAsync(None)); // listed as waiting, sent before it was read again
    }

    [Fact]
    public async Task AnOrderTheSweepSendsAfterTheListWasMade_DoesNotHideTheOnesThatAreStillWaiting()
    {
        var h = Harness(Daily("18:00", 1));
        var first = await PaidAsync(h);
        var second = await PaidAsync(h);
        h.Time.Advance(Due + TimeSpan.FromHours(2) - h.Time.GetUtcNow());
        // The sweep sends the order the list names first, and only that one, so whichever it is, the other is still waiting.
        var racing = new OrderPayoutAlertChecks(
            new SweepsAfterListing(h.Orders, listed => h.OnRamp.ProcessAsync(listed[0], None)), h.Services.GetRequiredService<IOptions<AlertOptions>>(), h.Time);

        var problem = Assert.Single(await racing.FindAsync(None));
        var stillWaiting = (await h.Orders.FindAsync(first.OrderId, None))!.Status == OrderStatus.CryptoPurchased ? first : second;
        Assert.Equal($"order:stuck:{stillWaiting.OrderId:N}:payout", problem.Key);
    }

    [Fact]
    public async Task OnlyTheTwoHundredLongestWaitingOrdersAreNamed_AFloodIsWorthOneLookNotHundredsOfLines()
    {
        var h = Harness(settings: new Dictionary<string, string?>
        {
            // These tests pay many orders of one merchant with one test card; the limits on that have their own tests.
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
            ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
            ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
            ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
        }, configure: (services, _) =>
        {
            services.AddSingleton<SendSwitch>();
            services.AddSingleton<ICustodyProvider>(provider => new SendDownCustody(
                provider.GetRequiredService<SandboxCustodyProvider>(), provider.GetRequiredService<SendSwitch>()));
        });
        h.Services.GetRequiredService<SendSwitch>().Down = true;
        var paid = new List<PaymentOrder>();
        for (var minute = 0; minute < 205; minute++)
        {
            paid.Add(await PaidAsync(h, amount: 2_000m)); // each a minute after the one before, so the first has waited the longest
            h.Time.Advance(TimeSpan.FromMinutes(1));
        }

        h.Time.Advance(TimeSpan.FromHours(2));

        var problems = await ProblemsAsync(h);

        Assert.Equal(paid.Take(200).Select(order => $"order:stuck:{order.OrderId:N}:payout"), problems.Select(problem => problem.Key));
    }

    [Fact]
    public async Task TheCheckIsPartOfTheGatewaysAlerts_AndItsProblemIsCountedAsAnOrderThatWasNotPaidOnTime()
    {
        var h = Harness(Daily("18:00", 1));
        var order = await PaidAsync(h);
        h.Time.Advance(Due + TimeSpan.FromHours(1) - h.Time.GetUtcNow());

        var all = await h.Services.GetRequiredService<IAlertSource>().FindAsync(None);

        var problem = Assert.Single(all);
        Assert.Equal($"order:stuck:{order.OrderId:N}:payout", problem.Key);
        Assert.Equal("1 order whose merchant has not been paid on time", AlertKeys.Describe(all.Select(entry => entry.Key)));
    }

    private static string Short(Guid id) => id.ToString("N", CultureInfo.InvariantCulture)[..8].ToUpperInvariant();

    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(ProcessorHarness h) =>
        await h.Services.GetServices<IAlertCheck>().OfType<OrderPayoutAlertChecks>().Single().FindAsync(None);

    /// <summary>An order paid by card, with its crypto bought and the merchant not yet paid (waiting for its due time, or for a custodian that is down).</summary>
    private static async Task<PaymentOrder> PaidAsync(
        ProcessorHarness h, string client = Client, string address = ProcessorHarness.Address, decimal amount = 10_000m, TimeSpan? waitBeforePaying = null)
    {
        var order = await h.CreateOrderAsync(amount, client: client, address: address);
        if (waitBeforePaying is { } wait)
        {
            h.Time.Advance(wait);
        }

        Assert.True((await h.StartCardAsync(order, "4111 1111 1111 1111")).IsPaid);
        var stored = await h.Orders.FindAsync(order.OrderId, None) ?? throw new InvalidOperationException("The order is not stored.");
        Assert.Equal(OrderStatus.CryptoPurchased, stored.Status);
        return stored;
    }

    private ProcessorHarness Harness(
        Dictionary<string, string?>? settings = null, Dictionary<string, string?>? more = null, Action<IServiceCollection, Microsoft.Extensions.Configuration.IConfiguration>? configure = null)
    {
        var values = new Dictionary<string, string?>(settings ?? []);
        foreach (var (key, value) in more ?? [])
        {
            values[key] = value;
        }

        var harness = new ProcessorHarness(values, configure: configure);
        _harnesses.Add(harness);
        return harness;
    }

    private static Dictionary<string, string?> Daily(string cutOff, int delayDays) => new()
    {
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = cutOff,
        ["Gateway:Settlement:Schedule:DelayDays"] = delayDays.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>An order store that holds one order and nothing else, as the check reads it.</summary>
    private sealed class OneOrder(PaymentOrder order) : IOrderStore
    {
        public Task AddAsync(PaymentOrder newOrder, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PaymentOrder?> FindAsync(Guid orderId, CancellationToken cancellationToken) =>
            Task.FromResult<PaymentOrder?>(orderId == order.OrderId ? order : null);

        public Task SaveAsync(PaymentOrder changed, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<OrderStatus> statuses, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>(statuses.Contains(order.Status) ? [order.OrderId] : []);

        public Task<CustomerVolume> GetCustomerVolumeAsync(
            string clientId, string customerId, AssetId pivotCurrency, DateTimeOffset daySince, DateTimeOffset monthSince, Guid excludeOrderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>An order store that lets the sweep send everything that is due right after it has listed the orders, as a sweep might between a list and a read.</summary>
    private sealed class SweepsAfterListing(IOrderStore inner, Func<IReadOnlyList<Guid>, Task> sweep) : IOrderStore
    {
        public Task AddAsync(PaymentOrder order, CancellationToken cancellationToken) => inner.AddAsync(order, cancellationToken);

        public Task<PaymentOrder?> FindAsync(Guid orderId, CancellationToken cancellationToken) => inner.FindAsync(orderId, cancellationToken);

        public Task SaveAsync(PaymentOrder order, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            inner.SaveAsync(order, journalEntries, cancellationToken);

        public async Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<OrderStatus> statuses, CancellationToken cancellationToken)
        {
            var ids = await inner.FindByStatusAsync(statuses, cancellationToken);
            await sweep(ids);
            return ids;
        }

        public Task<CustomerVolume> GetCustomerVolumeAsync(
            string clientId, string customerId, AssetId pivotCurrency, DateTimeOffset daySince, DateTimeOffset monthSince, Guid excludeOrderId, CancellationToken cancellationToken) =>
            inner.GetCustomerVolumeAsync(clientId, customerId, pivotCurrency, daySince, monthSince, excludeOrderId, cancellationToken);
    }
}
