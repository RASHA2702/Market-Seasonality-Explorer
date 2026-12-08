using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The in-memory dispute store keeps the promises the database keeps: one dispute per identifier, network case and
/// payment, recorded with its journal entry and notification or not at all, and lists in a fixed order with an open end.
/// </summary>
public sealed class InMemoryCardDisputeStoreTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly InMemoryLedgerStore _ledger = new();
    private readonly InMemoryOutbox _outbox = new();
    private readonly Dictionary<Guid, PaymentAttempt> _payments = [];
    private readonly InMemoryCardDisputeStore _store;

    public InMemoryCardDisputeStoreTests() => _store = new InMemoryCardDisputeStore(_ledger, _outbox);

    [Fact]
    public async Task ADispute_IsStoredWithItsEntryAndNotification_AsACopyAtVersionOne()
    {
        var dispute = NewDispute();

        await AddAsync(dispute);
        var stored = (await _store.FindAsync(dispute.DisputeId, None))!;

        Assert.Equal((1, 1), (dispute.Version, stored.Version));
        Assert.NotSame(dispute, stored);
        Assert.Equal((dispute.NetworkCaseId, dispute.AttemptId, dispute.Amount), (stored.NetworkCaseId, stored.AttemptId, stored.Amount));
        Assert.Equal(dispute.DisputeId, (await _store.FindForAttemptAsync(dispute.AttemptId, None))!.DisputeId);
        Assert.Null(await _store.FindForAttemptAsync(Guid.NewGuid(), None));
        Assert.Null(await _store.FindAsync(Guid.NewGuid(), None));
        Assert.Equal(EntryKinds.Chargeback, Assert.Single(await _ledger.ListAsync(dispute.OrderId, None)).Kind);
        Assert.Equal([dispute.DisputeId], (await PendingNotificationsAsync()).Select(message => message.AggregateId));
    }

    [Fact]
    public async Task ADispute_ItsNetworkCase_OrItsPayment_IsNeverStoredTwice_AndARefusalBooksAndNotifiesNothing()
    {
        var dispute = NewDispute();
        await AddAsync(dispute);
        var sameId = NewDispute(disputeId: dispute.DisputeId); // another payment and network case
        var sameCase = NewDispute(caseId: dispute.NetworkCaseId);
        var samePayment = CardDispute.Open(Guid.NewGuid(), _payments[dispute.AttemptId], Notice("sbx_cbk_other", _payments[dispute.AttemptId].RailReference!, Fixtures.Start), Fixtures.Start);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(dispute.Copy()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(sameId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(sameCase));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(samePayment));

        Assert.Single(await _ledger.ListAsync(null, None));
        Assert.Single(await PendingNotificationsAsync());
        Assert.Null(await _store.FindAsync(sameCase.DisputeId, None));
        Assert.Equal(dispute.AttemptId, (await _store.FindAsync(dispute.DisputeId, None))!.AttemptId);
        Assert.Null(await _store.FindForAttemptAsync(sameId.AttemptId, None));
    }

    [Fact]
    public async Task AMerchantsDisputes_AreListedNewestFirst_UpToTheLimit_AndAnOrdersOldestFirst()
    {
        var first = NewDispute(createdAt: Fixtures.Start);
        var second = NewDispute(createdAt: Fixtures.Start.AddMinutes(1));
        var third = NewDispute(createdAt: Fixtures.Start.AddMinutes(2));
        var another = NewDispute(clientId: "client-b", createdAt: Fixtures.Start.AddMinutes(3));
        foreach (var dispute in new[] { second, another, third, first })
        {
            await AddAsync(dispute);
        }

        Assert.Equal([third.DisputeId, second.DisputeId, first.DisputeId], Ids(await _store.ListForMerchantAsync("client-a", 50, None)));
        Assert.Equal([third.DisputeId, second.DisputeId], Ids(await _store.ListForMerchantAsync("client-a", 2, None)));
        Assert.Equal([another.DisputeId], Ids(await _store.ListForMerchantAsync("client-b", 50, None)));
        Assert.Empty(await _store.ListForMerchantAsync("client-c", 50, None));
        Assert.Equal([second.DisputeId], Ids(await _store.ListForOrderAsync(second.OrderId, None)));
        Assert.Empty(await _store.ListForOrderAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task ADisputeOpenedAtTheEndOfADay_IsOnTheNextDaysReport_NotOnBoth_WhenEverTheGatewayHeardOfIt()
    {
        var end = Fixtures.Start.AddDays(1);
        var atTheEnd = NewDispute(openedAt: end);
        var justBefore = NewDispute(openedAt: end.AddTicks(-1), createdAt: end.AddMinutes(1)); // the network's day, not the gateway's
        await AddAsync(atTheEnd);
        await AddAsync(justBefore);

        Assert.Equal([justBefore.DisputeId], Ids(await _store.ListOpenedBetweenAsync(Fixtures.Start, end, None)));
        Assert.Equal([atTheEnd.DisputeId], Ids(await _store.ListOpenedBetweenAsync(end, end.AddDays(1), None)));
    }

    private Task AddAsync(CardDispute dispute) =>
        _store.AddAsync(dispute, [CardDisputePostings.Opened(dispute, "gateway-processor", dispute.CreatedAt)], None);

    private async Task<List<OutboxMessage>> PendingNotificationsAsync() =>
        [.. (await _outbox.ClaimDueAsync(Fixtures.Start.AddDays(30), TimeSpan.FromSeconds(1), 100, None))
            .Where(message => message.AggregateType == CardDisputeNotifications.DisputeAggregate)];

    private static Guid[] Ids(IEnumerable<CardDispute> disputes) => [.. disputes.Select(dispute => dispute.DisputeId)];

    private CardDispute NewDispute(
        string clientId = "client-a", string? caseId = null, DateTimeOffset? openedAt = null, DateTimeOffset? createdAt = null, Guid? disputeId = null)
    {
        var payment = PaymentAttempt.Start(
            Guid.NewGuid(), Guid.NewGuid(), clientId, new Money(10_000m, Fixtures.Inr),
            new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", "IN"), Fixtures.Start.AddDays(-1), TimeSpan.FromMinutes(10));
        payment.Authorize($"card_{payment.AttemptId:N}", Fixtures.Start.AddDays(-1));
        payment.Capture(PaymentIdentifiers.Payment(payment.AttemptId), Fixtures.Start.AddDays(-1));
        _payments[payment.AttemptId] = payment;
        var opened = openedAt ?? Fixtures.Start;
        return CardDispute.Open(
            disputeId ?? Guid.NewGuid(), payment, Notice(caseId ?? $"sbx_cbk_{Guid.NewGuid():N}", payment.RailReference!, opened), createdAt ?? opened);
    }

    private static CardDisputeNotice Notice(string caseId, string reference, DateTimeOffset openedAt) =>
        new(caseId, reference, new Money(4_000m, Fixtures.Inr), CardDisputeReason.Fraud, openedAt, openedAt.AddDays(7));
}
