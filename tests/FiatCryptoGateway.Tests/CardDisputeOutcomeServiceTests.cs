using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// How a card dispute ends, through the real services, the gateway's processor and the sandbox card network: the merchant
/// answers or accepts, the network rules, or the deadline passes. Every change is decided under the merchant's refunds lock,
/// kept with its history, told to the merchant and booked, or not, as the rules say.
/// </summary>
public sealed class CardDisputeOutcomeServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Evidence = "Delivered on 12 December by courier; signed for by the customer. Tracking AB123.";
    private static readonly DateOnly Day = new(2026, 11, 24); // the day every test starts on, in India
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = new(Settings());

    public void Dispose() => _h.Dispose();

    // ---- the merchant answers ----

    [Fact]
    public async Task TheMerchantsAnswer_IsKeptInItsOwnWords_PutsTheDisputeUnderReview_AndIsNotifiedLoggedAndBooksNothing()
    {
        var order = await _h.CompletedOrderAsync();
        var dispute = await Dispute(order);
        await DrainDisputeMessagesAsync();
        var entriesBefore = (await _h.Ledger.ListAsync(order.OrderId, None)).Count;
        _h.Time.Advance(TimeSpan.FromHours(5));

        var answered = await _h.Disputes.AnswerAsync(Client, dispute.DisputeId, $"  {Evidence}\n", None);

        var now = _h.Time.GetUtcNow();
        Assert.Equal((CardDisputeStatus.UnderReview, now, 2), (answered.Status, answered.UpdatedAt, answered.Version));
        Assert.Equal(new CardDisputeEvidence(Evidence, now), answered.Evidence);
        Assert.Null(answered.DecidedAt);
        var stored = await _h.Disputes.GetAsync(Client, dispute.DisputeId, None);
        Assert.Equal((CardDisputeStatus.UnderReview, answered.Evidence, 2), (stored.Status, stored.Evidence, stored.Version));
        Assert.Equal(
            [(1, (CardDisputeStatus?)null, CardDisputeStatus.Open, "DISPUTE_OPENED"), (2, CardDisputeStatus.Open, CardDisputeStatus.UnderReview, "EVIDENCE_SUBMITTED")],
            stored.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.Reason)));
        Assert.Equal(now, stored.Events[1].OccurredAt);
        var message = Assert.Single(await DrainDisputeMessagesAsync());
        Assert.Equal((2, "UnderReview", "EVIDENCE_SUBMITTED"), (message.Sequence, StatusOf(message), CauseOf(message)));
        Assert.DoesNotContain("courier", message.Payload, StringComparison.Ordinal); // the merchant's words stay with the gateway
        Assert.Equal(entriesBefore, (await _h.Ledger.ListAsync(order.OrderId, None)).Count);
        Assert.Contains(_h.Logs.Lines, line => line.StartsWith("Information:", StringComparison.Ordinal)
            && line.Contains(dispute.NetworkCaseId, StringComparison.Ordinal) && line.Contains("answered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSameAnswer_SentAgain_ChangesNothing()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());
        var first = await Answer(dispute);
        await DrainDisputeMessagesAsync();
        var logged = _h.Logs.Lines.Count;
        _h.Time.Advance(TimeSpan.FromHours(1));

        var again = await Answer(dispute, $"\n{Evidence}  "); // the same words, however they are spaced around

        Assert.Equal((first.Version, first.UpdatedAt, first.Evidence), (again.Version, again.UpdatedAt, again.Evidence));
        Assert.Equal(2, again.Events.Count);
        Assert.Empty(await DrainDisputeMessagesAsync());
        Assert.Equal(logged, _h.Logs.Lines.Count);
    }

    [Fact]
    public async Task ADifferentAnswer_IsRefused_AndTheFirstOneStands()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());
        await Answer(dispute);

        Assert.Equal("DISPUTE_ALREADY_ANSWERED", await RefusedAsync(() => Answer(dispute, "Another account of what happened.")));
        Assert.Equal("DISPUTE_ALREADY_ANSWERED", await RefusedAsync(() => Answer(dispute, Evidence.ToLowerInvariant())));

        var stored = await _h.Disputes.GetAsync(Client, dispute.DisputeId, None);
        Assert.Equal((Evidence, 2), (stored.Evidence!.Text, stored.Version));
    }

    [Fact]
    public async Task AnAnswer_WithoutEvidence_OrNotPlainText_OrWithACardNumber_IsRefused_AndNothingIsSaved()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());
        await DrainDisputeMessagesAsync();
        var logged = _h.Logs.Lines.Count;

        foreach (var (text, code) in new (string? Text, string Code)[]
        {
            (null, "EVIDENCE_REQUIRED"),
            ("", "EVIDENCE_REQUIRED"),
            (" \n\t ", "EVIDENCE_REQUIRED"),
            (new string('x', CardDispute.MaxEvidenceLength + 1), "EVIDENCE_REQUIRED"),
            ("The card used was 4111 1111 1111 1111.", "INVALID_EVIDENCE"),
            ("Bell \u0007 character", "INVALID_EVIDENCE"),
        })
        {
            Assert.Equal(code, await RefusedAsync(() => Answer(dispute, text)));
        }

        var stored = await _h.Disputes.GetAsync(Client, dispute.DisputeId, None);
        Assert.Equal((CardDisputeStatus.Open, 1, null), (stored.Status, stored.Version, stored.Evidence));
        Assert.Empty(await DrainDisputeMessagesAsync());
        Assert.Equal(logged, _h.Logs.Lines.Count);
        Assert.Equal(CardDisputeStatus.UnderReview, (await Answer(dispute, new string('x', CardDispute.MaxEvidenceLength))).Status); // all it may hold
    }

    [Fact]
    public async Task AnAnswerOrAcceptance_OfAnotherMerchantsDispute_OrOneThatDoesNotExist_IsNotFound()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());

        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.AnswerAsync("client-b", dispute.DisputeId, Evidence, None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.AnswerAsync(Client, Guid.NewGuid(), Evidence, None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.AcceptAsync("client-b", dispute.DisputeId, None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.AcceptAsync(Client, Guid.NewGuid(), None)));

        var stored = await _h.Disputes.GetAsync(Client, dispute.DisputeId, None);
        Assert.Equal((CardDisputeStatus.Open, 1), (stored.Status, stored.Version));
    }

    [Fact]
    public async Task AnAnswerOrAcceptance_IsTakenUpToTheLastMomentBeforeTheDeadline_AndRefusedFromTheDeadlineOn()
    {
        var inTime = await Dispute(await _h.CompletedOrderAsync());
        var tooLate = await Dispute(await _h.CompletedOrderAsync());
        var acceptedInTime = await Dispute(await _h.CompletedOrderAsync());
        var acceptedTooLate = await Dispute(await _h.CompletedOrderAsync());
        Assert.All([tooLate, acceptedInTime, acceptedTooLate], other => Assert.Equal(inTime.RespondBy, other.RespondBy)); // one clock, one deadline

        _h.Time.Advance(inTime.RespondBy - _h.Time.GetUtcNow() - TimeSpan.FromTicks(10)); // a microsecond before
        Assert.Equal(CardDisputeStatus.UnderReview, (await Answer(inTime)).Status);
        Assert.Equal(CardDisputeStatus.Lost, (await _h.Disputes.AcceptAsync(Client, acceptedInTime.DisputeId, None)).Status);
        _h.Time.Advance(TimeSpan.FromTicks(10));

        Assert.Equal(inTime.RespondBy, _h.Time.GetUtcNow());
        Assert.Equal("DISPUTE_DEADLINE_PASSED", await RefusedAsync(() => Answer(tooLate)));
        Assert.Equal("DISPUTE_DEADLINE_PASSED", await RefusedAsync(() => _h.Disputes.AcceptAsync(Client, acceptedTooLate.DisputeId, None)));
        Assert.Equal(
            (CardDisputeStatus.Open, 1, CardDisputeStatus.Open, 1), // lost only when the sweep closes it
            ((await Reload(tooLate)).Status, (await Reload(tooLate)).Version, (await Reload(acceptedTooLate)).Status, (await Reload(acceptedTooLate)).Version));
    }

    // ---- the merchant accepts ----

    [Fact]
    public async Task AcceptingADispute_LosesItAtOnce_BooksNothingMore_AndIsNotifiedAndLogged()
    {
        var order = await _h.CompletedOrderAsync();
        var dispute = await Dispute(order);
        await DrainDisputeMessagesAsync();
        var entriesBefore = (await _h.Ledger.ListAsync(order.OrderId, None)).Count;
        _h.Time.Advance(TimeSpan.FromDays(1));

        var accepted = await _h.Disputes.AcceptAsync(Client, dispute.DisputeId, None);

        var now = _h.Time.GetUtcNow();
        Assert.Equal((CardDisputeStatus.Lost, 2, now), (accepted.Status, accepted.Version, accepted.UpdatedAt));
        Assert.Null(accepted.DecidedAt);
        Assert.Null(accepted.Evidence);
        var stored = await Reload(dispute);
        Assert.Equal(
            (2, (CardDisputeStatus?)CardDisputeStatus.Open, CardDisputeStatus.Lost, now, "DISPUTE_ACCEPTED"),
            (stored.Events[1].Sequence, stored.Events[1].From, stored.Events[1].To, stored.Events[1].OccurredAt, stored.Events[1].Reason));
        var message = Assert.Single(await DrainDisputeMessagesAsync());
        Assert.Equal((2, "Lost", "DISPUTE_ACCEPTED"), (message.Sequence, StatusOf(message), CauseOf(message)));
        Assert.Equal(entriesBefore, (await _h.Ledger.ListAsync(order.OrderId, None)).Count); // the merchant keeps owing what the network took
        Assert.Contains(_h.Logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal)
            && line.Contains(dispute.NetworkCaseId, StringComparison.Ordinal) && line.Contains("accepted", StringComparison.Ordinal)
            && line.Contains("10000.00 INR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcceptingAgain_ChangesNothing()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());
        var first = await _h.Disputes.AcceptAsync(Client, dispute.DisputeId, None);
        await DrainDisputeMessagesAsync();
        var logged = _h.Logs.Lines.Count;
        _h.Time.Advance(TimeSpan.FromHours(1));

        var again = await _h.Disputes.AcceptAsync(Client, dispute.DisputeId, None);

        Assert.Equal((first.Status, first.Version, first.UpdatedAt), (again.Status, again.Version, again.UpdatedAt));
        Assert.Equal(2, again.Events.Count);
        Assert.Empty(await DrainDisputeMessagesAsync());
        Assert.Equal(logged, _h.Logs.Lines.Count);
    }

    [Fact]
    public async Task ADispute_AnsweredOrLostAnotherWay_IsNotAccepted_AndOneLostByAcceptanceOrByItsDeadline_IsNotAnswered()
    {
        var answered = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        var expired = await Dispute(await _h.CompletedOrderAsync());
        var accepted = await Dispute(await _h.CompletedOrderAsync());
        await _h.Disputes.AcceptAsync(Client, accepted.DisputeId, None);

        Assert.Equal("DISPUTE_NOT_OPEN", await RefusedAsync(() => _h.Disputes.AcceptAsync(Client, answered.DisputeId, None)));
        Assert.Equal("DISPUTE_NOT_OPEN", await RefusedAsync(() => Answer(accepted)));

        _h.Time.Advance(expired.RespondBy - _h.Time.GetUtcNow());
        Assert.Equal(1, await _h.Disputes.CloseExpiredAsync(10, None)); // only the one still open: the answered one is the network's to decide
        Assert.Equal("DISPUTE_NOT_OPEN", await RefusedAsync(() => _h.Disputes.AcceptAsync(Client, expired.DisputeId, None))); // lost for its deadline, not accepted
        Assert.Equal("DISPUTE_NOT_OPEN", await RefusedAsync(() => Answer(expired)));
        Assert.Equal((CardDisputeStatus.UnderReview, 2), ((await Reload(answered)).Status, (await Reload(answered)).Version));
    }

    // ---- the network rules ----

    [Fact]
    public async Task TheNetworksRulingForTheMerchant_GivesTheMoneyBack_BookedAtTheNetworksTime_AndNotified()
    {
        var order = await _h.CompletedOrderAsync();
        var answered = await Answer(await Dispute(order));
        await DrainDisputeMessagesAsync();
        _h.Time.Advance(TimeSpan.FromDays(2));
        var heardAt = _h.Time.GetUtcNow();
        var ruledAt = heardAt.AddMinutes(-3); // the network ruled a little before it told the gateway

        var won = await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(answered.NetworkCaseId, CardDisputeOutcome.Won, ruledAt), None);

        Assert.Equal((CardDisputeStatus.Won, ruledAt, heardAt, 3), (won.Status, won.DecidedAt, won.UpdatedAt, won.Version));
        var stored = await Reload(answered);
        Assert.Equal(
            (3, (CardDisputeStatus?)CardDisputeStatus.UnderReview, CardDisputeStatus.Won, heardAt, "NETWORK_RULED_FOR_MERCHANT"),
            (stored.Events[2].Sequence, stored.Events[2].From, stored.Events[2].To, stored.Events[2].OccurredAt, stored.Events[2].Reason));
        Assert.Equal((CardDisputeStatus.Won, ruledAt), (stored.Status, stored.DecidedAt));
        var reversal = Assert.Single(await _h.Ledger.ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal(
            (GatewayProcessorProvider.ProviderName, answered.NetworkCaseId, 10_000m, ruledAt, heardAt),
            (reversal.External!.Provider, reversal.External.Id, reversal.External.Amount.Amount, reversal.External.OccurredAt, reversal.PostedAt));
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.Chargeback)); // the chargeback stays on the books; the reversal undoes it
        var message = Assert.Single(await DrainDisputeMessagesAsync());
        Assert.Equal((3, "Won", "NETWORK_RULED_FOR_MERCHANT"), (message.Sequence, StatusOf(message), CauseOf(message)));
        Assert.Contains(_h.Logs.Lines, line => line.StartsWith("Information:", StringComparison.Ordinal)
            && line.Contains(answered.NetworkCaseId, StringComparison.Ordinal) && line.Contains("ruled for the merchant", StringComparison.Ordinal)
            && line.Contains("10000.00 INR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheNetworksRulingAgainstTheMerchant_BooksNothing_AndTheMerchantKeepsOwing()
    {
        var order = await _h.CompletedOrderAsync();
        var answered = await Answer(await Dispute(order));
        await DrainDisputeMessagesAsync();
        var entriesBefore = (await _h.Ledger.ListAsync(order.OrderId, None)).Count;
        _h.Time.Advance(TimeSpan.FromDays(2));

        var lost = await _h.DisputeSimulator.DecideAsync(Client, answered.DisputeId, CardDisputeOutcome.Lost, None);

        var now = _h.Time.GetUtcNow();
        Assert.Equal((CardDisputeStatus.Lost, (DateTimeOffset?)now, now, 3), (lost.Status, lost.DecidedAt, lost.UpdatedAt, lost.Version));
        var stored = await Reload(answered);
        Assert.Equal(
            (3, (CardDisputeStatus?)CardDisputeStatus.UnderReview, CardDisputeStatus.Lost, "NETWORK_RULED_AGAINST_MERCHANT"),
            (stored.Events[2].Sequence, stored.Events[2].From, stored.Events[2].To, stored.Events[2].Reason));
        Assert.Equal(entriesBefore, (await _h.Ledger.ListAsync(order.OrderId, None)).Count);
        var message = Assert.Single(await DrainDisputeMessagesAsync());
        Assert.Equal((3, "Lost", "NETWORK_RULED_AGAINST_MERCHANT"), (message.Sequence, StatusOf(message), CauseOf(message)));
        Assert.Contains(_h.Logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal)
            && line.Contains(answered.NetworkCaseId, StringComparison.Ordinal) && line.Contains("ruled against the merchant", StringComparison.Ordinal)
            && line.Contains("10000.00 INR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheNetworkMayRuleAgainstTheMerchant_OnADisputeNotYetAnswered_ButForItOnlyOnAnAnsweredOne()
    {
        var order = await _h.CompletedOrderAsync();
        var dispute = await Dispute(order);
        await DrainDisputeMessagesAsync();
        _h.Time.Advance(TimeSpan.FromDays(1));
        var entriesBefore = (await _h.Ledger.ListAsync(order.OrderId, None)).Count;

        var refused = await Assert.ThrowsAsync<GatewayRuleException>(
            () => _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Won, _h.Time.GetUtcNow()), None));

        Assert.Equal("DISPUTE_NOT_ANSWERED", refused.Code);
        var unchanged = await Reload(dispute);
        Assert.Equal((CardDisputeStatus.Open, 1, null), (unchanged.Status, unchanged.Version, unchanged.DecidedAt));
        Assert.Equal(entriesBefore, (await _h.Ledger.ListAsync(order.OrderId, None)).Count);
        Assert.Empty(await DrainDisputeMessagesAsync());

        var lost = await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None);

        Assert.Equal((CardDisputeStatus.Lost, 2), (lost.Status, lost.Version));
        Assert.Equal((1, 0), (await _h.LedgerEntriesAsync(order, EntryKinds.Chargeback), await _h.LedgerEntriesAsync(order, EntryKinds.ChargebackReversed)));
    }

    [Fact]
    public async Task ARulingSentAgain_ChangesNothing_AndOneThatContradictsHowTheDisputeEnded_IsRefused()
    {
        var order = await _h.CompletedOrderAsync();
        var answered = await Answer(await Dispute(order));
        var ruling = new CardDisputeRuling(answered.NetworkCaseId, CardDisputeOutcome.Won, _h.Time.GetUtcNow());
        var won = await _h.Disputes.ReceiveRulingAsync(ruling, None);
        await DrainDisputeMessagesAsync();
        var entries = (await _h.Ledger.ListAsync(order.OrderId, None)).Count;
        var logged = _h.Logs.Lines.Count;
        _h.Time.Advance(TimeSpan.FromHours(1));

        var again = await _h.Disputes.ReceiveRulingAsync(ruling, None);
        var lateReplay = await _h.Disputes.ReceiveRulingAsync(ruling with { DecidedAt = ruling.DecidedAt.AddMinutes(10) }, None);

        Assert.Equal((won.Version, won.UpdatedAt, won.DecidedAt), (again.Version, again.UpdatedAt, again.DecidedAt));
        Assert.Equal((won.Version, won.DecidedAt), (lateReplay.Version, lateReplay.DecidedAt));
        Assert.Equal(entries, (await _h.Ledger.ListAsync(order.OrderId, None)).Count);
        Assert.Equal(1, await _h.LedgerEntriesAsync(order, EntryKinds.ChargebackReversed));
        Assert.Empty(await DrainDisputeMessagesAsync());
        Assert.Equal(logged, _h.Logs.Lines.Count);

        Assert.Equal("DISPUTE_ALREADY_DECIDED", await RefusedAsync(() => _h.Disputes.ReceiveRulingAsync(ruling with { Outcome = CardDisputeOutcome.Lost }, None)));
        var stored = await Reload(answered);
        Assert.Equal((CardDisputeStatus.Won, 3, 1), (stored.Status, stored.Version, await _h.LedgerEntriesAsync(order, EntryKinds.ChargebackReversed)));

        var other = await Answer(await Dispute(await _h.CompletedOrderAsync())); // and the other way round: lost, then a win
        await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(other.NetworkCaseId, CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None);
        Assert.Equal("DISPUTE_ALREADY_DECIDED", await RefusedAsync(() => _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(other.NetworkCaseId, CardDisputeOutcome.Won, _h.Time.GetUtcNow()), None)));
        Assert.Equal((CardDisputeStatus.Lost, 3), ((await Reload(other)).Status, (await Reload(other)).Version));
    }

    [Fact]
    public async Task ALoss_TheGatewayAlreadyRecorded_IsNotRecordedAgainWhenTheNetworkRulesTheSameWay_AndAWinIsRefused()
    {
        var accepted = await Dispute(await _h.CompletedOrderAsync());
        await _h.Disputes.AcceptAsync(Client, accepted.DisputeId, None);
        var expired = await Dispute(await _h.CompletedOrderAsync());
        _h.Time.Advance(expired.RespondBy - _h.Time.GetUtcNow());
        Assert.Equal(1, await _h.Disputes.CloseExpiredAsync(10, None));
        await DrainDisputeMessagesAsync();

        foreach (var lostAlready in new[] { accepted, expired })
        {
            var before = await Reload(lostAlready);
            var late = await _h.Disputes.ReceiveRulingAsync(
                new CardDisputeRuling(lostAlready.NetworkCaseId, CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None);

            Assert.Equal((before.Status, before.Version, before.UpdatedAt, before.DecidedAt), (late.Status, late.Version, late.UpdatedAt, late.DecidedAt));
            Assert.Null(late.DecidedAt); // it was lost before the network ruled
            Assert.Equal("DISPUTE_ALREADY_DECIDED", await RefusedAsync(() => _h.Disputes.ReceiveRulingAsync(
                new CardDisputeRuling(lostAlready.NetworkCaseId, CardDisputeOutcome.Won, _h.Time.GetUtcNow()), None)));
        }

        Assert.Empty(await DrainDisputeMessagesAsync());
    }

    [Fact]
    public async Task ARuling_IsJudgedOnTheDisputeAsItIsOnceTheLockIsHeld_NotAsItWasWhenTheCaseWasLookedUp()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());
        var asLookedUp = await Reload(dispute); // still open when the case was looked up
        await Answer(dispute); // answered before the lock was taken
        var store = new ListingDisputeStore(_h.DisputeStore) { StaleByCase = asLookedUp };
        var service = new CardDisputeService(_h.Orders, _h.Attempts, store, _h.Locks, _h.Time, new CapturingLogger<CardDisputeService>(_h.Logs));

        var won = await service.ReceiveRulingAsync(new CardDisputeRuling(dispute.NetworkCaseId, CardDisputeOutcome.Won, _h.Time.GetUtcNow()), None);

        Assert.Equal((CardDisputeStatus.Won, 3), (won.Status, won.Version));
    }

    [Fact]
    public async Task ARulingForACaseTheGatewayNeverRecorded_IsRefused_EvenInOtherLetters()
    {
        var dispute = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        await DrainDisputeMessagesAsync();

        Assert.Equal("DISPUTE_UNKNOWN", await RefusedAsync(() => _h.Disputes.ReceiveRulingAsync(
            new CardDisputeRuling("sbx_cbk_nobody_opened_this", CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None)));
        Assert.Equal("DISPUTE_UNKNOWN", await RefusedAsync(() => _h.Disputes.ReceiveRulingAsync(
            new CardDisputeRuling(dispute.NetworkCaseId.ToUpperInvariant(), CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _h.Disputes.ReceiveRulingAsync(null!, None));

        Assert.Equal(CardDisputeStatus.UnderReview, (await Reload(dispute)).Status);
        Assert.Empty(await DrainDisputeMessagesAsync());
    }

    // ---- the sandbox network's rulings ----

    [Fact]
    public async Task TheSandboxNetwork_IsNotAskedToRule_WhenTheGatewayWouldRefuseTheRuling()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());

        Assert.Equal("DISPUTE_NOT_ANSWERED", await RefusedAsync(() => Decide(dispute, CardDisputeOutcome.Won))); // nothing to rule for yet
        var lost = await Decide(dispute, CardDisputeOutcome.Lost); // the network never ruled, so it rules against the merchant now

        Assert.Equal((CardDisputeStatus.Lost, 2), (lost.Status, lost.Version));

        var answered = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        var won = await Decide(answered, CardDisputeOutcome.Won);
        Assert.Equal("DISPUTE_ALREADY_DECIDED", await RefusedAsync(() => Decide(answered, CardDisputeOutcome.Lost))); // the network rules once
        Assert.Equal(CardDisputeStatus.Won, (await Decide(answered, CardDisputeOutcome.Won)).Status); // and says the same again
        Assert.Equal((CardDisputeStatus.Won, won.Version), ((await Reload(answered)).Status, (await Reload(answered)).Version));
    }

    [Fact]
    public async Task TheSandboxNetworkRules_ForAnAnsweredDispute_AtItsOwnTime_AndTheGatewayRecordsIt()
    {
        var order = await _h.CompletedOrderAsync();
        var answered = await Answer(await Dispute(order));
        _h.Time.Advance(TimeSpan.FromDays(3));

        var won = await Decide(answered, CardDisputeOutcome.Won);

        Assert.Equal((CardDisputeStatus.Won, (DateTimeOffset?)_h.Time.GetUtcNow()), (won.Status, won.DecidedAt));
        var reversal = Assert.Single(await _h.Ledger.ListAsync(order.OrderId, None), entry => entry.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal((answered.NetworkCaseId, 10_000m, won.DecidedAt), (reversal.External!.Id, reversal.External.Amount.Amount, reversal.External.OccurredAt));
    }

    [Fact]
    public async Task TheSandboxNetwork_DoesNotRuleOnAnotherMerchantsDispute_OrOneItNoLongerKnows()
    {
        var dispute = await Answer(await Dispute(await _h.CompletedOrderAsync()));

        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.DisputeSimulator.DecideAsync("client-b", dispute.DisputeId, CardDisputeOutcome.Lost, None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.DisputeSimulator.DecideAsync(Client, Guid.NewGuid(), CardDisputeOutcome.Lost, None)));
        var restarted = new SandboxDisputeSimulator(_h.Orders, _h.Attempts, new SandboxCardRail(_h.Time), _h.Disputes); // the network forgets its payments on restart
        var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => restarted.DecideAsync(Client, dispute.DisputeId, CardDisputeOutcome.Won, None));

        Assert.Equal("DISPUTE_NOT_SUPPORTED", refused.Code);
        Assert.Contains("forgets", refused.Message, StringComparison.Ordinal);
        Assert.Equal((CardDisputeStatus.UnderReview, 2), ((await Reload(dispute)).Status, (await Reload(dispute)).Version));
    }

    // ---- refunds meet the outcome ----

    [Fact]
    public async Task ARefundWaitingForTheNetwork_IsSentOnceTheMerchantWinsTheDispute_ButNotAfterALoss()
    {
        var order = await _h.CompletedOrderAsync();
        _h.CardRail.FailRefunds = 1;
        var waiting = await Refund(order, 2_500m);
        var answered = await Answer(await Dispute(order)); // the network has given nothing back, so it took all of it
        Assert.Equal(MerchantRefundStatus.Pending, waiting.Status);
        Assert.Equal(new RefundSweepResult(0, 1), await _h.Refunds.SendPendingAsync(None)); // it will not give back more than it took

        await Decide(answered, CardDisputeOutcome.Won);

        Assert.Equal(new RefundSweepResult(1, 0), await _h.Refunds.SendPendingAsync(None));
        Assert.Equal(MerchantRefundStatus.Succeeded, Assert.Single(await _h.Refunds.ListAsync(Client, order.OrderId, None)).Status);

        var otherOrder = await _h.CompletedOrderAsync();
        _h.CardRail.FailRefunds = 1;
        await Refund(otherOrder, 2_500m);
        var otherAnswered = await Answer(await Dispute(otherOrder));

        await Decide(otherAnswered, CardDisputeOutcome.Lost);

        Assert.Equal(new RefundSweepResult(0, 1), await _h.Refunds.SendPendingAsync(None)); // the customer keeps the money, so there is none to give back
        Assert.Equal(MerchantRefundStatus.Pending, Assert.Single(await _h.Refunds.ListAsync(Client, otherOrder.OrderId, None)).Status);
    }

    [Fact]
    public async Task AWonDispute_StillStopsNewRefundsOfThePayment()
    {
        var order = await _h.CompletedOrderAsync();
        var answered = await Answer(await Dispute(order));
        await Decide(answered, CardDisputeOutcome.Won);

        Assert.Equal("PAYMENT_DISPUTED", await RefusedAsync(() => Refund(order, 1m)));
        Assert.Empty(await _h.Refunds.ListAsync(Client, order.OrderId, None));
    }

    // ---- the deadline passes ----

    [Fact]
    public async Task ADisputeNotAnswered_IsLostAtItsDeadline_BooksNothing_AndIsNotifiedAndLogged()
    {
        var order = await _h.CompletedOrderAsync();
        var dispute = await Dispute(order);
        await DrainDisputeMessagesAsync();
        var entriesBefore = (await _h.Ledger.ListAsync(order.OrderId, None)).Count;
        _h.Time.Advance(dispute.RespondBy - _h.Time.GetUtcNow());

        Assert.Equal(1, await _h.Disputes.CloseExpiredAsync(10, None));

        var lost = await Reload(dispute);
        Assert.Equal((CardDisputeStatus.Lost, 2, dispute.RespondBy, null), (lost.Status, lost.Version, lost.UpdatedAt, lost.DecidedAt));
        Assert.Equal(
            (2, (CardDisputeStatus?)CardDisputeStatus.Open, CardDisputeStatus.Lost, dispute.RespondBy, "DEADLINE_PASSED"),
            (lost.Events[1].Sequence, lost.Events[1].From, lost.Events[1].To, lost.Events[1].OccurredAt, lost.Events[1].Reason));
        var message = Assert.Single(await DrainDisputeMessagesAsync());
        Assert.Equal((2, "Lost", "DEADLINE_PASSED"), (message.Sequence, StatusOf(message), CauseOf(message)));
        Assert.Equal(entriesBefore, (await _h.Ledger.ListAsync(order.OrderId, None)).Count);
        Assert.Contains(_h.Logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal)
            && line.Contains(dispute.NetworkCaseId, StringComparison.Ordinal) && line.Contains("not answered", StringComparison.Ordinal)
            && line.Contains("10000.00 INR", StringComparison.Ordinal));
        Assert.Equal(0, await _h.Disputes.CloseExpiredAsync(10, None)); // closed once
        Assert.Empty(await DrainDisputeMessagesAsync());
    }

    [Fact]
    public async Task TheSweep_LeavesAlone_DisputesBeforeTheirDeadline_AndAnsweredOnesAndOnesAlreadyDecided()
    {
        var early = await Dispute(await _h.CompletedOrderAsync());
        var answered = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        var ruled = await Dispute(await _h.CompletedOrderAsync());
        await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(ruled.NetworkCaseId, CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None);
        var accepted = await Dispute(await _h.CompletedOrderAsync());
        await _h.Disputes.AcceptAsync(Client, accepted.DisputeId, None);

        _h.Time.Advance(early.RespondBy - _h.Time.GetUtcNow() - TimeSpan.FromTicks(10)); // a microsecond before the deadline
        Assert.Equal(0, await _h.Disputes.CloseExpiredAsync(10, None));
        _h.Time.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(1, await _h.Disputes.CloseExpiredAsync(10, None)); // only the one never answered

        Assert.Equal(CardDisputeStatus.Lost, (await Reload(early)).Status);
        Assert.Equal((CardDisputeStatus.UnderReview, 2), ((await Reload(answered)).Status, (await Reload(answered)).Version)); // the network decides it
        Assert.Equal((CardDisputeStatus.Lost, 2, "NETWORK_RULED_AGAINST_MERCHANT"), ((await Reload(ruled)).Status, (await Reload(ruled)).Version, (await Reload(ruled)).Events[^1].Reason));
        Assert.Equal("DISPUTE_ACCEPTED", (await Reload(accepted)).Events[^1].Reason);
    }

    [Fact]
    public async Task TheSweep_ClosesAtMostTheLimit_OldestDeadlineFirst_AndTheRestOnTheNextPass()
    {
        var firstOrder = await _h.CompletedOrderAsync();
        var secondOrder = await _h.CompletedOrderAsync();
        var thirdOrder = await _h.CompletedOrderAsync();
        var now = _h.Time.GetUtcNow();
        var late = await _h.Disputes.ReceiveAsync(await NoticeAsync(firstOrder, "sbx_cbk_late", now.AddDays(9)), None); // heard of first, due last
        var soon = await _h.Disputes.ReceiveAsync(await NoticeAsync(secondOrder, "sbx_cbk_soon", now.AddDays(5)), None);
        var middle = await _h.Disputes.ReceiveAsync(await NoticeAsync(thirdOrder, "sbx_cbk_middle", now.AddDays(7)), None);
        Assert.Equal(0, await _h.Disputes.CloseExpiredAsync(10, None));
        _h.Time.Advance(TimeSpan.FromDays(10));

        Assert.Equal(2, await _h.Disputes.CloseExpiredAsync(2, None));
        Assert.Equal(
            (CardDisputeStatus.Lost, CardDisputeStatus.Lost, CardDisputeStatus.Open),
            ((await Reload(soon)).Status, (await Reload(middle)).Status, (await Reload(late)).Status));
        Assert.Equal((_h.Time.GetUtcNow(), _h.Time.GetUtcNow()), ((await Reload(soon)).UpdatedAt, (await Reload(soon)).Events[1].OccurredAt)); // closed when the sweep ran, not when it fell due

        Assert.Equal(1, await _h.Disputes.CloseExpiredAsync(2, None));
        Assert.Equal(0, await _h.Disputes.CloseExpiredAsync(2, None));
        Assert.Equal(CardDisputeStatus.Lost, (await Reload(late)).Status);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _h.Disputes.CloseExpiredAsync(0, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _h.Disputes.CloseExpiredAsync(-1, None));
    }

    [Fact]
    public async Task TheSweep_SkipsADisputeThatIsNotDueOrWasDecidedOrChangedSinceItWasListed_AndGoesOnWithTheRest()
    {
        var ruledSince = await Dispute(await _h.CompletedOrderAsync());
        var conflicting = await Dispute(await _h.CompletedOrderAsync());
        var due = await Dispute(await _h.CompletedOrderAsync());
        _h.Time.Advance(TimeSpan.FromDays(3));
        var notDue = await Dispute(await _h.CompletedOrderAsync()); // heard of three days later, so due three days later
        var staleOpen = await Reload(ruledSince); // as it was when the list was read
        _h.Time.Advance(due.RespondBy - _h.Time.GetUtcNow()); // the first three are due now, the last is not
        await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(ruledSince.NetworkCaseId, CardDisputeOutcome.Lost, _h.Time.GetUtcNow()), None);
        var store = new ListingDisputeStore(_h.DisputeStore)
        {
            ConflictOn = conflicting.DisputeId,
            Listed = [await Reload(notDue), staleOpen, await Reload(conflicting), await Reload(due)],
        };
        var service = new CardDisputeService(_h.Orders, _h.Attempts, store, _h.Locks, _h.Time, new CapturingLogger<CardDisputeService>(_h.Logs));

        Assert.Equal(1, await service.CloseExpiredAsync(10, None));

        Assert.Equal((CardDisputeStatus.Lost, "DEADLINE_PASSED"), ((await Reload(due)).Status, (await Reload(due)).Events[^1].Reason));
        Assert.Equal(
            (CardDisputeStatus.Lost, 2, "NETWORK_RULED_AGAINST_MERCHANT"),
            ((await Reload(ruledSince)).Status, (await Reload(ruledSince)).Version, (await Reload(ruledSince)).Events[^1].Reason));
        Assert.Equal((CardDisputeStatus.Open, 1), ((await Reload(conflicting)).Status, (await Reload(conflicting)).Version)); // the next pass sees what became of it
        Assert.Equal((CardDisputeStatus.Open, 1), ((await Reload(notDue)).Status, (await Reload(notDue)).Version));
    }

    // ---- the daily report ----

    [Fact]
    public async Task TheDailyReport_ListsTheMoneyAWonDisputeGivesBack_AtTheNetworksTimeOfRuling_AndTheBooksMatchIt()
    {
        var order = await _h.CompletedOrderAsync();
        var answered = await Answer(await Dispute(order));
        _h.Time.Advance(TimeSpan.FromHours(2));
        var heardAt = _h.Time.GetUtcNow();
        var ruledAt = heardAt.AddMinutes(-3); // the network ruled a little before it told the gateway

        await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(answered.NetworkCaseId, CardDisputeOutcome.Won, ruledAt), None);

        var lines = (await ReportAsync(Day)).Lines;
        var reversal = Assert.Single(lines, line => line.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal(
            (answered.NetworkCaseId, (Guid?)order.OrderId, 10_000m, ruledAt),
            (reversal.Reference, reversal.OrderId, reversal.Amount.Amount, reversal.OccurredAt));
        Assert.Single(lines, line => line.Kind == EntryKinds.Chargeback && line.Reference == answered.NetworkCaseId); // the chargeback it undoes stays reported

        _h.Time.Advance(TimeSpan.FromHours(20)); // the next afternoon in India
        var run = Assert.Single(
            await _h.Services.GetRequiredService<ReconciliationService>().RunAsync(Day, None),
            entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((3, 3, 3), (run.ReportLines, run.LedgerEntries, run.Matched)); // the payment, the chargeback and its reversal
        Assert.Empty(run.Discrepancies);
    }

    [Fact]
    public async Task ADisputeTheMerchantLost_GivesNothingBack_SoItAddsNothingToTheReport_HoweverItWasLost()
    {
        var ruledAgainst = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        var accepted = await Dispute(await _h.CompletedOrderAsync());
        var lapsed = await Dispute(await _h.CompletedOrderAsync());
        _h.Time.Advance(TimeSpan.FromHours(1));
        await Decide(ruledAgainst, CardDisputeOutcome.Lost);
        await _h.Disputes.AcceptAsync(Client, accepted.DisputeId, None);

        var lines = (await ReportAsync(Day)).Lines;
        Assert.DoesNotContain(lines, line => line.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal(3, lines.Count(line => line.Kind == EntryKinds.Chargeback)); // only what the network took, on the day it took it

        _h.Time.Advance(TimeSpan.FromDays(7)); // the third was never answered: its deadline passes
        Assert.Equal(1, await _h.Disputes.CloseExpiredAsync(10, None));
        Assert.Equal(CardDisputeStatus.Lost, (await Reload(lapsed)).Status);
        Assert.Empty((await ReportAsync(new DateOnly(2026, 12, 1))).Lines); // the day it lapsed: nothing moved

        var run = Assert.Single(
            await _h.Services.GetRequiredService<ReconciliationService>().RunAsync(Day, None),
            entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((6, 6, 6), (run.ReportLines, run.LedgerEntries, run.Matched)); // three payments and three chargebacks
        Assert.Empty(run.Discrepancies);
    }

    [Fact]
    public async Task AWonDisputesMoneyBack_IsOnTheReportOfTheDayTheNetworkRuled_EvenWhenTheGatewayHearsOfItAfterMidnight()
    {
        var justBefore = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        var atMidnight = await Answer(await Dispute(await _h.CompletedOrderAsync()));
        var heardAt = new DateTimeOffset(2026, 11, 24, 18, 31, 0, TimeSpan.Zero); // a minute after midnight in India
        _h.Time.Advance(heardAt - _h.Time.GetUtcNow());
        var ruledBefore = new DateTimeOffset(2026, 11, 24, 18, 29, 30, TimeSpan.Zero); // 23:59:30 on the 24th in India
        var ruledAtMidnight = new DateTimeOffset(2026, 11, 24, 18, 30, 0, TimeSpan.Zero); // the 25th's first moment

        await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(justBefore.NetworkCaseId, CardDisputeOutcome.Won, ruledBefore), None);
        await _h.Disputes.ReceiveRulingAsync(new CardDisputeRuling(atMidnight.NetworkCaseId, CardDisputeOutcome.Won, ruledAtMidnight), None);

        var first = Assert.Single((await ReportAsync(Day)).Lines, line => line.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal((justBefore.NetworkCaseId, ruledBefore), (first.Reference, first.OccurredAt));
        var second = Assert.Single((await ReportAsync(Day.AddDays(1))).Lines, line => line.Kind == EntryKinds.ChargebackReversed);
        Assert.Equal((atMidnight.NetworkCaseId, ruledAtMidnight), (second.Reference, second.OccurredAt));

        var reconciliation = _h.Services.GetRequiredService<ReconciliationService>();
        var firstRun = Assert.Single(await reconciliation.RunAsync(Day, None), entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((5, 5, 5), (firstRun.ReportLines, firstRun.LedgerEntries, firstRun.Matched)); // two payments, two chargebacks, one reversal
        Assert.Empty(firstRun.Discrepancies);
        _h.Time.Advance(TimeSpan.FromDays(1));
        var secondRun = Assert.Single(await reconciliation.RunAsync(Day.AddDays(1), None), entry => entry.Provider == GatewayProcessorProvider.ProviderName);
        Assert.Equal((1, 1, 1), (secondRun.ReportLines, secondRun.LedgerEntries, secondRun.Matched)); // the other reversal, whose chargeback is a day older
        Assert.Empty(secondRun.Discrepancies);
    }

    // ---- locks and arguments ----

    [Fact]
    public async Task EveryChangeToADispute_IsMadeUnderTheMerchantsRefundsLock_AndReleasesIt()
    {
        var key = OrderLockKeys.Refunds(Client);
        var first = await Dispute(await _h.CompletedOrderAsync());
        var second = await Dispute(await _h.CompletedOrderAsync());
        var third = await Dispute(await _h.CompletedOrderAsync());

        var before = _h.Locks.Acquisitions(key);
        await Answer(first);
        Assert.Equal((before + 1, false), (_h.Locks.Acquisitions(key), _h.Locks.IsHeld(key)));

        await _h.Disputes.AcceptAsync(Client, second.DisputeId, None);
        Assert.Equal((before + 2, false), (_h.Locks.Acquisitions(key), _h.Locks.IsHeld(key)));

        await Decide(first, CardDisputeOutcome.Won);
        Assert.Equal((before + 3, false), (_h.Locks.Acquisitions(key), _h.Locks.IsHeld(key)));

        _h.Time.Advance(third.RespondBy - _h.Time.GetUtcNow());
        await _h.Disputes.CloseExpiredAsync(10, None);
        Assert.Equal((before + 4, false), (_h.Locks.Acquisitions(key), _h.Locks.IsHeld(key))); // once for each dispute it closed
    }

    [Fact]
    public async Task AnAnswerOrAcceptance_NeedsAMerchant()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());

        await Assert.ThrowsAnyAsync<ArgumentException>(() => _h.Disputes.AnswerAsync(" ", dispute.DisputeId, Evidence, None));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _h.Disputes.AnswerAsync(null!, dispute.DisputeId, Evidence, None));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _h.Disputes.AcceptAsync(" ", dispute.DisputeId, None));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _h.Disputes.AcceptAsync(null!, dispute.DisputeId, None));
    }

    // ---- what a reviewer sees ----

    [Fact]
    public async Task AReviewer_ReadsAnyMerchantsDispute_WhileTheMerchantReadsOnlyItsOwn_AndOneThatDoesNotExistIsNotFound()
    {
        var dispute = await Dispute(await _h.CompletedOrderAsync());

        var seen = await _h.Disputes.GetForReviewAsync(dispute.DisputeId, None);

        Assert.Equal((dispute.DisputeId, Client, dispute.NetworkCaseId), (seen.DisputeId, seen.ClientId, seen.NetworkCaseId));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.GetAsync("client-b", dispute.DisputeId, None)));
        Assert.Equal("DISPUTE_NOT_FOUND", await NotFoundAsync(() => _h.Disputes.GetForReviewAsync(Guid.NewGuid(), None)));
    }

    [Fact]
    public async Task AReviewersLists_AreTheDisputesStillGoing_AndTheOnesThatEnded_AtTheLimitAsked()
    {
        var accepted = await Dispute(await _h.CompletedOrderAsync());
        var going = await Dispute(await _h.CompletedOrderAsync());
        var answered = await Dispute(await _h.CompletedOrderAsync());
        await _h.Disputes.AcceptAsync(Client, accepted.DisputeId, None);
        await Answer(answered);

        var ongoing = await _h.Disputes.ListOngoingAsync(10, None);
        var ended = await _h.Disputes.ListEndedAsync(10, None);

        Assert.Equal(new[] { going.DisputeId, answered.DisputeId }.Order(), ongoing.Select(dispute => dispute.DisputeId).Order()); // one deadline: both opened at one moment
        Assert.Equal([accepted.DisputeId], ended.Select(dispute => dispute.DisputeId));
        Assert.Single(await _h.Disputes.ListOngoingAsync(1, None));
        Assert.Single(await _h.Disputes.ListEndedAsync(1, None));
    }

    // ---- helpers ----

    private Task<CardDispute> Dispute(PaymentOrder order) =>
        _h.DisputeSimulator.OpenAsync(Client, order.OrderId, null, CardDisputeReason.NotReceived, None);

    private Task<CardDispute> Answer(CardDispute dispute, string? text = Evidence) =>
        _h.Disputes.AnswerAsync(Client, dispute.DisputeId, text, None);

    private Task<CardDispute> Decide(CardDispute dispute, CardDisputeOutcome outcome) =>
        _h.DisputeSimulator.DecideAsync(Client, dispute.DisputeId, outcome, None);

    private Task<CardDispute> Reload(CardDispute dispute) => _h.Disputes.GetAsync(Client, dispute.DisputeId, None);

    /// <summary>The processor's report for a business day in India, which starts at 18:30 UTC the evening before.</summary>
    private Task<SettlementReport> ReportAsync(DateOnly day)
    {
        var start = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero).AddHours(-5.5);
        return _h.Provider.GetReportAsync(day, start, start.AddDays(1), None);
    }

    private Task<MerchantRefund> Refund(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    /// <summary>The network's notice for the order's card payment, with the deadline it chooses.</summary>
    private async Task<CardDisputeNotice> NoticeAsync(PaymentOrder order, string caseId, DateTimeOffset respondBy)
    {
        var reference = (await _h.Attempts.FindCapturedForOrderAsync(order.OrderId, None))!.RailReference!;
        return new CardDisputeNotice(caseId, reference, new Money(1_000m, Fixtures.Inr), CardDisputeReason.NotReceived, _h.Time.GetUtcNow(), respondBy);
    }

    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<GatewayRuleException>(action)).Code;

    private static async Task<string> NotFoundAsync(Func<Task> action) => (await Assert.ThrowsAsync<ResourceNotFoundException>(action)).Code;

    /// <summary>The dispute notifications waiting to be delivered, in order, marked delivered so the next call sees only newer ones.</summary>
    private async Task<List<OutboxMessage>> DrainDisputeMessagesAsync()
    {
        var outbox = _h.Services.GetRequiredService<InMemoryOutbox>();
        var at = _h.Time.GetUtcNow().AddDays(1);
        var drained = new List<OutboxMessage>();
        for (var claimed = await outbox.ClaimDueAsync(at, TimeSpan.FromSeconds(1), 100, None); claimed.Count > 0; claimed = await outbox.ClaimDueAsync(at, TimeSpan.FromSeconds(1), 100, None))
        {
            foreach (var message in claimed)
            {
                drained.Add(message);
                await outbox.MarkDeliveredAsync(message.MessageId, at, None);
            }
        }

        return [.. drained.Where(message => message.AggregateType == CardDisputeNotifications.DisputeAggregate)];
    }

    private static string StatusOf(OutboxMessage message) => DataOf(message, "status");

    private static string CauseOf(OutboxMessage message) => DataOf(message, "cause");

    private static string DataOf(OutboxMessage message, string name)
    {
        using var payload = System.Text.Json.JsonDocument.Parse(message.Payload);
        return payload.RootElement.GetProperty("data").GetProperty(name).GetString()!;
    }

    private static Dictionary<string, string?> Settings() => new()
    {
        // These tests pay many orders of one merchant with one test card; the limits on that have their own tests.
        ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
        ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
        ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
    };

    /// <summary>A dispute store that lists what a test says it should, and refuses one dispute's save as if another process had changed it.</summary>
    private sealed class ListingDisputeStore(ICardDisputeStore inner) : ICardDisputeStore
    {
        public IReadOnlyList<CardDispute>? Listed { get; set; }

        public Guid? ConflictOn { get; set; }

        /// <summary>What a look-up by network case returns, when a test says the dispute changed since.</summary>
        public CardDispute? StaleByCase { get; set; }

        public Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            inner.AddAsync(dispute, journalEntries, cancellationToken);

        public Task SaveAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            dispute.DisputeId == ConflictOn ? throw new CardDisputeConcurrencyException() : inner.SaveAsync(dispute, journalEntries, cancellationToken);

        public Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken) => inner.FindAsync(disputeId, cancellationToken);

        public Task<CardDispute?> FindByNetworkCaseAsync(string networkCaseId, CancellationToken cancellationToken) =>
            StaleByCase is { } stale && stale.NetworkCaseId == networkCaseId
                ? Task.FromResult<CardDispute?>(stale)
                : inner.FindByNetworkCaseAsync(networkCaseId, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListOpenPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
            Listed is { } listed ? Task.FromResult(listed) : inner.ListOpenPastDeadlineAsync(now, limit, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListDecidedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
            inner.ListDecidedBetweenAsync(windowStart, windowEnd, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListOngoingAsync(int limit, CancellationToken cancellationToken) => inner.ListOngoingAsync(limit, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListEndedAsync(int limit, CancellationToken cancellationToken) => inner.ListEndedAsync(limit, cancellationToken);

        public Task<CardDispute?> FindForAttemptAsync(Guid attemptId, CancellationToken cancellationToken) => inner.FindForAttemptAsync(attemptId, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) => inner.ListForOrderAsync(orderId, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListForMerchantAsync(string clientId, int limit, CancellationToken cancellationToken) =>
            inner.ListForMerchantAsync(clientId, limit, cancellationToken);

        public Task<IReadOnlyList<CardDispute>> ListOpenedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
            inner.ListOpenedBetweenAsync(windowStart, windowEnd, cancellationToken);
    }
}
