using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The merchants that owe the gateway something, as a reviewer is shown them, through the real services and the in-memory books:
/// what each owes and since when, the one that has owed longest first, and whether any payment of the merchant is waiting to be paid
/// out, which is what would take the debt out of a settlement.
/// </summary>
public sealed class MerchantsThatOweTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Other = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = StablecoinSteps.Harness(new Dictionary<string, string?>
    {
        // These tests pay many orders of two merchants with one test card; the limits on that have their own tests.
        ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
        ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
        ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
    });

    public void Dispose() => _h.Dispose();

    private MerchantAccountService Accounts => _h.Services.GetRequiredService<MerchantAccountService>();

    private Task<MerchantRefund> Refund(PaymentOrder order, decimal amount, string client = Client) =>
        _h.Refunds.RefundAsync(client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    [Fact]
    public async Task AMerchantThatOwes_IsListedWithWhatItOwesAndSinceWhen_AndOneThatOwesNothingIsNot()
    {
        var order = await _h.CompletedOrderAsync();
        await _h.CompletedOrderAsync(4_000m, PaymentMethod.Card, Other); // paid in full, and never refunded
        _h.Time.Advance(TimeSpan.FromDays(1));
        await Refund(order, 2_500m);
        var owedSince = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromDays(2));

        var merchant = Assert.Single(await Accounts.ListOwingAsync(nothingWaitingOnly: false, None));

        Assert.Equal(Client, merchant.ClientId);
        var debt = Assert.Single(merchant.Debts);
        Assert.Equal(("2500.00 INR", owedSince), (debt.Owed.ToString(), debt.Since));
        Assert.Equal(owedSince, merchant.OwingSince);
        Assert.Null(merchant.NextSettlementAt);
        Assert.True(merchant.NothingWaiting); // it was paid in full, so nothing is left to take the debt from
        Assert.Equal([Client], (await Accounts.ListOwingAsync(nothingWaitingOnly: true, None)).Select(listed => listed.ClientId)); // so it is in the shorter list too
    }

    [Fact]
    public async Task TheMerchantThatHasOwedLongest_IsListedFirst_WhateverItsName_AndOwingMoreOnTopDoesNotRestartItsDebt()
    {
        var ours = await _h.CompletedOrderAsync();
        var theirs = await _h.CompletedOrderAsync(4_000m, PaymentMethod.Card, Other);
        await Refund(theirs, 1_000m, Other);                   // client-b owes first
        var theirsSince = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromDays(1));
        await Refund(ours, 2_500m);                            // client-a a day later
        var oursSince = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromDays(1));
        await Refund(theirs, 500m, Other);                     // more on top of a debt that is already old

        var list = await Accounts.ListOwingAsync(nothingWaitingOnly: false, None);

        Assert.Equal([Other, Client], list.Select(merchant => merchant.ClientId));
        Assert.Equal([theirsSince, oursSince], list.Select(merchant => merchant.OwingSince));
        Assert.Equal(["1500.00 INR", "2500.00 INR"], list.Select(merchant => Assert.Single(merchant.Debts).Owed.ToString()));
        Assert.Equal([theirsSince, oursSince], list.Select(merchant => Assert.Single(merchant.Debts).Since));
    }

    [Fact]
    public async Task MerchantsThatHaveOwedSinceTheSameMoment_AreListedByMerchant()
    {
        var ours = await _h.CompletedOrderAsync();
        var theirs = await _h.CompletedOrderAsync(4_000m, PaymentMethod.Card, Other);
        await Refund(theirs, 1_000m, Other);
        await Refund(ours, 2_500m);

        var list = await Accounts.ListOwingAsync(nothingWaitingOnly: false, None);

        Assert.Equal([Client, Other], list.Select(merchant => merchant.ClientId));
        Assert.Equal(list[0].OwingSince, list[1].OwingSince);
    }

    [Fact]
    public async Task ADebtTheNextCardSettlementTakes_IsNoLongerListed()
    {
        var order = await _h.CompletedOrderAsync();
        await Refund(order, 2_500m);
        Assert.Single(await Accounts.ListOwingAsync(nothingWaitingOnly: false, None));

        await _h.CompletedOrderAsync(); // its settlement takes what the merchant owes and the merchant is sent the rest

        Assert.Empty(await Accounts.ListOwingAsync(nothingWaitingOnly: false, None));
        Assert.Empty((await Accounts.GetBalanceAsync(Client, None)).Balance.OwedToGateway);
    }

    [Fact]
    public async Task ADebtThatASettlementInStablecoinsTakesPartOf_StaysListedFromItsOwnDay_UntilANewerOneTakesTheRest()
    {
        var order = await _h.CompletedOrderAsync();
        await Refund(order, 2_500m);
        var owedSince = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromDays(1));

        var small = await StablecoinSteps.PaidAsync(_h, 2_000m); // worth less than the debt: all of it is taken, and nothing is sent

        var left = Assert.Single(Assert.Single(await Accounts.ListOwingAsync(nothingWaitingOnly: false, None)).Debts);
        Assert.Equal(CryptoPaymentStatus.Completed, small.Status);
        Assert.Equal(2_500m - small.SetOff!.Repaid.Amount, left.Owed.Amount);
        Assert.Equal(owedSince, left.Since); // repaying part of it is not a new debt
        _h.Time.Advance(TimeSpan.FromDays(1));

        var big = await StablecoinSteps.PaidAsync(_h, 10_000m);

        Assert.Equal(left.Owed.Amount, big.SetOff!.Repaid.Amount);
        Assert.Empty(await Accounts.ListOwingAsync(nothingWaitingOnly: false, None));
    }

    [Fact]
    public async Task AMerchantThatOwesInTwoCurrencies_IsOwingSinceItsOldestDebt_AndEachDebtHasItsOwnStart()
    {
        var order = await _h.CompletedOrderAsync();
        await Refund(order, 2_500m); // it owes rupees from now
        var rupeesSince = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromDays(3));
        var dollarsSince = _h.Time.GetUtcNow();
        await PostAsync(order.OrderId, EntryKinds.FiatRefunded, EntrySide.Debit, new Money(12.5m, Fixtures.Usd), dollarsSince); // and dollars three days later
        _h.Time.Advance(TimeSpan.FromDays(1));

        var merchant = Assert.Single(await Accounts.ListOwingAsync(nothingWaitingOnly: false, None));

        Assert.Equal(rupeesSince, merchant.OwingSince); // the debt that has lasted longest, not the newest one
        Assert.Equal(
            [("2500.00 INR", rupeesSince), ("12.50 USD", dollarsSince)],
            merchant.Debts.Select(debt => (debt.Owed.ToString(), debt.Since)));
    }

    [Fact]
    public async Task TheBooksList_IsByMerchantAndThenCurrency_AndLeavesOutAMerchantWhoseDebtIsRepaidToTheLastPaisa()
    {
        var books = _h.Services.GetRequiredService<IMerchantLedger>();
        var ours = await _h.CompletedOrderAsync();
        var theirs = await _h.CompletedOrderAsync(4_000m, PaymentMethod.Card, Other);
        await PostAsync(ours.OrderId, EntryKinds.FiatRefunded, EntrySide.Debit, new Money(12.5m, Fixtures.Usd), _h.Time.GetUtcNow()); // client-a owes dollars
        await Refund(theirs, 1_000m, Other);                                                                                            // client-b owes rupees

        // By merchant first: client-a comes before client-b, though rupees sort before dollars.
        Assert.Equal([(Client, "12.50 USD"), (Other, "1000.00 INR")], (await books.ListOwingAsync(None)).Select(row => (row.ClientId, row.Owed.ToString())));

        await PostAsync(theirs.OrderId, EntryKinds.SettlementSetOff, EntrySide.Credit, new Money(1_000m, Fixtures.Inr), _h.Time.GetUtcNow()); // client-b repays all of it

        Assert.Equal([(Client, "12.50 USD")], (await books.ListOwingAsync(None)).Select(row => (row.ClientId, row.Owed.ToString())));
    }

    [Fact]
    public async Task AMerchantWhoseDebtIsRepaidWhileTheListIsBeingMade_IsLeftOut_NotListedWithNothing()
    {
        var order = await _h.CompletedOrderAsync();
        await Refund(order, 2_500m);
        var books = new RepaysAfterListing(
            _h.Services.GetRequiredService<IMerchantLedger>(),
            () => PostAsync(order.OrderId, EntryKinds.SettlementSetOff, EntrySide.Credit, new Money(2_500m, Fixtures.Inr), _h.Time.GetUtcNow()));
        var accounts = new MerchantAccountService(books, _h.Services.GetRequiredService<IOptions<ReconciliationOptions>>(), _h.Time);

        // The first read says the merchant owes; by the second its debt is repaid.
        Assert.Empty(await accounts.ListOwingAsync(nothingWaitingOnly: false, None));
        Assert.Empty(await accounts.ListOwingAsync(nothingWaitingOnly: true, None));
    }

    /// <summary>One line on a merchant's receivable account posted against one of its orders: what it owes in a currency the real flows cannot reach here.</summary>
    private Task PostAsync(Guid orderId, string kind, EntrySide side, Money amount, DateTimeOffset at)
    {
        var receivable = new LedgerAccount(AccountCodes.ReceivableFromMerchants, amount.Asset.Id);
        var counter = LedgerAccount.PspClearing("test", amount.Asset.Id);
        var entry = side == EntrySide.Debit
            ? new JournalEntryBuilder().Debit(receivable, amount).Credit(counter, amount).Build(kind, orderId, at)
            : new JournalEntryBuilder().Credit(receivable, amount).Debit(counter, amount).Build(kind, orderId, at);
        return _h.Ledger.AppendAsync(entry, None);
    }
}

