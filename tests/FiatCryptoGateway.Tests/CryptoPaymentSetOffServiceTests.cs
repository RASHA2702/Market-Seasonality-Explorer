using System.Globalization;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What a merchant owes the gateway for refunds and card disputes is taken out of its next payment settled in a stablecoin, through
/// the real services and the simulated chain: the merchant is sent the rest, its debt goes down by what was taken, and the books and
/// the chain agree.
/// </summary>
public sealed class CryptoPaymentSetOffServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string OtherClient = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = StablecoinSteps.Harness();

    public void Dispose() => _h.Dispose();

    private CryptoPaymentService Payments => _h.Services.GetRequiredService<CryptoPaymentService>();

    private SandboxChain Chain => _h.Services.GetRequiredService<SandboxChain>();

    private MerchantAccountService Accounts => _h.Services.GetRequiredService<MerchantAccountService>();

    private FlakyDeposits Flaky => _h.Services.GetRequiredService<FlakyDeposits>();

    private static Asset Usdc => Fixtures.Usdc;

    [Fact]
    public async Task ARefundTheMerchantOwes_IsTakenOutOfItsNextPaymentInStablecoins_AndTheRestIsSent()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 2_500m);
        Assert.Equal(["2500.00 INR"], await OwedAsync(Client));

        var payment = await PaidAsync(10_000m);

        var terms = CryptoFixtures.Terms(payment);
        var rate = payment.Quote.MarketRate;
        var taken = Money.RoundDown(2_500m * rate, Usdc);
        var setOff = payment.SetOff!;
        Assert.Equal((2_500m, "INR", taken, rate), (setOff.Repaid.Amount, setOff.Repaid.Asset.Id.ToString(), setOff.Taken, setOff.Rate));
        Assert.Equal("29.500000", taken.ToFixedString());
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);

        var sent = SentToMerchant(payment, ProcessorHarness.Address);
        Assert.Equal(terms.Amount.Subtract(taken), sent.Amount);
        Assert.Equal("84.911400", sent.Amount.ToFixedString());
        Assert.Equal(sent.Amount, payment.SettlementTransfer!.Amount);
        Assert.Equal(sent.Amount, payment.AmountToSend);
        Assert.Empty(await OwedAsync(Client));

        var entries = await _h.Ledger.ListAsync(payment.PaymentId, None);
        Assert.Equal(
            [EntryKinds.CryptoReceived, EntryKinds.CryptoSettlementDue, EntryKinds.SettlementSetOff, EntryKinds.CryptoSent],
            entries.Select(entry => entry.Kind));
        var balances = LedgerBalances.Compute(entries);
        Assert.Equal(0m, BalanceOf(balances, AccountCodes.PayableToMerchants));
        Assert.Equal(-taken.Amount, BalanceOf(balances, AccountCodes.SetOffClearing, Usdc.Id));
        Assert.Equal(2_500m, BalanceOf(balances, AccountCodes.SetOffClearing, payment.Quote.Price.Asset.Id));
        Assert.All(balances.GroupBy(balance => balance.Asset), asset => Assert.Equal(0m, asset.Sum(balance => balance.DebitMinusCredit)));
    }

    [Fact]
    public async Task ADebtLargerThanTheSettlement_TakesAllOfIt_NothingIsSent_AndTheRestOfTheDebtWaitsForTheNextOne()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 10_000m);

        var payment = await PaidAsync(5_000m);

        var terms = CryptoFixtures.Terms(payment);
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Null(payment.SettlementTransfer);
        Assert.Equal("SETTLED_BY_SET_OFF", payment.Events[^1].Reason);
        Assert.DoesNotContain(Chain.TransfersTo(ProcessorHarness.Address, Usdc), transfer => transfer.From == payment.DepositAddress); // nothing was sent
        var repaid = payment.SetOff!.Repaid.Amount;
        Assert.Equal(terms.Amount, payment.SetOff.Taken);
        Assert.Equal(Money.RoundUp(terms.Amount.Amount / payment.Quote.MarketRate, payment.Quote.Price.Asset).Amount, repaid);
        Assert.Equal([$"{(10_000m - repaid).ToString("0.00", CultureInfo.InvariantCulture)} INR"], await OwedAsync(Client));

        var entries = await _h.Ledger.ListAsync(payment.PaymentId, None);
        Assert.Equal(
            [EntryKinds.CryptoReceived, EntryKinds.CryptoSettlementDue, EntryKinds.SettlementSetOff, EntryKinds.SettlementClosed],
            entries.Select(entry => entry.Kind));
        Assert.Equal(0m, BalanceOf(LedgerBalances.Compute(entries), AccountCodes.PayableToMerchants));

        // The next payment takes the rest of the debt, and the merchant is sent what is left of that one.
        var next = await PaidAsync(10_000m);
        Assert.Equal(10_000m - repaid, next.SetOff!.Repaid.Amount);
        Assert.Empty(await OwedAsync(Client));
        Assert.Equal(CryptoPaymentStatus.Completed, next.Status);
        Assert.NotNull(next.SettlementTransfer);
        Assert.Equal(CryptoFixtures.Terms(next).Amount.Subtract(next.SetOff.Taken), SentToMerchant(next, ProcessorHarness.Address).Amount);
    }

    [Fact]
    public async Task NothingOwed_TakesNothing_TheDecisionIsKept_AndTheWholeSettlementIsSent()
    {
        var payment = await PaidAsync(10_000m);

        Assert.NotNull(payment.SetOff);
        Assert.False(payment.SetOff.TakesAnything);
        Assert.Equal(CryptoFixtures.Terms(payment).Amount, SentToMerchant(payment, ProcessorHarness.Address).Amount);
        Assert.Equal(
            [EntryKinds.CryptoReceived, EntryKinds.CryptoSettlementDue, EntryKinds.CryptoSent],
            (await _h.Ledger.ListAsync(payment.PaymentId, None)).Select(entry => entry.Kind));
    }

    [Fact]
    public async Task AnotherMerchantsDebt_IsNeverTakenOutOfThisMerchantsPayment_AndEachMerchantRepaysItsOwn()
    {
        var theirs = await _h.CompletedOrderAsync(client: OtherClient);
        await _h.Refunds.RefundAsync(OtherClient, theirs.OrderId, new RefundCommand(4_000m, "INR", "Item returned by the customer."), None);

        var mine = await PaidAsync(10_000m);

        Assert.False(mine.SetOff!.TakesAnything);
        Assert.Equal(CryptoFixtures.Terms(mine).Amount, SentToMerchant(mine, ProcessorHarness.Address).Amount);
        Assert.Equal(["4000.00 INR"], await OwedAsync(OtherClient));

        var theirPayment = await PaidAsync(10_000m, OtherClient, ProcessorHarness.OtherAddress);

        Assert.Equal(4_000m, theirPayment.SetOff!.Repaid.Amount);
        Assert.Empty(await OwedAsync(OtherClient));
    }

    [Fact]
    public async Task ACardDisputeTheMerchantOwes_IsTakenTooJustLikeARefund()
    {
        var first = await _h.CompletedOrderAsync();
        await _h.DisputeSimulator.OpenAsync(Client, first.OrderId, 3_000m, CardDisputeReason.Fraud, None);
        Assert.Equal(["3000.00 INR"], await OwedAsync(Client));

        var payment = await PaidAsync(10_000m);

        Assert.Equal(3_000m, payment.SetOff!.Repaid.Amount);
        Assert.Empty(await OwedAsync(Client));
    }

    [Fact]
    public async Task TakingWhatIsOwed_HappensUnderTheMerchantsRefundsLock_OncePerSettlement_AndReleasesIt()
    {
        var payment = await PaidAsync(10_000m);

        Assert.Equal(1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
        Assert.False(_h.Locks.IsHeld(OrderLockKeys.Refunds(Client)));
        Assert.Empty(_h.Locks.Nested); // never together with the payment's own lock

        // Run again, the payment takes nothing more and does not ask again.
        await Payments.ProcessAsync(payment.PaymentId, None);
        await Payments.ProcessPendingAsync(None);
        Assert.Equal(1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
    }

    [Fact]
    public async Task TheMerchantsStatement_ShowsWhatWasTakenAndTheDebtRepaid_AndItsBalanceAddsUp()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 2_500m);
        var payment = await PaidAsync(10_000m);

        var statement = (await Accounts.GetStatementAsync(Client, null, null, null, null, None)).Statement;
        var balance = (await Accounts.GetBalanceAsync(Client, None)).Balance;

        Assert.Contains(statement.Totals, total => total.Type == MerchantMovementType.OwedRepaid && total.Amount == payment.SetOff!.Repaid);
        Assert.Contains(statement.Totals, total => total.Type == MerchantMovementType.SettlementSetOff && total.Amount == payment.SetOff!.Taken);
        Assert.DoesNotContain(statement.Totals, total => total.Type == MerchantMovementType.Other);
        Assert.Empty(balance.WaitingToSettle);
        Assert.Empty(balance.OwedToGateway);
    }

    [Fact]
    public async Task PaymentsWithASetOff_ReconcileCleanly_AgainstTheCustodyPartnersReport_WhetherPartOrAllWasTaken()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 10_000m);
        var whole = await PaidAsync(5_000m);
        var part = await PaidAsync(10_000m);
        Assert.Null(whole.SettlementTransfer);
        Assert.NotNull(part.SettlementTransfer);

        // The custody partner reports the two deposits and the one payout it really sent, which is less than the settlement.
        _h.Time.Advance(TimeSpan.FromDays(1));
        var day = BusinessDay.Of(Fixtures.Start, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));
        var run = Assert.Single(
            await _h.Services.GetRequiredService<ReconciliationService>().RunAsync(day, None),
            candidate => candidate.Provider == SandboxCustodyProvider.ProviderName);

        Assert.Empty(run.Discrepancies);
        Assert.Equal(run.ReportLines, run.Matched);
        Assert.Equal(run.LedgerEntries, run.Matched);
        Assert.Contains(await _h.Ledger.ListAsync(part.PaymentId, None), entry => entry.Kind == EntryKinds.CryptoSent && entry.External?.Id == part.SettlementTransfer!.TransactionHash);
    }

    [Fact]
    public async Task AFailedSend_KeepsTheDecision_AndTheRetrySendsTheSameAmountWithoutDecidingAgain()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 2_500m);
        var asked = _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client));
        var payment = await StablecoinSteps.DepositedAsync(_h, 10_000m);

        Flaky.FailSettlement = true;
        await Payments.ProcessPendingAsync(None); // received, approved and set off, then the custody partner does not answer

        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        var decided = payment.SetOff!;
        Assert.Equal(2_500m, decided.Repaid.Amount);
        Assert.Empty(await OwedAsync(Client)); // counted as repaid, so a refund made now cannot spend it twice
        Assert.DoesNotContain(Chain.TransfersTo(ProcessorHarness.Address, Usdc), transfer => transfer.From == payment.DepositAddress);

        Flaky.FailSettlement = false;
        await Payments.ProcessPendingAsync(None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
        Assert.Same(decided, payment.SetOff);
        Assert.Equal(CryptoFixtures.Terms(payment).Amount.Subtract(decided.Taken), SentToMerchant(payment, ProcessorHarness.Address).Amount);
        Assert.Equal(asked + 1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
        Assert.Single(await _h.Ledger.ListAsync(payment.PaymentId, None), entry => entry.Kind == EntryKinds.SettlementSetOff);
    }

    private Task<CryptoPaymentOrder> PaidAsync(decimal inr, string client = Client, string address = ProcessorHarness.Address) =>
        StablecoinSteps.PaidAsync(_h, inr, client, address);

    private SandboxTransfer SentToMerchant(CryptoPaymentOrder payment, string address) =>
        Chain.TransfersTo(address, Usdc).Single(transfer => transfer.From == payment.DepositAddress);

    private Task<MerchantRefund> RefundAsync(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    private async Task<IReadOnlyList<string>> OwedAsync(string client) =>
        [.. (await Accounts.GetBalanceAsync(client, None)).Balance.OwedToGateway.Select(money => money.ToString())];

    private static decimal BalanceOf(IReadOnlyList<AccountBalance> balances, string account, AssetId? asset = null) =>
        balances.Where(balance => balance.Account == account && (asset is null || balance.Asset == asset)).Sum(balance => balance.DebitMinusCredit);
}

/// <summary>
/// On a payout schedule a payment in a stablecoin waits for its day, and what the merchant owes is decided when the payment falls
/// due, not when it was approved: a debt that appears while it waits is taken too, and nothing is decided before the time.
/// </summary>
public sealed class CryptoPaymentSetOffScheduleTests : IDisposable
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

    private CryptoPaymentService Payments => _h.Services.GetRequiredService<CryptoPaymentService>();

    private SandboxChain Chain => _h.Services.GetRequiredService<SandboxChain>();

    [Fact]
    public async Task APaymentWaitingForItsDay_IsNotSetOffYet_AndTakesWhatIsOwedWhenItFallsDue_NotWhatWasOwedBefore()
    {
        var (first, second) = await TwoOrdersPaidOutAsync();
        await _h.Refunds.RefundAsync(Client, first.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), None);

        _h.Time.Advance(TimeSpan.FromMinutes(1)); // after the cut-off, so the payment waits for a later day
        var payment = await StablecoinSteps.DepositedAsync(_h, 10_000m);
        await Payments.ProcessAsync(payment.PaymentId, None);
        var due = payment.SettlementDueAt!.Value;
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        Assert.True(due > _h.Time.GetUtcNow());
        Assert.Null(payment.SetOff);

        // Another debt appears while the payment waits.
        await _h.Refunds.RefundAsync(Client, second.OrderId, new RefundCommand(1_000m, "INR", "Item returned by the customer."), None);

        _h.Time.Advance(due - _h.Time.GetUtcNow() - TimeSpan.FromSeconds(1));
        var asked = _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client));
        await Payments.ProcessPendingAsync(None);
        Assert.Null(payment.SetOff); // one second early: nothing is decided, and the merchant's lock is not even asked for
        Assert.Equal(asked, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));

        _h.Time.Advance(TimeSpan.FromSeconds(1));
        await Payments.ProcessPendingAsync(None);

        var setOff = payment.SetOff!;
        Assert.Equal(3_500m, setOff.Repaid.Amount);
        Assert.Equal(due, setOff.DecidedAt);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
        var sent = Chain.TransfersTo(ProcessorHarness.Address, Fixtures.Usdc).Single(transfer => transfer.From == payment.DepositAddress);
        Assert.Equal(CryptoFixtures.Terms(payment).Amount.Subtract(setOff.Taken), sent.Amount);
    }

    private async Task<(PaymentOrder First, PaymentOrder Second)> TwoOrdersPaidOutAsync()
    {
        var orders = await StablecoinSteps.OrdersPaidOutAsync(_h, OrdersDue, 2);
        return (orders[0], orders[1]);
    }
}

