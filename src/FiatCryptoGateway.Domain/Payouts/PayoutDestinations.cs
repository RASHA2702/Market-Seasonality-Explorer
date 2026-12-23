namespace FiatCryptoGateway.Domain.Payouts;

/// <summary>What a merchant's rupees are paid into. Each kind takes some payout networks: UPI an address, the rest an account.</summary>
public enum PayoutDestinationKind
{
    BankAccount,
    UpiAddress,
}

/// <summary>How the name a bank holds on an account, or a business is registered under, compares with the merchant's own name.</summary>
public enum NameMatch
{
    /// <summary>The same words, in any order, ignoring "Private Limited" and the like and initials written out.</summary>
    Matched,

    /// <summary>Some of the words match, or one name has more words than the other.</summary>
    Similar,

    /// <summary>Little or nothing in common: the account or the business may be someone else's.</summary>
    Different,
}

/// <summary>What the partner's own screening of the account's holder found.</summary>
public enum DestinationRisk
{
    Low,
    High,

    /// <summary>On a sanctions or block list. Such a destination can never be approved.</summary>
    Blocked,
}

public enum PayoutDestinationStatus
{
    /// <summary>Verified clean, or approved by a reviewer. Usable from <see cref="PayoutDestination.UsableFrom"/> until replaced.</summary>
    Approved,

    /// <summary>The name on the account is not the merchant's, or the holder looks risky; a reviewer decides.</summary>
    UnderReview,

    /// <summary>A reviewer declined it. Final.</summary>
    Rejected,

    /// <summary>Withdrawn by the merchant or a reviewer. Final.</summary>
    Disabled,
}

public enum PayoutDestinationActionKind
{
    Registered,
    Approved,
    Rejected,
    Disabled,
}

/// <summary>One entry in a destination's history: who did what, when and why.</summary>
public sealed record PayoutDestinationAction(int Sequence, PayoutDestinationActionKind Kind, string Actor, string? Reason, DateTimeOffset OccurredAt);

/// <summary>
/// What the payout partner found when it checked a bank account or UPI address. The partner holds the details; the gateway keeps
/// only <see cref="Reference"/> (the partner's own number for the beneficiary) and <see cref="Display"/>, a masked form that is
/// safe to show a merchant, a reviewer and a log. <see cref="HolderName"/> is the name the bank holds on the account: for
/// reviewers, never for merchants.
/// </summary>
public sealed record BeneficiaryCheck(
    string Provider,
    string Reference,
    PayoutDestinationKind Kind,
    string Display,
    string HolderName,
    DestinationRisk Risk);

/// <summary>A bank account or UPI address a merchant is paid into. Its details and its checks never change.</summary>
public sealed class PayoutDestination
{
    private readonly List<PayoutDestinationAction> _history = [];

    internal PayoutDestination(
        Guid destinationId,
        string clientId,
        PayoutDestinationKind kind,
        string provider,
        string reference,
        string display,
        string holderName,
        NameMatch nameMatch,
        DestinationRisk risk,
        string? label,
        DateTimeOffset registeredAt,
        DateTimeOffset usableFrom,
        PayoutDestinationStatus status,
        DateTimeOffset? retiredAt = null)
    {
        DestinationId = destinationId;
        ClientId = clientId;
        Kind = kind;
        Provider = provider;
        Reference = reference;
        Display = display;
        HolderName = holderName;
        NameMatch = nameMatch;
        Risk = risk;
        Label = label;
        RegisteredAt = registeredAt;
        UsableFrom = usableFrom;
        Status = status;
        RetiredAt = retiredAt;
    }

    public Guid DestinationId { get; }

    public string ClientId { get; }

    public PayoutDestinationKind Kind { get; }

    /// <summary>The payout partner that holds the details.</summary>
    public string Provider { get; }

    /// <summary>The partner's number for this beneficiary; payouts are sent to it.</summary>
    public string Reference { get; }

