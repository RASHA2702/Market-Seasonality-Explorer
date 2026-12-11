using System.Globalization;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Domain.Payments;

/// <summary>
/// Where a card dispute stands. A dispute is open until the merchant answers it, accepts it or the deadline passes, and under
/// review until the card network rules. Won and lost are the end.
/// </summary>
public enum CardDisputeStatus
{
    /// <summary>
    /// The customer's bank has disputed the payment and the card network has taken the disputed amount back from the
    /// processor. The merchant may answer until the network's deadline.
    /// </summary>
    Open,

    /// <summary>The merchant answered with its evidence, and the card network is deciding.</summary>
    UnderReview,

    /// <summary>The network ruled for the merchant and gave the disputed amount back to the processor. The merchant no longer owes it.</summary>
    Won,

    /// <summary>
    /// The merchant accepted the dispute, did not answer in time, or the network ruled against it. The customer keeps the money,
    /// and the merchant keeps owing it to the gateway.
    /// </summary>
    Lost,
}

/// <summary>How the card network rules on a dispute.</summary>
public enum CardDisputeOutcome
{
    /// <summary>For the merchant: the network gives the disputed amount back to the processor.</summary>
    Won,

    /// <summary>Against the merchant: the network keeps the disputed amount for the customer.</summary>
    Lost,
}

/// <summary>Why the customer's bank says a card payment should be reversed, as the card network reports it.</summary>
public enum CardDisputeReason
{
    /// <summary>The cardholder says they did not make the payment.</summary>
    Fraud,

    /// <summary>The customer says they did not get what they paid for.</summary>
    NotReceived,

    /// <summary>The customer says what they got is not what was described.</summary>
    NotAsDescribed,

    /// <summary>The customer says they were charged more than once.</summary>
    Duplicate,

    /// <summary>The customer says a refund they were promised never came.</summary>
    CreditNotProcessed,

    /// <summary>Any other reason the network gives.</summary>
    Other,
}

public sealed record CardDisputeEvent(int Sequence, CardDisputeStatus? From, CardDisputeStatus To, DateTimeOffset OccurredAt, string Reason);

/// <summary>Why a dispute moved to its next status: the reason each step of its history gives.</summary>
public static class CardDisputeCauses
{
    public const string Opened = "DISPUTE_OPENED";
    public const string EvidenceSubmitted = "EVIDENCE_SUBMITTED";
    public const string Accepted = "DISPUTE_ACCEPTED";
    public const string DeadlinePassed = "DEADLINE_PASSED";
    public const string RuledForMerchant = "NETWORK_RULED_FOR_MERCHANT";
    public const string RuledAgainstMerchant = "NETWORK_RULED_AGAINST_MERCHANT";
}

/// <summary>The merchant's answer to a dispute: its own words, as plain text, and when it gave them.</summary>
public sealed record CardDisputeEvidence(string Text, DateTimeOffset SubmittedAt);

/// <summary>
/// What the card network says when it rules on a dispute: its case identifier, the outcome, and when it ruled (by its clock),
/// which is when a won dispute's money went back to the processor.
/// </summary>
public sealed record CardDisputeRuling(string NetworkCaseId, CardDisputeOutcome Outcome, DateTimeOffset DecidedAt);

/// <summary>
/// What the card network says when a customer's bank disputes a payment: its own case identifier, its reference for the
/// payment (the one it gave when the payment was approved), how much it took back and why, when it did (by its clock), and
/// the time by which the merchant may answer.
/// </summary>
public sealed record CardDisputeNotice(
    string NetworkCaseId,
    string RailReference,
    Money Amount,
    CardDisputeReason Reason,
    DateTimeOffset OpenedAt,
    DateTimeOffset RespondBy);

/// <summary>The checks a card network's dispute must pass before the gateway records it.</summary>
public static class CardDisputeRules
{
    /// <summary>
    /// A dispute is recorded here for a card payment the gateway's processor took and kept, of an order the merchant was paid
    /// for, in the payment's currency, and for more than zero and no more than was taken.
    /// </summary>
    public static void EnsureDisputable(PaymentAttempt payment, OrderStatus orderStatus, CardDisputeNotice notice)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(notice);
        if (payment.Method != PaymentMethod.Card || payment.Status != PaymentAttemptStatus.Captured)
        {
            throw new GatewayRuleException("DISPUTE_NOT_SUPPORTED", "Only a card payment the gateway's processor took and kept is disputed here.");
        }

