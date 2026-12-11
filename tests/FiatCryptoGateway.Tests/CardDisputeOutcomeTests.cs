using System.Globalization;
using System.Text.Json;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What happens to an open card dispute: the merchant answers it with evidence or accepts it, the card network rules on it,
/// or the deadline passes. The steps, their rules, the books of a won dispute and what the merchant is told.
/// </summary>
public sealed class CardDisputeOutcomeTests
{
    private const string Reference = "card_0123";
    private const string CaseId = "sbx_cbk_1";
    private static readonly DateTimeOffset OpenedAt = Fixtures.Start.AddDays(3);
    private static readonly DateTimeOffset Now = OpenedAt.AddSeconds(2);
    private static readonly DateTimeOffset Deadline = OpenedAt.AddDays(7);
    private static readonly DateTimeOffset Later = OpenedAt.AddDays(1);

    public static TheoryData<string?> NoEvidence => [null, "", " ", " \t\r\n "];

    public static TheoryData<string> EvidenceWithACardNumber =>
    [
        "The customer paid with 4111 1111 1111 1111 on the day",
        "4111-1111-1111-1111",
        "4111111111111",
        "ref:4 1 1 1 1 1 1 1 1 1 1 1 1 end",
    ];

    public static TheoryData<string> EvidenceThatIsNotPlainText => ["bell\u0007", "null\0byte", "escape\u001b[31m", "delete\u007f", "next line\u0085end"];

    public static TheoryData<string> PlainEvidence =>
    [
        "Delivered on 12 Dec. Tracking AB123456789.",
        "Line one\nline two\r\nline three\twith a tab",
        "411111111111 is twelve digits, not a card number",
        "4111  1111  1111  1111 has two spaces between the groups",
        "Ünïcödé — evidence in any language: पहुँचा दिया गया",
    ];

    // ---- the merchant answers ----

