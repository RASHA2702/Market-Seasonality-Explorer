using System.Globalization;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What a merchant owes the gateway for refunds and card disputes is taken out of its next card or UPI settlement, through the real
/// services: the merchant is sent the rest, its debt goes down by what was taken, and the books and the custodian agree.
/// </summary>
public sealed class SettlementSetOffServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string OtherClient = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = new();

    public void Dispose() => _h.Dispose();

    private MerchantAccountService Accounts => _h.Services.GetRequiredService<MerchantAccountService>();

    private SandboxCustodyProvider Custody => _h.Services.GetRequiredService<SandboxCustodyProvider>();

    [Fact]
    public async Task ARefundTheMerchantOwes_IsTakenOutOfItsNextSettlement_AndTheRestIsSent()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 2_500m);
        Assert.Equal(["2500.00 INR"], await OwedAsync(Client));

        var order = await _h.CompletedOrderAsync();

        var rate = order.Quote.MarketRate;
        var taken = Money.RoundDown(2_500m * rate, order.Quote.DestinationAmount.Asset);
        var setOff = order.SetOff!;
        Assert.Equal((2_500m, "INR", taken, rate), (setOff.Repaid.Amount, setOff.Repaid.Asset.Id.ToString(), setOff.Taken, setOff.Rate));
        Assert.Equal(order.Quote.DestinationAmount.Subtract(taken), order.Transfer!.Amount);
        Assert.Equal(order.Transfer.Amount, Custody.Movements().Single(line => line.OrderId == order.OrderId).Amount); // what was really sent
        Assert.Empty(await OwedAsync(Client));

        var balances = LedgerBalances.Compute(await _h.Ledger.ListAsync(order.OrderId, None));
        Assert.Equal(0m, BalanceOf(balances, AccountCodes.PayableToMerchants));
        Assert.Equal(-taken.Amount, BalanceOf(balances, AccountCodes.SetOffClearing, order.Quote.DestinationAmount.Asset.Id));
        Assert.Equal(2_500m, BalanceOf(balances, AccountCodes.SetOffClearing, first.Quote.SourceAmount.Asset.Id));
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.SettlementSetOff));
    }

    [Fact]
    public async Task ADebtLargerThanTheSettlement_TakesAllOfIt_NothingIsSent_AndTheRestOfTheDebtWaitsForTheNextOne()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 10_000m);

        var order = await _h.CompletedOrderAsync(amount: 5_000m);

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Null(order.Transfer);
        Assert.Equal("SETTLED_BY_SET_OFF", order.Events[^1].Reason);
        Assert.DoesNotContain(Custody.Movements(), line => line.OrderId == order.OrderId); // the custodian was never asked to send
        var repaid = order.SetOff!.Repaid.Amount;
        Assert.Equal(order.Quote.DestinationAmount, order.SetOff.Taken);
        Assert.Equal(Money.RoundUp(order.Quote.DestinationAmount.Amount / order.Quote.MarketRate, first.Quote.SourceAmount.Asset).Amount, repaid);
        Assert.Equal([$"{(10_000m - repaid).ToString("0.00", CultureInfo.InvariantCulture)} INR"], await OwedAsync(Client));

        var entries = await _h.Ledger.ListAsync(order.OrderId, None);
        Assert.Equal(
            [EntryKinds.FiatReceived, EntryKinds.CryptoPurchased, EntryKinds.SettlementSetOff, EntryKinds.SettlementClosed],
            entries.Select(entry => entry.Kind));
        Assert.Equal(0m, BalanceOf(LedgerBalances.Compute(entries), AccountCodes.PayableToMerchants));

        // The next settlement takes the rest of the debt, and is sent what is left of it.
        var next = await _h.CompletedOrderAsync();
        Assert.Equal(10_000m - repaid, next.SetOff!.Repaid.Amount);
        Assert.Empty(await OwedAsync(Client));
        Assert.Equal(OrderStatus.Completed, next.Status);
        Assert.NotNull(next.Transfer);
    }

    [Fact]
    public async Task NothingOwed_TakesNothing_TheDecisionIsKept_AndTheWholeSettlementIsSent()
    {
        var order = await _h.CompletedOrderAsync();

        Assert.NotNull(order.SetOff);
        Assert.False(order.SetOff.TakesAnything);
        Assert.Equal(order.Quote.DestinationAmount, order.Transfer!.Amount);
        Assert.Equal(0, await _h.LedgerEntriesAsync(order, EntryKinds.SettlementSetOff));
    }

    [Fact]
    public async Task AnotherMerchantsDebt_IsNeverTakenOutOfThisMerchantsSettlement()
    {
        var theirs = await _h.CompletedOrderAsync(client: OtherClient);
        await _h.Refunds.RefundAsync(OtherClient, theirs.OrderId, new RefundCommand(4_000m, "INR", "Item returned by the customer."), None);

        var mine = await _h.CompletedOrderAsync();

        Assert.False(mine.SetOff!.TakesAnything);
        Assert.Equal(mine.Quote.DestinationAmount, mine.Transfer!.Amount);
        Assert.Equal(["4000.00 INR"], await OwedAsync(OtherClient));
    }

    [Fact]
    public async Task ACardDisputeTheMerchantOwes_IsTakenTooJustLikeARefund()
    {
        var first = await _h.CompletedOrderAsync();
        await _h.DisputeSimulator.OpenAsync(Client, first.OrderId, 3_000m, CardDisputeReason.Fraud, None);
        Assert.Equal(["3000.00 INR"], await OwedAsync(Client));

        var order = await _h.CompletedOrderAsync();

        Assert.Equal(3_000m, order.SetOff!.Repaid.Amount);
        Assert.Empty(await OwedAsync(Client));
    }

    [Fact]
    public async Task TakingWhatIsOwed_HappensUnderTheMerchantsRefundsLock_OncePerSettlement_AndReleasesIt()
    {
        var order = await _h.CompletedOrderAsync();

        Assert.Equal(1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
        Assert.False(_h.Locks.IsHeld(OrderLockKeys.Refunds(Client)));
        Assert.Empty(_h.Locks.Nested); // never together with the order's payment lock

        // Run again, the order takes nothing more and does not ask again.
        await _h.OnRamp.ProcessAsync(order.OrderId, None);
        Assert.Equal(1, _h.Locks.Acquisitions(OrderLockKeys.Refunds(Client)));
    }

    [Fact]
    public async Task TheMerchantsStatement_ShowsWhatWasTakenAndTheDebtRepaid_AndItsBalanceAddsUp()
    {
        var first = await _h.CompletedOrderAsync();
        await RefundAsync(first, 2_500m);
        var order = await _h.CompletedOrderAsync();

        var statement = (await Accounts.GetStatementAsync(Client, null, null, null, null, None)).Statement;
        var balance = (await Accounts.GetBalanceAsync(Client, None)).Balance;

        Assert.Contains(statement.Totals, total => total.Type == MerchantMovementType.OwedRepaid && total.Amount == order.SetOff!.Repaid);
        Assert.Contains(statement.Totals, total => total.Type == MerchantMovementType.SettlementSetOff && total.Amount == order.SetOff!.Taken);
        Assert.DoesNotContain(statement.Totals, total => total.Type == MerchantMovementType.Other);
        Assert.Empty(balance.WaitingToSettle);
        Assert.Empty(balance.OwedToGateway);
    }

    private Task<MerchantRefund> RefundAsync(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    private async Task<IReadOnlyList<string>> OwedAsync(string client) =>
        [.. (await Accounts.GetBalanceAsync(client, None)).Balance.OwedToGateway.Select(money => money.ToString())];

    private static decimal BalanceOf(IReadOnlyList<AccountBalance> balances, string account, AssetId? asset = null) =>
        balances.Where(balance => balance.Account == account && (asset is null || balance.Asset == asset)).Sum(balance => balance.DebitMinusCredit);
}

/// <summary>
/// A send that fails after the set-off was decided is tried again with the same decision: what was taken is taken once, and the
/// merchant is sent the same amount the first time would have sent.
/// </summary>
public sealed class SettlementSetOffRetryTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = new(configure: (services, _) =>
    {
        services.AddSingleton<SendSwitch>();
        services.AddSingleton<ICustodyProvider>(provider => new SendDownCustody(
            provider.GetRequiredService<SandboxCustodyProvider>(), provider.GetRequiredService<SendSwitch>()));
    });

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ASendThatFailsAfterTheSetOffTookPartOfTheSettlement_IsRepeatedWithTheSameDecision_AndTheDebtIsTakenOnce()
    {
        var first = await _h.CompletedOrderAsync();
        await _h.Refunds.RefundAsync(Client, first.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), None);
        var sends = _h.Services.GetRequiredService<SendSwitch>();
        sends.Down = true;
        var second = await _h.CreateOrderAsync();
        Assert.True((await _h.StartCardAsync(second, "4111 1111 1111 1111")).IsPaid); // the payment is taken whatever happens to the send

        var stuck = (await _h.Orders.FindAsync(second.OrderId, None))!;
        Assert.Equal(OrderStatus.CryptoPurchased, stuck.Status);
        Assert.Null(stuck.Transfer);
        var decided = stuck.SetOff!;
        Assert.True(decided.TakesAnything);
        Assert.Equal(1, await _h.LedgerEntriesAsync(stuck, EntryKinds.SettlementSetOff)); // the debt was taken when it was decided

        sends.Down = false;
        var sent = await _h.OnRamp.ProcessAsync(second.OrderId, None);

        var again = sent.SetOff!;
        Assert.Equal((decided.Repaid, decided.Taken, decided.Rate, decided.DecidedAt), (again.Repaid, again.Taken, again.Rate, again.DecidedAt));
        Assert.Equal(sent.Quote.DestinationAmount.Subtract(decided.Taken), sent.Transfer!.Amount);
        Assert.Equal(1, await _h.LedgerEntriesAsync(sent, EntryKinds.SettlementSetOff)); // and not a second time
    }
}

/// <summary>Whether the custodian is refusing to send.</summary>
public sealed class SendSwitch
{
    public bool Down { get; set; }
}

/// <summary>The sandbox custodian, which can be made to fail every send: the network was down, or the custodian did not answer.</summary>
public sealed class SendDownCustody(ICustodyProvider inner, SendSwitch sends) : ICustodyProvider
{
    public string Name => inner.Name;

    public bool IsValidAddress(Asset asset, string address) => inner.IsValidAddress(asset, address);

    public int RequiredConfirmations(Asset asset) => inner.RequiredConfirmations(asset);

    public Task<Money> EstimateCustomerNetworkFeeAsync(Asset asset, CancellationToken cancellationToken) =>
        inner.EstimateCustomerNetworkFeeAsync(asset, cancellationToken);

    public Task<CryptoTransfer> SendAsync(PaymentOrder order, CancellationToken cancellationToken) =>
        sends.Down ? throw new TimeoutException("The custodian did not answer.") : inner.SendAsync(order, cancellationToken);
}