        if (orderStatus != OrderStatus.Completed)
        {
            throw new GatewayRuleException("DISPUTE_NOT_SUPPORTED", "A dispute is handled here only for an order the merchant has been paid for.");
        }

        if (notice.Amount.Asset.Id != payment.Amount.Asset.Id)
        {
            throw new GatewayRuleException("DISPUTE_CURRENCY_MISMATCH", $"A dispute is in the currency the customer paid in ({payment.Amount.Asset.Id}).");
        }

        if (!notice.Amount.IsPositive || notice.Amount.Amount > payment.Amount.Amount)
        {
            throw new GatewayRuleException(
                "DISPUTE_EXCEEDS_PAYMENT", $"A dispute is for more than zero and at most the {payment.Amount} that was taken.");
        }
    }
}

/// <summary>
/// A customer's bank disputing a card payment through the card network (a chargeback). The network takes the disputed amount
/// back from the processor when the dispute opens, and from then on the merchant, who was already paid for the order, owes it
/// to the gateway; the merchant gets it back if it wins the dispute. The merchant may answer once, with evidence, before the
/// network's deadline, or accept the dispute; a dispute not answered in time is lost. The network rules only on a dispute the
/// merchant answered, except that it may rule against the merchant at any time. A payment is disputed once. Every step is kept
/// in an append-only history.
/// </summary>
public sealed partial class CardDispute
{
    public const int MaxEvidenceLength = 5000;

    private readonly List<CardDisputeEvent> _events = [];