/// <summary>The real books, except that something is posted right after the list of merchants that owe is read: a repayment between two reads.</summary>
internal sealed class RepaysAfterListing(IMerchantLedger inner, Func<Task> repay) : IMerchantLedger
{
    public Task<IReadOnlyList<JournalEntry>> ListEntriesAsync(string clientId, CancellationToken cancellationToken) =>
        inner.ListEntriesAsync(clientId, cancellationToken);

    public Task<IReadOnlyList<JournalEntry>> ListUnattributedAsync(CancellationToken cancellationToken) => inner.ListUnattributedAsync(cancellationToken);

    public Task<decimal> OwedAsync(string clientId, AssetId asset, CancellationToken cancellationToken) => inner.OwedAsync(clientId, asset, cancellationToken);

    public Task<DateTimeOffset?> NextSettlementDueAsync(string clientId, CancellationToken cancellationToken) =>
        inner.NextSettlementDueAsync(clientId, cancellationToken);

    public async Task<IReadOnlyList<MerchantOwed>> ListOwingAsync(CancellationToken cancellationToken)
    {
        var owing = await inner.ListOwingAsync(cancellationToken);
        await repay();
        return owing;
    }
}

/// <summary>A merchant on a daily payout schedule: a payment that waits for its day is something a debt will be taken from.</summary>
public sealed class MerchantsThatOweOnAScheduleTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private static readonly CancellationToken None = CancellationToken.None;

    // Orders paid at 12:00 on 24 November, before the 18:00 cut-off, fall due at the 24th's cut-off plus a day.
    private static readonly DateTimeOffset OrdersDue = new(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);

    private readonly ProcessorHarness _h = StablecoinSteps.Harness(new Dictionary<string, string?>
    {
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = "18:00",
        ["Gateway:Settlement:Schedule:DelayDays"] = "1",
    });

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AMerchantWithAPaymentWaitingForItsDay_HasSomethingToTakeItsDebtFrom_AndIsLeftOutWhenOnlyThoseWithNothingWaitingAreAsked()
    {
        var accounts = _h.Services.GetRequiredService<MerchantAccountService>();
        var payments = _h.Services.GetRequiredService<CryptoPaymentService>();
        var first = (await StablecoinSteps.OrdersPaidOutAsync(_h, OrdersDue, 1))[0];
        await _h.Refunds.RefundAsync(Client, first.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), None);
        var owedSince = _h.Time.GetUtcNow();
        Assert.True((await accounts.ListOwingAsync(nothingWaitingOnly: true, None)).Single().NothingWaiting); // nothing waits yet

        _h.Time.Advance(TimeSpan.FromMinutes(1)); // after the cut-off, so the next payment waits for a later day
        var payment = await StablecoinSteps.DepositedAsync(_h, 10_000m);
        await payments.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);

        var merchant = Assert.Single(await accounts.ListOwingAsync(nothingWaitingOnly: false, None));
        Assert.Equal(payment.SettlementDueAt, merchant.NextSettlementAt);
        Assert.False(merchant.NothingWaiting);
        Assert.Equal(owedSince, merchant.OwingSince);
        Assert.Empty(await accounts.ListOwingAsync(nothingWaitingOnly: true, None));

        _h.Time.Advance(payment.SettlementDueAt!.Value - _h.Time.GetUtcNow());
        await payments.ProcessPendingAsync(None); // the payment falls due and takes the debt

        Assert.Empty(await accounts.ListOwingAsync(nothingWaitingOnly: false, None));
    }
}

