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
/// payment, recorded with its journal entry and notification or not at all, saves a change only over the version it was made
/// from, and lists in a fixed order with an open end.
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

    [Fact]
    public async Task AChange_IsSavedWithItsEntriesAndNotifications_AsACopy_AndTheVersionGoesUp()
    {
        var dispute = NewDispute();
        await AddAsync(dispute);
        Assert.Single(await PendingNotificationsAsync()); // the one for the dispute opening, now claimed

        var answered = (await _store.FindAsync(dispute.DisputeId, None))!;
        answered.Answer("Delivered on 12 Dec.", Fixtures.Start.AddDays(1));
        await _store.SaveAsync(answered, [], None);

        Assert.Equal(2, answered.Version);
        var stored = (await _store.FindAsync(dispute.DisputeId, None))!;
        Assert.NotSame(answered, stored);
        Assert.Equal((CardDisputeStatus.UnderReview, 2, answered.Evidence, 2), (stored.Status, stored.Version, stored.Evidence, stored.Events.Count));
        Assert.Equal([2], (await PendingNotificationsAsync()).Select(message => message.Sequence)); // only the step that is new
        Assert.Single(await _ledger.ListAsync(null, None)); // nothing booked with it

        answered.Rule(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Won, Fixtures.Start.AddDays(2)), Fixtures.Start.AddDays(2));
        Assert.Equal(CardDisputeStatus.UnderReview, (await _store.FindAsync(dispute.DisputeId, None))!.Status); // not saved, so not stored

        await _store.SaveAsync(answered, [CardDisputePostings.Won(answered, "gateway-processor", Fixtures.Start.AddDays(2))], None);

        Assert.Equal(3, answered.Version);
        var won = (await _store.FindAsync(dispute.DisputeId, None))!;
        Assert.Equal((CardDisputeStatus.Won, answered.DecidedAt, 3), (won.Status, won.DecidedAt, won.Version));
        Assert.Equal([EntryKinds.Chargeback, EntryKinds.ChargebackReversed], (await _ledger.ListAsync(null, None)).Select(entry => entry.Kind));
        Assert.Equal([3], (await PendingNotificationsAsync()).Select(message => message.Sequence));
    }

    [Fact]
    public async Task AFoundDispute_IsACopy_SoChangingItChangesNothingStored()
    {
        var dispute = NewDispute();
        await AddAsync(dispute);
        var first = (await _store.FindAsync(dispute.DisputeId, None))!;
        var byCase = (await _store.FindByNetworkCaseAsync(dispute.NetworkCaseId, None))!;
        var byPayment = (await _store.FindForAttemptAsync(dispute.AttemptId, None))!;
        var listedForOrder = (await _store.ListForOrderAsync(dispute.OrderId, None)).Single();
        var listedForMerchant = (await _store.ListForMerchantAsync(dispute.ClientId, 10, None)).Single();
        var listedDue = (await _store.ListOpenPastDeadlineAsync(Fixtures.Start.AddDays(30), 10, None)).Single();

        first.Accept(Fixtures.Start.AddDays(1));
        byCase.Answer("Delivered.", Fixtures.Start.AddDays(1));
        byPayment.Answer("Delivered.", Fixtures.Start.AddDays(1));
        listedForOrder.Accept(Fixtures.Start.AddDays(1));
        listedForMerchant.Answer("Delivered.", Fixtures.Start.AddDays(1));
        listedDue.Accept(Fixtures.Start.AddDays(1));
        dispute.Accept(Fixtures.Start.AddDays(1)); // the object that was added too

        Assert.All(
            [
                (await _store.FindAsync(dispute.DisputeId, None))!,
                (await _store.FindByNetworkCaseAsync(dispute.NetworkCaseId, None))!,
                (await _store.FindForAttemptAsync(dispute.AttemptId, None))!,
                (await _store.ListForOrderAsync(dispute.OrderId, None)).Single(),
                (await _store.ListForMerchantAsync(dispute.ClientId, 10, None)).Single(),
                (await _store.ListOpenPastDeadlineAsync(Fixtures.Start.AddDays(30), 10, None)).Single(),
            ],
            stored => Assert.Equal((CardDisputeStatus.Open, 1, 1), (stored.Status, stored.Version, stored.Events.Count)));
        Assert.NotSame( // every look-up hands out its own copy
            (await _store.ListOpenPastDeadlineAsync(Fixtures.Start.AddDays(30), 10, None)).Single(),
            (await _store.ListOpenPastDeadlineAsync(Fixtures.Start.AddDays(30), 10, None)).Single());
    }

    [Fact]
    public async Task ASaveFromAStaleOrAheadVersion_OrOfADisputeNeverAdded_IsRefused_AndBooksAndNotifiesNothing()
    {
        var dispute = NewDispute();
        await AddAsync(dispute);
        var ledgerEntries = (await _ledger.ListAsync(null, None)).Count;
        await PendingNotificationsAsync();
        var first = (await _store.FindAsync(dispute.DisputeId, None))!;
        var second = (await _store.FindAsync(dispute.DisputeId, None))!;
        first.Answer("Delivered.", Fixtures.Start.AddDays(1));
        second.Accept(Fixtures.Start.AddDays(1));
        await _store.SaveAsync(first, [], None);

        await Assert.ThrowsAsync<CardDisputeConcurrencyException>(() => _store.SaveAsync(second, [CardDisputePostings.Opened(second, "gateway-processor", Fixtures.Start)], None));
        await Assert.ThrowsAsync<CardDisputeConcurrencyException>(() => _store.SaveAsync(NewDispute(), [], None));

        var ahead = (await _store.FindAsync(dispute.DisputeId, None))!;
        ahead.Version++; // a copy that claims to have seen a change the store does not hold
        await Assert.ThrowsAsync<CardDisputeConcurrencyException>(() => _store.SaveAsync(ahead, [], None));

        var stored = (await _store.FindAsync(dispute.DisputeId, None))!;
        Assert.Equal((CardDisputeStatus.UnderReview, 2, 1), (stored.Status, stored.Version, (await PendingNotificationsAsync()).Count)); // only the first change was told
        Assert.Equal(ledgerEntries, (await _ledger.ListAsync(null, None)).Count);
        Assert.Equal(1, second.Version); // a refused save leaves the copy as it was
    }

    [Fact]
    public async Task ADispute_IsFoundByItsNetworkCase_LetterForLetter()
    {
        var dispute = NewDispute(caseId: "sbx_cbk_AbC123");
        await AddAsync(dispute);
        await AddAsync(NewDispute());

        Assert.Equal(dispute.DisputeId, (await _store.FindByNetworkCaseAsync("sbx_cbk_AbC123", None))!.DisputeId);
        Assert.Null(await _store.FindByNetworkCaseAsync("sbx_cbk_abc123", None));
        Assert.Null(await _store.FindByNetworkCaseAsync("sbx_cbk_AbC123 ", None));
        Assert.Null(await _store.FindByNetworkCaseAsync("sbx_cbk_unknown", None));
    }

    [Fact]
    public async Task OnlyOpenDisputesPastTheirDeadline_AreListedForClosing_OldestDeadlineFirst_UpToTheLimit()
    {
        var soonest = NewDispute(openedAt: Fixtures.Start.AddDays(1));
        var sameMoment = NewDispute(openedAt: Fixtures.Start.AddDays(1));
        var later = NewDispute(openedAt: Fixtures.Start.AddDays(2));
        var notDue = NewDispute(openedAt: Fixtures.Start.AddDays(3));
        var answered = NewDispute(openedAt: Fixtures.Start);
        var accepted = NewDispute(openedAt: Fixtures.Start);
        var ruled = NewDispute(openedAt: Fixtures.Start);
        foreach (var dispute in new[] { later, notDue, sameMoment, soonest, answered, accepted, ruled })
        {
            await AddAsync(dispute);
        }

        await ChangeAsync(answered, dispute => dispute.Answer("Delivered.", Fixtures.Start.AddDays(1)));
        await ChangeAsync(accepted, dispute => dispute.Accept(Fixtures.Start.AddDays(1)));
        await ChangeAsync(ruled, dispute => dispute.Rule(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Lost, Fixtures.Start.AddDays(1)), Fixtures.Start.AddDays(1)));
        var now = soonest.RespondBy.AddDays(1); // `later` is due, `notDue` is not

        var due = await _store.ListOpenPastDeadlineAsync(now, 10, None);

        var firstTwo = new[] { soonest.DisputeId, sameMoment.DisputeId }.Order().ToArray(); // the same deadline, told apart by identifier
        Assert.Equal([.. firstTwo, later.DisputeId], Ids(due));
        Assert.Equal(firstTwo, Ids(await _store.ListOpenPastDeadlineAsync(now, 2, None)));
        Assert.Equal([firstTwo[0]], Ids(await _store.ListOpenPastDeadlineAsync(now, 1, None)));
        Assert.Empty(await _store.ListOpenPastDeadlineAsync(soonest.RespondBy.AddTicks(-1), 10, None)); // not before the moment
        Assert.Equal(firstTwo, Ids(await _store.ListOpenPastDeadlineAsync(soonest.RespondBy, 10, None))); // the moment itself is due
    }

    [Fact]
    public async Task ADisputeTheNetworkRuledOn_IsOnTheReportOfTheDayItRuled_NotWhenTheGatewayHeardOfIt_AndOnlyThen()
    {
        var end = Fixtures.Start.AddDays(5);
        var atTheEnd = NewDispute();
        var justBefore = NewDispute();
        var earlier = NewDispute();
        var accepted = NewDispute();
        var expired = NewDispute();
        var unanswered = NewDispute();
        foreach (var dispute in new[] { atTheEnd, justBefore, earlier, accepted, expired, unanswered })
        {
            await AddAsync(dispute);
        }

        var heardAt = end.AddHours(3); // the gateway hears of every ruling after the day ended
        await ChangeAsync(atTheEnd, dispute => dispute.Rule(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Lost, end), heardAt));
        await ChangeAsync(justBefore, dispute => dispute.Rule(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Lost, end.AddTicks(-1)), heardAt));
        await ChangeAsync(earlier, dispute =>
        {
            dispute.Answer("Delivered.", Fixtures.Start.AddDays(1));
            dispute.Rule(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Won, end.AddDays(-1)), heardAt);
        });
        await ChangeAsync(accepted, dispute => dispute.Accept(Fixtures.Start.AddDays(1)));
        await ChangeAsync(expired, dispute => dispute.Expire(dispute.RespondBy));

        Assert.Equal([earlier.DisputeId, justBefore.DisputeId], Ids(await _store.ListDecidedBetweenAsync(end.AddDays(-1), end, None)));
        Assert.Equal([atTheEnd.DisputeId], Ids(await _store.ListDecidedBetweenAsync(end, end.AddDays(1), None)));
        Assert.Equal([earlier.DisputeId, justBefore.DisputeId, atTheEnd.DisputeId], Ids(await _store.ListDecidedBetweenAsync(Fixtures.Start, end.AddDays(30), None)));
        Assert.Empty(await _store.ListDecidedBetweenAsync(end.AddDays(1), end.AddDays(2), None));
        Assert.NotSame(
            (await _store.ListDecidedBetweenAsync(end, end.AddDays(1), None)).Single(),
            (await _store.ListDecidedBetweenAsync(end, end.AddDays(1), None)).Single());
    }

    private async Task ChangeAsync(CardDispute dispute, Action<CardDispute> change)
    {
        var loaded = (await _store.FindAsync(dispute.DisputeId, None))!;
        change(loaded);
        await _store.SaveAsync(loaded, [], None);
    }

    private Task AddAsync(CardDispute dispute) =>
        _store.AddAsync(dispute, [CardDisputePostings.Opened(dispute, "gateway-processor", dispute.CreatedAt)], None);

    /// <summary>The dispute notifications now due, marked delivered: a dispute's next one waits for the one before it.</summary>
    private async Task<List<OutboxMessage>> PendingNotificationsAsync()
    {
        var at = Fixtures.Start.AddDays(30);
        var claimed = (await _outbox.ClaimDueAsync(at, TimeSpan.FromSeconds(1), 100, None))
            .Where(message => message.AggregateType == CardDisputeNotifications.DisputeAggregate)
            .ToList();
        foreach (var message in claimed)
        {
            await _outbox.MarkDeliveredAsync(message.MessageId, at, None);
        }

        return claimed;
    }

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
