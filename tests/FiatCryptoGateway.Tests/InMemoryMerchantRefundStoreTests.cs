using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The in-memory refund store keeps the promises the database keeps: a change saved from a stale copy is refused, an
/// identifier is never used twice, a merchant owes only for its own refunds, a day's report window has an open end, and a list ends where it
/// was asked to.
/// </summary>
public sealed class InMemoryMerchantRefundStoreTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly InMemoryMerchantRefundStore _store = new(new InMemoryLedgerStore(), new InMemoryOutbox());

    [Fact]
    public async Task AChangeSavedFromAStaleCopy_IsRefused_AndTheNewerOneStays()
    {
        var refund = NewRefund();
        await _store.AddAsync(refund, None);
        var first = (await _store.FindAsync(refund.RefundId, None))!;
        var second = (await _store.FindAsync(refund.RefundId, None))!;

        first.Complete(Fixtures.Start.AddSeconds(1), Fixtures.Start.AddSeconds(2));
        await _store.SaveAsync(first, [], None);
        second.Complete(Fixtures.Start.AddSeconds(5), Fixtures.Start.AddSeconds(6));

        await Assert.ThrowsAsync<RefundConcurrencyException>(() => _store.SaveAsync(second, [], None));
        var stored = (await _store.FindAsync(refund.RefundId, None))!;
        Assert.Equal((2, Fixtures.Start.AddSeconds(1)), (stored.Version, stored.RefundedAt!.Value));
    }

    [Fact]
    public async Task ARefund_OrItsNetworkIdentifier_IsNeverStoredTwice()
    {
        var refund = NewRefund();
        await _store.AddAsync(refund, None);
        var sameNetworkIdentifier = MerchantRefund.Request(
            Guid.NewGuid(), refund.OrderId, refund.AttemptId, refund.ClientId, refund.Amount, "Returned again.", refund.ProviderRefundId, Fixtures.Start);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.AddAsync(refund.Copy(), None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.AddAsync(sameNetworkIdentifier, None));
        Assert.Equal(1_000m, await _store.GetPendingAmountAsync(refund.ClientId, Fixtures.Inr.Id, None));
    }

    [Fact]
    public async Task WhatIsPending_CountsOnlyTheMerchantsOwnRefunds_InThatCurrency()
    {
        await _store.AddAsync(NewRefund("client-a", 1_000m), None);
        await _store.AddAsync(NewRefund("client-a", 2_500m), None);
        await _store.AddAsync(NewRefund("client-b", 4_000m), None);

        Assert.Equal(3_500m, await _store.GetPendingAmountAsync("client-a", Fixtures.Inr.Id, None));
        Assert.Equal(4_000m, await _store.GetPendingAmountAsync("client-b", Fixtures.Inr.Id, None));
        Assert.Equal(0m, await _store.GetPendingAmountAsync("client-a", Fixtures.Usd.Id, None));
    }

    [Fact]
    public async Task ARefundTheNetworkHasConfirmed_IsNoLongerPending()
    {
        var done = NewRefund("client-a", 1_000m);
        await _store.AddAsync(done, None);
        await _store.AddAsync(NewRefund("client-a", 2_500m), None);
        var stored = (await _store.FindAsync(done.RefundId, None))!;
        stored.Complete(Fixtures.Start.AddSeconds(1), Fixtures.Start.AddSeconds(2));
        await _store.SaveAsync(stored, [], None);

        Assert.Equal(2_500m, await _store.GetPendingAmountAsync("client-a", Fixtures.Inr.Id, None)); // the confirmed one is in the books, not here
    }

    [Fact]
    public async Task ARefundDoneAtTheEndOfADay_IsOnTheNextDaysReport_NotOnBoth()
    {
        var end = Fixtures.Start.AddDays(1);
        var refund = NewRefund();
        await _store.AddAsync(refund, None);
        refund.Complete(end, end);
        await _store.SaveAsync(refund, [], None);

        Assert.Empty(await _store.ListRefundedBetweenAsync(Fixtures.Start, end, None));
        Assert.Equal([refund.RefundId], (await _store.ListRefundedBetweenAsync(end, end.AddDays(1), None)).Select(done => done.RefundId));
    }

    [Fact]
    public async Task AMerchantsRefunds_AreListedNoFurtherThanAskedFor()
    {
        for (var count = 0; count < 3; count++)
        {
            await _store.AddAsync(NewRefund(), None);
        }

        Assert.Equal(2, (await _store.ListForMerchantAsync("client-a", null, 2, None)).Count);
        Assert.Equal(3, (await _store.ListForMerchantAsync("client-a", null, 4, None)).Count);
    }

    private static MerchantRefund NewRefund(string clientId = "client-a", decimal amount = 1_000m)
    {
        var refundId = Guid.NewGuid();
        return MerchantRefund.Request(
            refundId, Guid.NewGuid(), Guid.NewGuid(), clientId, new Money(amount, Fixtures.Inr), "Item returned.", PaymentIdentifiers.MerchantRefund(refundId), Fixtures.Start);
    }
}