    private CardDispute(
        Guid disputeId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        string networkCaseId,
        Money amount,
        CardDisputeReason reason,
        CardDisputeStatus status,
        DateTimeOffset openedAt,
        DateTimeOffset respondBy,
        DateTimeOffset createdAt)
    {
        DisputeId = disputeId;
        OrderId = orderId;
        AttemptId = attemptId;
        ClientId = clientId;
        NetworkCaseId = networkCaseId;
        Amount = amount;
        Reason = reason;
        Status = status;
        OpenedAt = openedAt;
        RespondBy = respondBy;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid DisputeId { get; }

    public Guid OrderId { get; }

    /// <summary>The captured card payment the customer's bank disputed.</summary>
    public Guid AttemptId { get; }

    public string ClientId { get; }

    /// <summary>The card network's identifier for the dispute: what the ledger refers to and the daily report lists.</summary>
    public string NetworkCaseId { get; }

    /// <summary>What the network took back for the customer.</summary>
    public Money Amount { get; }

    public CardDisputeReason Reason { get; }

    public CardDisputeStatus Status { get; private set; }

    /// <summary>When the network opened the dispute and took the money, by its clock.</summary>
    public DateTimeOffset OpenedAt { get; }

    /// <summary>The network's deadline for the merchant's answer.</summary>
    public DateTimeOffset RespondBy { get; }

    /// <summary>When the gateway recorded the dispute.</summary>
    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The merchant's answer. Null until it answers.</summary>
    public CardDisputeEvidence? Evidence { get; private set; }

    /// <summary>When the network ruled, by its clock. Null until it rules (a dispute lost by acceptance or by the deadline has none).</summary>
    public DateTimeOffset? DecidedAt { get; private set; }

    public IReadOnlyList<CardDisputeEvent> Events => _events.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change.</summary>
    public int Version { get; internal set; }

    /// <summary>Records the network's <paramref name="notice"/> about <paramref name="payment"/> as an open dispute.</summary>
    public static CardDispute Open(Guid disputeId, PaymentAttempt payment, CardDisputeNotice notice, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(notice);
        if (disputeId == Guid.Empty)
        {
            throw new ArgumentException("A dispute needs its own identifier.", nameof(disputeId));
        }

        if (!string.Equals(notice.RailReference, payment.RailReference, StringComparison.Ordinal))
        {
            throw new ArgumentException("The network's notice is about another payment.", nameof(notice));
        }

        if (!NetworkCaseIdPattern().IsMatch(notice.NetworkCaseId))
        {
            throw new ArgumentException("A network case identifier is 1 to 64 letters, digits, hyphens or underscores.", nameof(notice));
        }

        if (notice.RespondBy <= notice.OpenedAt)
        {
            throw new ArgumentException("The network's deadline for an answer comes after the dispute opened.", nameof(notice));
        }

        var dispute = new CardDispute(
            disputeId,
            payment.OrderId,
            payment.AttemptId,
            payment.ClientId,
            notice.NetworkCaseId,
            notice.Amount,
            notice.Reason,
            CardDisputeStatus.Open,
            notice.OpenedAt,
            notice.RespondBy,
            now);
        dispute._events.Add(new CardDisputeEvent(1, null, CardDisputeStatus.Open, now, CardDisputeCauses.Opened));
        return dispute;
    }

    /// <summary>
    /// The merchant answers the dispute with <paramref name="evidence"/>, in its own words. The answer is final, and the card
    /// network decides on it. It must come before the network's deadline.
    /// </summary>
    public void Answer(string? evidence, DateTimeOffset now)
    {
        var text = CheckEvidence(evidence);
        if (Evidence is not null)
        {
            throw new GatewayRuleException("DISPUTE_ALREADY_ANSWERED", "This dispute was already answered, and an answer cannot be changed.");
        }

        EnsureCanBeAnswered(now);
        Evidence = new CardDisputeEvidence(text, now);
        Move(CardDisputeStatus.UnderReview, CardDisputeCauses.EvidenceSubmitted, now);
    }

    /// <summary>Whether this dispute was already answered with exactly this evidence: the same answer sent again.</summary>
    public bool WasAnsweredWith(string? evidence) =>
        Evidence is { } given && string.Equals(given.Text, CheckEvidence(evidence), StringComparison.Ordinal);

    /// <summary>Whether the merchant already accepted this dispute: the same acceptance sent again.</summary>
    public bool WasAccepted => _events.Any(entry => entry.Reason == CardDisputeCauses.Accepted);

    /// <summary>The merchant does not contest the dispute: it is lost at once, and the merchant keeps owing the amount.</summary>
    public void Accept(DateTimeOffset now)
    {
        EnsureCanBeAnswered(now);
        Move(CardDisputeStatus.Lost, CardDisputeCauses.Accepted, now);
    }

    /// <summary>The network's deadline passed with no answer, so the dispute is lost.</summary>
    public void Expire(DateTimeOffset now)
    {
        if (Status != CardDisputeStatus.Open || now < RespondBy)
        {
            throw new InvalidOperationException($"Dispute {DisputeId} is {Status}, with its deadline at {RespondBy:O}; only an open dispute past its deadline expires.");
        }

        Move(CardDisputeStatus.Lost, CardDisputeCauses.DeadlinePassed, now);
    }

    /// <summary>
    /// The card network rules. For the merchant, it rules only on a dispute the merchant answered. Against the merchant, it
    /// may rule on any dispute still going. A dispute already won or lost is not ruled on again.
    /// </summary>
    public void Rule(CardDisputeRuling ruling, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(ruling);
        if (!string.Equals(ruling.NetworkCaseId, NetworkCaseId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The network's ruling is about another dispute.", nameof(ruling));
        }

        if (ruling.DecidedAt < OpenedAt)
        {
            throw new ArgumentException("The network rules after the dispute opened.", nameof(ruling));
        }

        if (Status is CardDisputeStatus.Won or CardDisputeStatus.Lost)
        {
            throw new GatewayRuleException("DISPUTE_ALREADY_DECIDED", $"This dispute is already {Status}, and the network does not rule on it again.");
        }

        if (ruling.Outcome == CardDisputeOutcome.Won)
        {
            if (Status != CardDisputeStatus.UnderReview)
            {
                throw new GatewayRuleException("DISPUTE_NOT_ANSWERED", "The network rules for a merchant only on a dispute the merchant has answered.");
            }

            Move(CardDisputeStatus.Won, CardDisputeCauses.RuledForMerchant, now);
        }
        else
        {
            Move(CardDisputeStatus.Lost, CardDisputeCauses.RuledAgainstMerchant, now);
        }

        DecidedAt = ruling.DecidedAt;
    }

    /// <summary>Whether the dispute has already ended the way <paramref name="outcome"/> says: a ruling the network sent again.</summary>
    public bool HasEndedAs(CardDisputeOutcome outcome) =>
        Status == (outcome == CardDisputeOutcome.Won ? CardDisputeStatus.Won : CardDisputeStatus.Lost);

    /// <summary>An independent copy, for stores that keep disputes in memory.</summary>
    public CardDispute Copy() => Restore(
        DisputeId, OrderId, AttemptId, ClientId, NetworkCaseId, Amount, Reason, Status, OpenedAt, RespondBy, CreatedAt, UpdatedAt, Evidence, DecidedAt, Version, _events);

    internal static CardDispute Restore(
        Guid disputeId,
        Guid orderId,
        Guid attemptId,
        string clientId,
        string networkCaseId,
        Money amount,
        CardDisputeReason reason,
        CardDisputeStatus status,
        DateTimeOffset openedAt,
        DateTimeOffset respondBy,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        CardDisputeEvidence? evidence,
        DateTimeOffset? decidedAt,
        int version,
        IEnumerable<CardDisputeEvent> events)
    {
        var dispute = new CardDispute(disputeId, orderId, attemptId, clientId, networkCaseId, amount, reason, status, openedAt, respondBy, createdAt)
        {
            UpdatedAt = updatedAt,
            Evidence = evidence,
            DecidedAt = decidedAt,
            Version = version,
        };
        var history = events.OrderBy(entry => entry.Sequence).ToList();

        // The status, the answer, the ruling and the history are saved together, so they always agree; a record where they do
        // not is refused.
        var answered = history.Any(entry => entry.To == CardDisputeStatus.UnderReview);
        var ruled = history.Any(entry => entry.Reason is CardDisputeCauses.RuledForMerchant or CardDisputeCauses.RuledAgainstMerchant);
        if (history.Count == 0 || history[^1].To != status || answered != (evidence is not null) || ruled != (decidedAt is not null))
        {
            throw new InvalidOperationException($"Dispute {disputeId} is {status} but its history, answer or ruling does not agree.");
        }

        dispute._events.AddRange(history);
        return dispute;
    }

    /// <summary>
    /// The merchant's answer is its own words, kept as evidence: plain text (line breaks and tabs allowed), at most
    /// <see cref="MaxEvidenceLength"/> characters once trimmed, and never a card number, as the database refuses too.
    /// </summary>
    private static string CheckEvidence(string? evidence)
    {
        var trimmed = evidence?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxEvidenceLength)
        {
            throw new GatewayRuleException(
                "EVIDENCE_REQUIRED", $"Answer a dispute with evidence in your own words (at most {MaxEvidenceLength} characters).");
        }

        if (!MerchantText.IsPlainWithoutCardNumber(trimmed))
        {
            throw new GatewayRuleException("INVALID_EVIDENCE", "Evidence is plain text and must not contain a card number.");
        }

        return trimmed;
    }

    /// <summary>A dispute is answered or accepted while it is open and before the network's deadline.</summary>
    private void EnsureCanBeAnswered(DateTimeOffset now)
    {
        if (Status != CardDisputeStatus.Open)
        {
            throw new GatewayRuleException("DISPUTE_NOT_OPEN", $"This dispute is {Status}: only an open dispute can be answered or accepted.");
        }

        if (now >= RespondBy)
        {
            throw new GatewayRuleException(
                "DISPUTE_DEADLINE_PASSED",
                $"The deadline for answering this dispute was {RespondBy.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)}; a dispute not answered in time is lost.");
        }
    }

    private void Move(CardDisputeStatus to, string cause, DateTimeOffset now)
    {
        _events.Add(new CardDisputeEvent(_events.Count + 1, Status, to, now, cause));
        Status = to;
        UpdatedAt = now;
    }

    // \z, not $: a case identifier with a line break after it is not one.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NetworkCaseIdPattern();
}