    [Fact]
    public void TheMerchantAnswers_AnOpenDispute_WithEvidence_AndTheNetworkDecidesOnIt()
    {
        var dispute = Open();
        var at = Later.AddHours(5);

        dispute.Answer("  Delivered on 12 Dec, tracking AB123.\n", at);

        Assert.Equal(CardDisputeStatus.UnderReview, dispute.Status);
        Assert.Equal(new CardDisputeEvidence("Delivered on 12 Dec, tracking AB123.", at), dispute.Evidence); // trimmed, and when it was given
        Assert.Equal(at, dispute.UpdatedAt);
        Assert.Equal(Now, dispute.CreatedAt);
        Assert.Null(dispute.DecidedAt);
        Assert.Equal(
            [
                new CardDisputeEvent(1, null, CardDisputeStatus.Open, Now, "DISPUTE_OPENED"),
                new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.UnderReview, at, "EVIDENCE_SUBMITTED"),
            ],
            dispute.Events);
        Assert.Equal(0, dispute.Version); // not stored yet
    }

    [Fact]
    public void AnAnswer_IsTakenUntilTheNetworksDeadline_AndNotAtIt()
    {
        var onTime = Open();
        onTime.Answer("In time", Deadline.AddTicks(-1));
        Assert.Equal(CardDisputeStatus.UnderReview, onTime.Status);

        var late = Open();
        var refused = Assert.Throws<GatewayRuleException>(() => late.Answer("Too late", Deadline));

        Assert.Equal("DISPUTE_DEADLINE_PASSED", refused.Code);
        Assert.Contains(Deadline.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture), refused.Message, StringComparison.Ordinal);
        Assert.Equal("DISPUTE_DEADLINE_PASSED", Refused(() => Open().Answer("Much too late", Deadline.AddDays(30))));
        AssertUntouched(late);
    }

    [Fact]
    public void AnAnswer_IsFinal_AndTheSameAnswerSentAgainIsRecognised()
    {
        var dispute = Open();
        dispute.Answer("Delivered on 12 Dec.", Later);

        Assert.Equal("DISPUTE_ALREADY_ANSWERED", Refused(() => dispute.Answer("Something else", Later.AddHours(1))));
        Assert.Equal("DISPUTE_ALREADY_ANSWERED", Refused(() => dispute.Answer("Delivered on 12 Dec.", Later.AddHours(1)))); // the service answers a repeat itself

        Assert.True(dispute.WasAnsweredWith("Delivered on 12 Dec."));
        Assert.True(dispute.WasAnsweredWith("  Delivered on 12 Dec.\n")); // as it was kept: trimmed
        Assert.False(dispute.WasAnsweredWith("Delivered on 13 Dec."));
        Assert.False(dispute.WasAnsweredWith("DELIVERED ON 12 DEC.")); // letter for letter: the answer is evidence
        Assert.False(Open().WasAnsweredWith("Delivered on 12 Dec."));
        Assert.Equal(2, dispute.Events.Count);
        Assert.Equal("Delivered on 12 Dec.", dispute.Evidence!.Text);
        Assert.Equal(Later, dispute.Evidence.SubmittedAt);
    }

    [Fact]
    public void AnAnswerThatIsMissing_NeedsEvidence_WhetherItIsGivenOrAskedAbout()
    {
        var dispute = Open();

        Assert.Equal("EVIDENCE_REQUIRED", Refused(() => dispute.Answer(null, Later)));
        Assert.False(dispute.WasAnsweredWith(null)); // nothing was answered, so nothing was answered with this
        Assert.Equal("EVIDENCE_REQUIRED", Refused(() => Answered().WasAnsweredWith(null)));
        Assert.Equal("EVIDENCE_REQUIRED", Refused(() => Answered().WasAnsweredWith("   ")));
        Assert.Equal((CardDisputeStatus.Open, 1, null), (dispute.Status, dispute.Events.Count, dispute.Evidence));
    }

    [Fact]
    public void OnlyADisputeTheMerchantAccepted_IsKnownToHaveBeenAccepted()
    {
        Assert.True(Accepted().WasAccepted);

        foreach (var notAccepted in new[] { Open(), Answered(), Won(), LostAfterAnswering(), RuledAgainstWithoutAnAnswer(), Expired() })
        {
            Assert.False(notAccepted.WasAccepted);
        }
    }

    [Theory]
    [MemberData(nameof(NoEvidence))]
    public void AnAnswer_NeedsEvidence(string? evidence)
    {
        var dispute = Open();

        Assert.Equal("EVIDENCE_REQUIRED", Refused(() => dispute.Answer(evidence!, Later)));
        AssertUntouched(dispute);
    }

    [Fact]
    public void Evidence_IsAtMostFiveThousandCharacters_OnceTrimmed()
    {
        var longest = new string('x', 5000);
        var dispute = Open();
        dispute.Answer($"  {longest}\n ", Later);
        Assert.Equal(longest, dispute.Evidence!.Text);

        var tooLong = Open();
        var refused = Assert.Throws<GatewayRuleException>(() => tooLong.Answer(new string('x', 5001), Later));
        Assert.Equal("EVIDENCE_REQUIRED", refused.Code);
        Assert.Contains("5000", refused.Message, StringComparison.Ordinal);
        Assert.Equal(5000, CardDispute.MaxEvidenceLength);
        AssertUntouched(tooLong);
    }

    [Theory]
    [MemberData(nameof(EvidenceWithACardNumber))]
    public void Evidence_NeverHoldsACardNumber(string evidence)
    {
        var dispute = Open();

        Assert.Equal("INVALID_EVIDENCE", Refused(() => dispute.Answer(evidence, Later)));
        AssertUntouched(dispute);
    }

    [Theory]
    [MemberData(nameof(EvidenceThatIsNotPlainText))]
    public void Evidence_IsPlainText(string evidence)
    {
        var dispute = Open();

        Assert.Equal("INVALID_EVIDENCE", Refused(() => dispute.Answer(evidence, Later)));
        AssertUntouched(dispute);
    }

    [Theory]
    [MemberData(nameof(PlainEvidence))]
    public void PlainEvidence_IsKeptAsWritten(string evidence)
    {
        var dispute = Open();

        dispute.Answer(evidence, Later);

        Assert.Equal(evidence, dispute.Evidence!.Text);
    }

    [Fact]
    public void ADisputeThatIsNotOpen_IsNotAnswered()
    {
        foreach (var closed in new[] { Accepted(), Expired(), RuledAgainstWithoutAnAnswer() })
        {
            var refused = Assert.Throws<GatewayRuleException>(() => closed.Answer("Evidence", Later.AddDays(1)));
            Assert.Equal("DISPUTE_NOT_OPEN", refused.Code);
            Assert.Contains("Lost", refused.Message, StringComparison.Ordinal); // says where it stands
            Assert.Equal(CardDisputeStatus.Lost, closed.Status);
            Assert.Null(closed.Evidence);
        }

        foreach (var answered in new[] { Answered(), Won(), LostAfterAnswering() })
        {
            Assert.Equal("DISPUTE_ALREADY_ANSWERED", Refused(() => answered.Answer("Evidence", Later.AddDays(1))));
        }
    }

    // ---- the merchant accepts ----

    [Fact]
    public void TheMerchantAccepts_AnOpenDispute_AndLosesIt()
    {
        var dispute = Open();
        var at = Later.AddHours(2);

        dispute.Accept(at);

        Assert.Equal(CardDisputeStatus.Lost, dispute.Status);
        Assert.Equal(at, dispute.UpdatedAt);
        Assert.Null(dispute.Evidence);
        Assert.Null(dispute.DecidedAt); // the network has not ruled
        Assert.Equal(new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.Lost, at, "DISPUTE_ACCEPTED"), dispute.Events[^1]);
        Assert.Equal(2, dispute.Events.Count);
    }

    [Fact]
    public void AnAcceptance_NeedsAnOpenDispute_BeforeTheDeadline()
    {
        var late = Open();
        Assert.Equal("DISPUTE_DEADLINE_PASSED", Refused(() => late.Accept(Deadline)));
        AssertUntouched(late);

        Open().Accept(Deadline.AddTicks(-1));

        foreach (var notOpen in new[] { Answered(), Won(), Accepted(), Expired() })
        {
            Assert.Equal("DISPUTE_NOT_OPEN", Refused(() => notOpen.Accept(Later.AddDays(1))));
        }
    }

    // ---- the deadline passes ----

    [Fact]
    public void ADisputeNotAnsweredByTheDeadline_IsLost()
    {
        var dispute = Open();

        dispute.Expire(Deadline);

        Assert.Equal(CardDisputeStatus.Lost, dispute.Status);
        Assert.Equal(Deadline, dispute.UpdatedAt);
        Assert.Null(dispute.DecidedAt);
        Assert.Equal(new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.Lost, Deadline, "DEADLINE_PASSED"), dispute.Events[^1]);

        var later = Open();
        later.Expire(Deadline.AddHours(3)); // the check may run any time after the deadline
        Assert.Equal(CardDisputeStatus.Lost, later.Status);
    }

    [Fact]
    public void OnlyAnOpenDispute_PastItsDeadline_Expires()
    {
        var early = Open();
        Assert.Throws<InvalidOperationException>(() => early.Expire(Deadline.AddTicks(-1)));
        AssertUntouched(early);

        foreach (var notOpen in new[] { Answered(), Won(), Accepted(), Expired() })
        {
            var before = (notOpen.Status, notOpen.Events.Count);
            Assert.Throws<InvalidOperationException>(() => notOpen.Expire(Deadline.AddDays(1)));
            Assert.Equal(before, (notOpen.Status, notOpen.Events.Count));
        }
    }

    // ---- the network rules ----

    [Fact]
    public void TheNetworkRulesForTheMerchant_OnADisputeTheMerchantAnswered_AndItIsWon()
    {
        var dispute = Answered();
        var decidedAt = Later.AddDays(2);
        var now = decidedAt.AddSeconds(3);

        dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Won, decidedAt), now);

        Assert.Equal(CardDisputeStatus.Won, dispute.Status);
        Assert.Equal(decidedAt, dispute.DecidedAt); // by the network's clock
        Assert.Equal(now, dispute.UpdatedAt);
        Assert.Equal("Delivered on 12 Dec.", dispute.Evidence!.Text);
        Assert.Equal(new CardDisputeEvent(3, CardDisputeStatus.UnderReview, CardDisputeStatus.Won, now, "NETWORK_RULED_FOR_MERCHANT"), dispute.Events[^1]);
        Assert.Equal(3, dispute.Events.Count);
    }

    [Fact]
    public void TheNetworkRulesAgainstTheMerchant_OnAnAnsweredOrAnUnansweredDispute_AndItIsLost()
    {
        var decidedAt = Later.AddDays(2);
        var now = decidedAt.AddSeconds(3);

        var answered = Answered();
        answered.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Lost, decidedAt), now);
        Assert.Equal((CardDisputeStatus.Lost, (DateTimeOffset?)decidedAt, now), (answered.Status, answered.DecidedAt, answered.UpdatedAt));
        Assert.Equal(
            new CardDisputeEvent(3, CardDisputeStatus.UnderReview, CardDisputeStatus.Lost, now, "NETWORK_RULED_AGAINST_MERCHANT"), answered.Events[^1]);

        var unanswered = Open();
        unanswered.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Lost, decidedAt), now);
        Assert.Equal((CardDisputeStatus.Lost, (DateTimeOffset?)decidedAt, now), (unanswered.Status, unanswered.DecidedAt, unanswered.UpdatedAt));
        Assert.Equal(
            new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.Lost, now, "NETWORK_RULED_AGAINST_MERCHANT"), unanswered.Events[^1]);
        Assert.Null(unanswered.Evidence);
    }

    [Fact]
    public void TheNetworkDoesNotRuleForAMerchantThatDidNotAnswer()
    {
        var dispute = Open();

        var refused = Assert.Throws<GatewayRuleException>(() => dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Won, Later), Later));

        Assert.Equal("DISPUTE_NOT_ANSWERED", refused.Code);
        AssertUntouched(dispute);
    }

    [Fact]
    public void ADisputeWonOrLost_IsNotRuledOnAgain()
    {
        foreach (var ended in new[] { Won(), LostAfterAnswering(), Accepted(), Expired(), RuledAgainstWithoutAnAnswer() })
        {
            foreach (var outcome in Enum.GetValues<CardDisputeOutcome>())
            {
                var before = (ended.Status, ended.Events.Count, ended.DecidedAt, ended.UpdatedAt);

                var refused = Assert.Throws<GatewayRuleException>(() => ended.Rule(new CardDisputeRuling(CaseId, outcome, Deadline), Deadline));

                Assert.Equal("DISPUTE_ALREADY_DECIDED", refused.Code);
                Assert.Contains(ended.Status.ToString(), refused.Message, StringComparison.Ordinal);
                Assert.Equal(before, (ended.Status, ended.Events.Count, ended.DecidedAt, ended.UpdatedAt));
            }
        }
    }

    [Fact]
    public void ARulingAboutAnotherCase_OrFromBeforeTheDisputeOpened_IsNotApplied()
    {
        var dispute = Answered();

        Assert.Throws<ArgumentException>(() => dispute.Rule(new CardDisputeRuling("sbx_cbk_2", CardDisputeOutcome.Won, Later), Later));
        Assert.Throws<ArgumentException>(() => dispute.Rule(new CardDisputeRuling(CaseId.ToUpperInvariant(), CardDisputeOutcome.Won, Later), Later)); // case ids are exact
        Assert.Throws<ArgumentException>(() => dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Won, OpenedAt.AddTicks(-1)), Later));
        Assert.Throws<ArgumentNullException>(() => dispute.Rule(null!, Later));
        Assert.Equal(CardDisputeStatus.UnderReview, dispute.Status);
        Assert.Null(dispute.DecidedAt);

        dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Won, OpenedAt), Later); // the very moment it opened is not before it
        Assert.Equal(CardDisputeStatus.Won, dispute.Status);
    }

    [Fact]
    public void ARulingSentAgain_IsRecognisedByHowTheDisputeEnded()
    {
        Assert.True(Won().HasEndedAs(CardDisputeOutcome.Won));
        Assert.False(Won().HasEndedAs(CardDisputeOutcome.Lost));
        foreach (var lost in new[] { LostAfterAnswering(), Accepted(), Expired(), RuledAgainstWithoutAnAnswer() })
        {
            Assert.True(lost.HasEndedAs(CardDisputeOutcome.Lost));
            Assert.False(lost.HasEndedAs(CardDisputeOutcome.Won));
        }

        foreach (var going in new[] { Open(), Answered() })
        {
            Assert.False(going.HasEndedAs(CardDisputeOutcome.Won));
            Assert.False(going.HasEndedAs(CardDisputeOutcome.Lost));
        }
    }

    // ---- a copy, and a record that disagrees with itself ----

    [Fact]
    public void ACopyOfAnAnsweredAndRuledDispute_IsTheSameDispute_AndChangesIndependently()
    {
        var won = Won();
        won.Version = 3;

        var copy = won.Copy();

        Assert.NotSame(won, copy);
        Assert.Equal(
            (won.Status, won.Evidence, won.DecidedAt, won.UpdatedAt, won.Version, won.RespondBy, won.NetworkCaseId),
            (copy.Status, copy.Evidence, copy.DecidedAt, copy.UpdatedAt, copy.Version, copy.RespondBy, copy.NetworkCaseId));
        Assert.Equal(won.Events, copy.Events);

        var original = Answered();
        var other = original.Copy();
        other.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Lost, Later), Later); // changing the copy leaves the original alone
        Assert.Equal((CardDisputeStatus.UnderReview, 2, (DateTimeOffset?)null), (original.Status, original.Events.Count, original.DecidedAt));
        Assert.Equal((CardDisputeStatus.Lost, 3), (other.Status, other.Events.Count));

        var untouched = Open();
        var answeredCopy = untouched.Copy();
        answeredCopy.Answer("Evidence", Later);
        Assert.Equal((CardDisputeStatus.Open, 1), (untouched.Status, untouched.Events.Count));
        Assert.Null(untouched.Evidence);
    }

    [Fact]
    public void ARestoredRecord_WhoseStatusAnswerRulingAndHistoryDisagree_IsRefused()
    {
        var opened = new CardDisputeEvent(1, null, CardDisputeStatus.Open, Now, "DISPUTE_OPENED");
        var answered = new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.UnderReview, Later, "EVIDENCE_SUBMITTED");
        var won = new CardDisputeEvent(3, CardDisputeStatus.UnderReview, CardDisputeStatus.Won, Later.AddDays(1), "NETWORK_RULED_FOR_MERCHANT");
        var evidence = new CardDisputeEvidence("Delivered.", Later);

        // The record as it should be restores.
        var restored = Restore(CardDisputeStatus.Won, evidence, Later.AddDays(1), [opened, answered, won]);
        Assert.Equal((CardDisputeStatus.Won, evidence, (DateTimeOffset?)Later.AddDays(1)), (restored.Status, restored.Evidence, restored.DecidedAt));
        Assert.Equal(CardDisputeStatus.Open, Restore(CardDisputeStatus.Open, null, null, [opened]).Status);
        var inOrder = Restore(CardDisputeStatus.Won, evidence, Later.AddDays(1), [won, opened, answered]); // as a store may hand them over
        Assert.Equal([1, 2, 3], inOrder.Events.Select(entry => entry.Sequence));

        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.Open, null, null, [])); // no history
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.UnderReview, evidence, null, [opened])); // history ends elsewhere
        var accepted = new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.Lost, Later, "DISPUTE_ACCEPTED");
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.Lost, null, null, [opened])); // lost, but nothing says so
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.Open, null, null, [opened, accepted])); // still open, but its history says lost
        Assert.Equal(CardDisputeStatus.Lost, Restore(CardDisputeStatus.Lost, null, null, [opened, accepted]).Status);
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.Open, evidence, null, [opened])); // an answer it never gave
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.UnderReview, null, null, [opened, answered])); // an answer it lost
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.Won, evidence, null, [opened, answered, won])); // a ruling without its time
        Assert.Throws<InvalidOperationException>(() => Restore(CardDisputeStatus.UnderReview, evidence, Later, [opened, answered])); // a time without a ruling
        Assert.Throws<InvalidOperationException>(() => Restore(
            CardDisputeStatus.Lost, null, Later, [opened, new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.Lost, Later, "DISPUTE_ACCEPTED")]));
        Assert.Throws<InvalidOperationException>(() => Restore(
            CardDisputeStatus.Lost, null, null, [opened, new CardDisputeEvent(2, CardDisputeStatus.Open, CardDisputeStatus.Lost, Later, "NETWORK_RULED_AGAINST_MERCHANT")]));
    }

    // ---- the books ----

    [Fact]
    public void AWonDispute_IsBooked_AsTheMoneyComingBackToTheProcessor_AndTheMerchantOwingNothingMore()
    {
        var dispute = Won(amount: 4_000m);
        var at = Later.AddDays(2).AddSeconds(5);

        var entry = CardDisputePostings.Won(dispute, GatewayProcessorProvider.ProviderName, at);

        Assert.Equal(("CHARGEBACK_REVERSED", (Guid?)dispute.OrderId, at), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(EntryKinds.ChargebackReversed, entry.Kind);
        Assert.Equal(
            [
                ("assets:psp_clearing:gateway-processor", EntrySide.Debit, 4_000m, Fixtures.Inr.Id),
                ("assets:receivable_from_merchants", EntrySide.Credit, 4_000m, Fixtures.Inr.Id),
            ],
            entry.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.Amount, line.Account.Asset)));
        Assert.Equal( // the network's case, and the time it gave the money back, as the daily report lists them
            new ExternalReference(GatewayProcessorProvider.ProviderName, CaseId, new Money(4_000m, Fixtures.Inr), dispute.DecidedAt!.Value),
            entry.External);
        Assert.Throws<ArgumentException>(() => CardDisputePostings.Won(dispute, " ", at));
        Assert.Throws<ArgumentNullException>(() => CardDisputePostings.Won(null!, GatewayProcessorProvider.ProviderName, at));
    }

    [Fact]
    public void AWonDispute_UndoesTheChargeback_ExactlyOnBothAccounts()
    {
        var dispute = Won(amount: 4_000m);
        var chargeback = CardDisputePostings.Opened(dispute, GatewayProcessorProvider.ProviderName, Now);
        var reversal = CardDisputePostings.Won(dispute, GatewayProcessorProvider.ProviderName, Later);

        var net = chargeback.Lines.Concat(reversal.Lines)
            .GroupBy(line => line.Account.Code)
            .ToDictionary(group => group.Key, group => group.Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount));

        Assert.Equal(2, net.Count);
        Assert.All(net.Values, value => Assert.Equal(0m, value));
        Assert.NotEqual(chargeback.External!.Id + chargeback.Kind, reversal.External!.Id + reversal.Kind); // told apart by kind: same case, another movement
    }

    [Fact]
    public void OnlyADisputeTheNetworkRuledForTheMerchantOn_GetsTheMoneyBackBooked()
    {
        foreach (var notWon in new[] { Open(), Answered(), LostAfterAnswering(), Accepted(), Expired() })
        {
            Assert.Throws<InvalidOperationException>(() => CardDisputePostings.Won(notWon, GatewayProcessorProvider.ProviderName, Later));
        }
    }

    // ---- the merchant's notifications ----

    [Fact]
    public void TheMerchant_IsToldOfEachStep_WithWhyItHappened_OnceAndInSequence()
    {
        var dispute = Won(amount: 4_000m);

        var messages = CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 0);

        Assert.Equal([1, 2, 3], messages.Select(message => message.Sequence));
        Assert.Equal([2, 3], CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 1).Select(message => message.Sequence));
        Assert.Equal([3], CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 2).Select(message => message.Sequence));
        Assert.Empty(CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 3));
        Assert.All(messages, message => Assert.Equal(("client-a", "dispute", dispute.DisputeId, "dispute.status_changed"), (message.ClientId, message.AggregateType, message.AggregateId, message.EventType)));
        Assert.Equal(dispute.Events.Select(entry => entry.OccurredAt), messages.Select(message => message.OccurredAt));

        var steps = messages.Select(message =>
        {
            using var payload = JsonDocument.Parse(message.Payload);
            var data = payload.RootElement.GetProperty("data");
            return (
                data.GetProperty("sequence").GetInt32(),
                data.GetProperty("status").GetString(),
                data.GetProperty("previousStatus").ValueKind == JsonValueKind.Null ? null : data.GetProperty("previousStatus").GetString(),
                data.GetProperty("cause").GetString(),
                data.GetProperty("reason").GetString(),
                data.GetProperty("amount").GetString(),
                data.GetProperty("respondBy").GetDateTimeOffset());
        }).ToList();
        Assert.Equal(
            [
                (1, "Open", (string?)null, "DISPUTE_OPENED", "Fraud", "4000.00", Deadline),
                (2, "UnderReview", "Open", "EVIDENCE_SUBMITTED", "Fraud", "4000.00", Deadline),
                (3, "Won", "UnderReview", "NETWORK_RULED_FOR_MERCHANT", "Fraud", "4000.00", Deadline),
            ],
            steps);
    }

    [Fact]
    public void TheMerchantIsToldWhyADisputeWasLost()
    {
        foreach (var (dispute, cause) in new[]
                 {
                     (Accepted(), "DISPUTE_ACCEPTED"),
                     (Expired(), "DEADLINE_PASSED"),
                     (LostAfterAnswering(), "NETWORK_RULED_AGAINST_MERCHANT"),
                     (RuledAgainstWithoutAnAnswer(), "NETWORK_RULED_AGAINST_MERCHANT"),
                 })
        {
            var last = CardDisputeNotifications.ForNewEvents(dispute, storedEvents: dispute.Events.Count - 1).Single();

            using var payload = JsonDocument.Parse(last.Payload);
            var data = payload.RootElement.GetProperty("data");
            Assert.Equal(("Lost", cause), (data.GetProperty("status").GetString(), data.GetProperty("cause").GetString()));
        }
    }

    [Fact]
    public void TheCausesOfEachStep_AreTheseNames()
    {
        Assert.Equal(
            [
                "DISPUTE_OPENED", "EVIDENCE_SUBMITTED", "DISPUTE_ACCEPTED", "DEADLINE_PASSED", "NETWORK_RULED_FOR_MERCHANT", "NETWORK_RULED_AGAINST_MERCHANT",
            ],
            [
                CardDisputeCauses.Opened, CardDisputeCauses.EvidenceSubmitted, CardDisputeCauses.Accepted, CardDisputeCauses.DeadlinePassed,
                CardDisputeCauses.RuledForMerchant, CardDisputeCauses.RuledAgainstMerchant,
            ]);
    }

    // ---- helpers ----

    private static void AssertUntouched(CardDispute dispute)
    {
        Assert.Equal(CardDisputeStatus.Open, dispute.Status);
        Assert.Null(dispute.Evidence);
        Assert.Null(dispute.DecidedAt);
        Assert.Equal(Now, dispute.UpdatedAt);
        Assert.Single(dispute.Events);
    }

    private static PaymentAttempt Captured()
    {
        var payment = PaymentAttempt.Start(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "client-a",
            new Money(10_000m, Fixtures.Inr),
            new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", "IN"),
            Fixtures.Start,
            TimeSpan.FromMinutes(10));
        payment.Authorize(Reference, Fixtures.Start.AddSeconds(1));
        payment.Capture(PaymentIdentifiers.Payment(payment.AttemptId), Fixtures.Start.AddSeconds(2));
        return payment;
    }

    private static CardDispute Open(decimal amount = 1_000m) =>
        CardDispute.Open(
            Guid.NewGuid(),
            Captured(),
            new CardDisputeNotice(CaseId, Reference, new Money(amount, Fixtures.Inr), CardDisputeReason.Fraud, OpenedAt, Deadline),
            Now);

    private static CardDispute Answered(decimal amount = 1_000m)
    {
        var dispute = Open(amount);
        dispute.Answer("Delivered on 12 Dec.", Later);
        return dispute;
    }

    private static CardDispute Won(decimal amount = 1_000m)
    {
        var dispute = Answered(amount);
        dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Won, Later.AddDays(2)), Later.AddDays(2).AddSeconds(3));
        return dispute;
    }

    private static CardDispute LostAfterAnswering()
    {
        var dispute = Answered();
        dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Lost, Later.AddDays(2)), Later.AddDays(2).AddSeconds(3));
        return dispute;
    }

    private static CardDispute RuledAgainstWithoutAnAnswer()
    {
        var dispute = Open();
        dispute.Rule(new CardDisputeRuling(CaseId, CardDisputeOutcome.Lost, Later.AddDays(2)), Later.AddDays(2).AddSeconds(3));
        return dispute;
    }

    private static CardDispute Accepted()
    {
        var dispute = Open();
        dispute.Accept(Later);
        return dispute;
    }

    private static CardDispute Expired()
    {
        var dispute = Open();
        dispute.Expire(Deadline);
        return dispute;
    }

    private static CardDispute Restore(CardDisputeStatus status, CardDisputeEvidence? evidence, DateTimeOffset? decidedAt, IEnumerable<CardDisputeEvent> events) =>
        CardDispute.Restore(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "client-a", CaseId, new Money(1_000m, Fixtures.Inr), CardDisputeReason.Fraud, status, OpenedAt, Deadline, Now,
            Now, evidence, decidedAt, 1, events);

    private static string Refused(Action action) => Assert.Throws<GatewayRuleException>(action).Code;
}