    /// <summary>A masked form, safe to show: for example <c>Test Bank XXXX0001</c> or <c>t***@testbank</c>.</summary>
    public string Display { get; }

    /// <summary>The name the bank holds on the account. For reviewers only.</summary>
    public string HolderName { get; }

    /// <summary>How <see cref="HolderName"/> compares with the merchant's name. For reviewers only.</summary>
    public NameMatch NameMatch { get; }

    /// <summary>The partner's screening of the holder. For reviewers only.</summary>
    public DestinationRisk Risk { get; }

    public string? Label { get; }

    public DateTimeOffset RegisteredAt { get; }

    /// <summary>When the cooling-off period ends and the destination can first be paid into (once approved).</summary>
    public DateTimeOffset UsableFrom { get; }

    /// <summary>When a newer destination of the same kind takes over, if one has been scheduled to.</summary>
    public DateTimeOffset? RetiredAt { get; internal set; }

    public PayoutDestinationStatus Status { get; internal set; }

    public IReadOnlyList<PayoutDestinationAction> History => _history.AsReadOnly();

    public bool IsUsableAt(DateTimeOffset now) =>
        Status == PayoutDestinationStatus.Approved && now >= UsableFrom && (RetiredAt is null || now < RetiredAt);

    /// <summary>Not usable yet, but may become so: under review, or approved and still cooling off.</summary>
    public bool IsPendingAt(DateTimeOffset now) =>
        Status == PayoutDestinationStatus.UnderReview || (Status == PayoutDestinationStatus.Approved && now < UsableFrom);

    internal static PayoutDestination Restore(
        Guid destinationId,
        string clientId,
        PayoutDestinationKind kind,
        string provider,
        string reference,
        string display,
        string holderName,
        NameMatch nameMatch,
        DestinationRisk risk,
        string? label,
        DateTimeOffset registeredAt,
        DateTimeOffset usableFrom,
        PayoutDestinationStatus status,
        DateTimeOffset? retiredAt,
        IEnumerable<PayoutDestinationAction> history)
    {
        var destination = new PayoutDestination(
            destinationId, clientId, kind, provider, reference, display, holderName, nameMatch, risk, label, registeredAt, usableFrom, status, retiredAt);
        destination._history.AddRange(history.OrderBy(action => action.Sequence));
        return destination;
    }

    internal PayoutDestination Copy() =>
        Restore(
            DestinationId, ClientId, Kind, Provider, Reference, Display, HolderName, NameMatch, Risk, Label, RegisteredAt, UsableFrom, Status, RetiredAt, _history);

    internal void Record(PayoutDestinationActionKind kind, string actor, string? reason, DateTimeOffset at) =>
        _history.Add(new PayoutDestinationAction(_history.Count + 1, kind, actor, reason, at));
}

/// <summary>
/// Where one merchant is paid in rupees. Each kind (a bank account, a UPI address) has at most one destination in use at a
/// time, so a payment can go by UPI when it is small and by bank transfer when it is large:
/// <list type="bullet">
/// <item>A new destination is checked with the payout partner when registered. One in the merchant's own name and clean is
/// approved at once but can be paid into only after a cooling-off period, so a merchant can spot and disable a destination it
/// did not add (for example one added with a stolen API key). One whose holder's name is not the merchant's, or that looks
/// risky, waits for a reviewer; a blocked one can never be approved.</item>
/// <item>A replacement takes over from the destination in use of that kind the moment it becomes usable. Until then the old
/// one keeps being paid into, and if the replacement is withdrawn first, the old one simply stays in use.</item>
/// <item>Only one change of each kind can be waiting at a time.</item>
/// </list>
/// </summary>
public sealed class MerchantPayouts
{
    public const int MaxLabelLength = 100;
    public const int MaxReasonLength = 2_000;
    public const int MaxDisplayLength = 100;

    private readonly List<PayoutDestination> _destinations;

    private MerchantPayouts(string clientId, IEnumerable<PayoutDestination> destinations, int version)
    {
        ClientId = clientId;
        _destinations = [.. destinations.OrderBy(destination => destination.RegisteredAt)];
        Version = version;
    }