/// <summary>Payments in stablecoins on top of the card and UPI harness, for the tests of a merchant's debt being taken out of them.</summary>
internal static class StablecoinSteps
{
    private const string Payer = "0x5555555555555555555555555555555555555555";
    private const int Required = 12; // blocks for Ethereum in the sandbox
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>The processor harness with payments in crypto added, and a custody partner that can be made to fail to send.</summary>
    public static ProcessorHarness Harness(IDictionary<string, string?>? settings = null) =>
        new(settings, configure: (services, configuration) =>
        {
            services.AddCryptoPayments(configuration);
            services.AddSingleton<FlakyDeposits>();
            services.AddSingleton<ICryptoPaymentProvider>(provider =>
                new FlakyCryptoProvider(provider.GetRequiredService<SandboxCryptoPaymentProvider>(), provider.GetRequiredService<FlakyDeposits>()));
        });

    /// <summary>
    /// <paramref name="count"/> card orders of the merchant, paid at the start, sent to it when they fall due at <paramref name="due"/>
    /// and confirmed: payments that are paid out and can be refunded.
    /// </summary>
    public static async Task<IReadOnlyList<PaymentOrder>> OrdersPaidOutAsync(ProcessorHarness harness, DateTimeOffset due, int count)
    {
        var orders = new List<PaymentOrder>();
        for (var index = 0; index < count; index++)
        {
            var order = await harness.CreateOrderAsync();
            Assert.True((await harness.StartCardAsync(order, "4111 1111 1111 1111")).IsPaid);
            orders.Add(order);
        }

        harness.Time.Advance(due - harness.Time.GetUtcNow());
        await harness.OnRamp.ProcessPendingOrdersAsync(None);
        foreach (var order in orders)
        {
            var sent = await harness.Orders.FindAsync(order.OrderId, None) ?? throw new InvalidOperationException("The order is not stored.");
            var completed = await harness.OnRamp.RecordConfirmationsAsync(ProcessorHarness.Client, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
            Assert.Equal(OrderStatus.Completed, completed.Status);
        }

        return orders;
    }

    /// <summary>A payment of <paramref name="inr"/> rupees with the customer's deposit sent and confirmed on the chain, not yet processed.</summary>
    public static async Task<CryptoPaymentOrder> DepositedAsync(
        ProcessorHarness harness, decimal inr, string client = ProcessorHarness.Client, string address = ProcessorHarness.Address)
    {
        var settlement = harness.Services.GetRequiredService<SettlementService>();
        var (wallet, _) = await settlement.RegisterAsync(client, "ethereum", address, null, None);
        if (wallet.Status == SettlementWalletStatus.UnderReview)
        {
            await settlement.ApproveAsync(wallet.WalletId, "officer", "Test wallet, approved for this scenario.", None);
        }

        var payment = await harness.Services.GetRequiredService<CryptoPaymentService>()
            .CreateAsync(client, new CreateCryptoPaymentCommand("INR", inr, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);
        var chain = harness.Services.GetRequiredService<SandboxChain>();
        chain.Send(Payer, payment.DepositAddress!, payment.Quote.PayAmount);
        chain.Mine(Required);
        return payment;
    }

    /// <summary>A payment taken all the way: received, approved, set off, sent and confirmed (or, with nothing left to send, closed).</summary>
    public static async Task<CryptoPaymentOrder> PaidAsync(
        ProcessorHarness harness, decimal inr, string client = ProcessorHarness.Client, string address = ProcessorHarness.Address)
    {
        var payment = await DepositedAsync(harness, inr, client, address);
        var payments = harness.Services.GetRequiredService<CryptoPaymentService>();
        await payments.ProcessAsync(payment.PaymentId, None);
        harness.Services.GetRequiredService<SandboxChain>().Mine(Required);
        await payments.ProcessAsync(payment.PaymentId, None);
        return payment;
    }
}