/// <summary>
/// When a merchant that owes the gateway money is reported to a person: once it has owed for the settings' number of days and no
/// payment of it waits to be paid out, whole days in words, and never an amount.
/// </summary>
public sealed class MerchantDebtAlertTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Other = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly List<ProcessorHarness> _harnesses = [];

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            harness.Dispose();
        }
    }

    [Theory]
    [InlineData(604_799, null)]     // a second short of the week
    [InlineData(604_800, "7 days")]
    [InlineData(691_199, "7 days")] // whole days, never rounded up
    [InlineData(691_200, "8 days")]
    [InlineData(2_592_000, "30 days")]
    public async Task AMerchantThatOwesAndHasNothingWaiting_IsReportedOnceItHasOwedAWeek_WithTheDaysInWordsAndNoAmount(int seconds, string? days)
    {
        var h = Harness();
        await OweAsync(h, Client, 2_500m);
        h.Time.Advance(TimeSpan.FromSeconds(seconds));

        var problems = await ProblemsAsync(h);

        if (days is null)
        {
            Assert.Empty(problems);
            return;
        }

        var problem = Assert.Single(problems);
        Assert.Equal(($"merchant:{Client}:owes", AlertSeverity.Warning), (problem.Key, problem.Severity));
        Assert.Equal(
            $"Merchant {Client} has owed the gateway money for {days} and has no payment waiting to be paid out, so nothing can take it out of a settlement. " +
            "The merchants that owe are in the reviewer's list.",
            problem.Text);
        Assert.DoesNotContain("2500", problem.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTimeAMerchantMayOweBeforeItIsReported_ComesFromTheSettings()
    {
        var h = Harness(new Dictionary<string, string?> { ["Gateway:Alerts:MerchantOwesAfterDays"] = "2" });
        await OweAsync(h, Client, 2_500m);

        h.Time.Advance(TimeSpan.FromDays(2) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(h));

        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.StartsWith($"Merchant {Client} has owed the gateway money for 2 days", Assert.Single(await ProblemsAsync(h)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AllTheMerchantsOldEnoughAreReported_TheLongestFirst_AndTheOnesNotYetOldEnoughAreNot()
    {
        var h = Harness();
        await OweAsync(h, Other, 1_000m);         // client-b first
        h.Time.Advance(TimeSpan.FromDays(3));
        await OweAsync(h, Client, 2_500m);        // client-a three days later

        h.Time.Advance(TimeSpan.FromDays(4));     // client-b has owed 7 days, client-a 4
        Assert.Equal([$"merchant:{Other}:owes"], (await ProblemsAsync(h)).Select(problem => problem.Key));

        h.Time.Advance(TimeSpan.FromDays(3));     // 10 and 7
        var both = await ProblemsAsync(h);
        Assert.Equal([$"merchant:{Other}:owes", $"merchant:{Client}:owes"], both.Select(problem => problem.Key));
        Assert.Contains("for 10 days", both[0].Text, StringComparison.Ordinal);
        Assert.Contains("for 7 days", both[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADebtTheMerchantsNextSettlementTakes_IsNoLongerReported()
    {
        var h = Harness();
        await OweAsync(h, Client, 2_500m);
        h.Time.Advance(TimeSpan.FromDays(8));
        Assert.Single(await ProblemsAsync(h));

        await StablecoinSteps.PaidAsync(h, 10_000m); // its settlement takes all of what the merchant owed

        Assert.Empty(await ProblemsAsync(h));
    }

    [Fact]
    public async Task AMerchantThatHasAPaymentWaitingToBePaidOut_IsNotReported_HoweverLongItHasOwed()
    {
        using var h = StablecoinSteps.Harness(Settings(new Dictionary<string, string?>
        {
            ["Gateway:Settlement:Schedule:Mode"] = "Daily",
            ["Gateway:Settlement:Schedule:CutOff"] = "18:00",
            ["Gateway:Settlement:Schedule:DelayDays"] = "1",
        }));
        var payments = h.Services.GetRequiredService<CryptoPaymentService>();
        var first = (await StablecoinSteps.OrdersPaidOutAsync(h, new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.Zero), 1))[0];
        await h.Refunds.RefundAsync(Client, first.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), None);
        h.Time.Advance(TimeSpan.FromDays(8) + TimeSpan.FromMinutes(1));
        Assert.Single(await ProblemsAsync(h)); // it has owed eight days and nothing waits

        var payment = await StablecoinSteps.DepositedAsync(h, 10_000m);
        await payments.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status); // now something waits, and will take the debt on its day

        Assert.Empty(await ProblemsAsync(h));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(365, true)]
    [InlineData(366, false)]
    public void TheDaysAMerchantMayOweBeforeItIsReported_AreOneToThreeHundredAndSixtyFive(int days, bool allowed)
    {
        var result = new AlertOptionsValidator().Validate(null, new AlertOptions { MerchantOwesAfterDays = days });

        Assert.Equal(allowed, result.Succeeded);
        if (!allowed)
        {
            Assert.Contains("MerchantOwesAfterDays", Assert.Single(result.Failures!), StringComparison.Ordinal);
        }
    }

    /// <summary>The merchant has refunded a payment it was paid for, and so owes the gateway the amount, as of the harness clock.</summary>
    private static async Task OweAsync(ProcessorHarness h, string client, decimal amount)
    {
        var order = await h.CompletedOrderAsync(10_000m, PaymentMethod.Card, client);
        await h.Refunds.RefundAsync(client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);
    }

    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(ProcessorHarness h) =>
        await h.Services.GetServices<IAlertCheck>().OfType<MerchantDebtAlertChecks>().Single().FindAsync(None);

    private static Dictionary<string, string?> Settings(Dictionary<string, string?>? more = null)
    {
        var values = new Dictionary<string, string?>
        {
            // These tests pay many orders of two merchants with one test card; the limits on that have their own tests.
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
            ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
            ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
            ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
        };
        foreach (var (key, value) in more ?? [])
        {
            values[key] = value;
        }

        return values;
    }

    private ProcessorHarness Harness(Dictionary<string, string?>? more = null)
    {
        var harness = StablecoinSteps.Harness(Settings(more));
        _harnesses.Add(harness);
        return harness;
    }
}