    public string ClientId { get; }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<PayoutDestination> Destinations => _destinations.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change.</summary>
    public int Version { get; internal set; }

    public static MerchantPayouts Empty(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        return new MerchantPayouts(clientId, [], version: 0);
    }

    /// <summary>The destination of <paramref name="kind"/> that is paid into now, if any.</summary>
    public PayoutDestination? Current(PayoutDestinationKind kind, DateTimeOffset now) =>
        _destinations.LastOrDefault(destination => destination.Kind == kind && destination.IsUsableAt(now));

    public PayoutDestination? Find(Guid destinationId) => _destinations.FirstOrDefault(destination => destination.DestinationId == destinationId);

    /// <summary>
    /// The destination the payout partner knows as <paramref name="reference"/>, in any state. An account that was withdrawn and
    /// registered again is there more than once: an approved one goes before the others, then the latest.
    /// </summary>
    public PayoutDestination? FindByReference(string reference) =>
        _destinations
            .Where(destination => string.Equals(destination.Reference, reference, StringComparison.Ordinal))
            .OrderBy(destination => destination.Status == PayoutDestinationStatus.Approved)
            .LastOrDefault();

    /// <summary>
    /// Registers a destination the partner has checked. Registering one that is already in use or waiting returns it unchanged
    /// (<paramref name="created"/> is false). A destination in the merchant's own name, with a clean screening, is approved at
    /// once; any other waits for a reviewer.
    /// </summary>
    public PayoutDestination Register(
        Guid destinationId,
        BeneficiaryCheck check,
        string merchantName,
        string? label,
        string actor,
        DateTimeOffset now,
        TimeSpan coolingOff,
        out bool created)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentException.ThrowIfNullOrWhiteSpace(merchantName);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentOutOfRangeException.ThrowIfLessThan(coolingOff, TimeSpan.Zero);
        EnsureCheckIsSafeToKeep(check);
        if (label is { Length: > MaxLabelLength })
        {
            throw new GatewayRuleException("INVALID_REQUEST", $"A label can have at most {MaxLabelLength} characters.");
        }

        var existing = _destinations.LastOrDefault(destination =>
            destination.Provider == check.Provider && destination.Reference == check.Reference
            && (destination.IsPendingAt(now) || destination.IsUsableAt(now)));
        if (existing is not null)
        {
            created = false;
            return existing;
        }

        if (_destinations.Any(destination => destination.Kind == check.Kind && destination.IsPendingAt(now)))
        {
            throw new GatewayRuleException(
                "PAYOUT_DESTINATION_CHANGE_PENDING",
                "Another destination of this kind is waiting to become active; disable it before registering a different one.");
        }

        var nameMatch = NameMatcher.Compare(merchantName, check.HolderName);
        var previous = Current(check.Kind, now);
        var status = check.Risk == DestinationRisk.Low && nameMatch == NameMatch.Matched
            ? PayoutDestinationStatus.Approved
            : PayoutDestinationStatus.UnderReview;
        var destination = new PayoutDestination(
            destinationId,
            ClientId,
            check.Kind,
            check.Provider,
            check.Reference,
            check.Display,
            check.HolderName,
            nameMatch,
            check.Risk,
            label,
            now,
            now + coolingOff,
            status);
        destination.Record(PayoutDestinationActionKind.Registered, actor, null, now);
        if (status == PayoutDestinationStatus.Approved && previous is not null)
        {
            previous.RetiredAt = destination.UsableFrom;
        }

        _destinations.Add(destination);
        created = true;
        return destination;
    }

    /// <summary>A reviewer accepts a destination under review. It becomes usable when its cooling-off period ends.</summary>
    public void Approve(Guid destinationId, string reviewer, string reason, DateTimeOffset now)
    {
        var destination = UnderReview(destinationId);
        RequireReason(reason);
        if (destination.Risk == DestinationRisk.Blocked)
        {
            throw new GatewayRuleException("PAYOUT_DESTINATION_BLOCKED", "A destination whose holder is on a sanctions or block list cannot be approved.");
        }

        var previous = Current(destination.Kind, now);
        destination.Status = PayoutDestinationStatus.Approved;
        destination.Record(PayoutDestinationActionKind.Approved, reviewer, reason, now);
        if (previous is not null)
        {
            previous.RetiredAt = destination.UsableFrom > now ? destination.UsableFrom : now;
        }
    }

    public void Reject(Guid destinationId, string reviewer, string reason, DateTimeOffset now)
    {
        var destination = UnderReview(destinationId);
        RequireReason(reason);
        destination.Status = PayoutDestinationStatus.Rejected;
        destination.Record(PayoutDestinationActionKind.Rejected, reviewer, reason, now);
    }

    /// <summary>
    /// Withdraws a destination. If it had not taken over yet, the one it would have replaced stays in use; if it had, the
    /// kind has no destination until a new one becomes usable.
    /// </summary>
    public void Disable(Guid destinationId, string actor, string? reason, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var destination = Find(destinationId) ?? throw new GatewayRuleException("PAYOUT_DESTINATION_NOT_FOUND", "The destination does not exist.");
        if (destination.Status is PayoutDestinationStatus.Rejected or PayoutDestinationStatus.Disabled)
        {
            throw new GatewayRuleException("PAYOUT_DESTINATION_ALREADY_CLOSED", "The destination is already rejected or disabled.");
        }

        if (reason is { Length: > MaxReasonLength })
        {
            throw new GatewayRuleException("REASON_REQUIRED", $"A reason can have at most {MaxReasonLength} characters.");
        }

        var wasPending = destination.IsPendingAt(now);
        destination.Status = PayoutDestinationStatus.Disabled;
        destination.Record(PayoutDestinationActionKind.Disabled, actor, reason, now);
        if (wasPending)
        {
            foreach (var replaced in _destinations.Where(other => other.Kind == destination.Kind && other.RetiredAt > now))
            {
                replaced.RetiredAt = null;
            }
        }
    }

    /// <summary>An independent copy, for stores that keep settings in memory.</summary>
    public MerchantPayouts Copy() => new(ClientId, _destinations.Select(destination => destination.Copy()), Version);

    internal static MerchantPayouts Restore(string clientId, IEnumerable<PayoutDestination> destinations, int version) =>
        new(clientId, destinations, version);

    private static void RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength)
        {
            throw new GatewayRuleException("REASON_REQUIRED", $"Every review decision needs a reason (at most {MaxReasonLength} characters).");
        }
    }

    /// <summary>
    /// The text the gateway keeps and shows must never be a whole account number: a partner's mistake here would put it in
    /// webhooks, the console and logs. A masked form has no run of more than four digits.
    /// </summary>
    private static void EnsureCheckIsSafeToKeep(BeneficiaryCheck check)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(check.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(check.Reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(check.HolderName);
        if (string.IsNullOrWhiteSpace(check.Display) || check.Display.Length > MaxDisplayLength || HasLongRunOfDigits(check.Display))
        {
            throw new GatewayRuleException("INVALID_BENEFICIARY", "A destination is shown in a masked form that never contains more than four digits in a row.");
        }
    }

    private static bool HasLongRunOfDigits(string text)
    {
        var run = 0;
        foreach (var character in text)
        {
            run = char.IsAsciiDigit(character) ? run + 1 : 0;
            if (run > 4)
            {
                return true;
            }
        }

        return false;
    }

    private PayoutDestination UnderReview(Guid destinationId)
    {
        var destination = Find(destinationId) ?? throw new GatewayRuleException("PAYOUT_DESTINATION_NOT_FOUND", "The destination does not exist.");
        return destination.Status == PayoutDestinationStatus.UnderReview
            ? destination
            : throw new GatewayRuleException("PAYOUT_DESTINATION_NOT_UNDER_REVIEW", "Only a destination under review can be approved or rejected.");
    }
}
