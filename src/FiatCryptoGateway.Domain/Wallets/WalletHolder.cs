namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>What someone with a wallet signs in with.</summary>
/// <param name="WalletId">Their wallet.</param>
/// <param name="Address">Their e-mail address (<see cref="MailAddresses"/>). A code sent to it is the second thing they sign in with.</param>
/// <param name="PasswordHash">Never the password itself.</param>
/// <param name="SignOuts">How often everybody who was signed in to the wallet has been signed out at once.</param>
public sealed record WalletSignIn(Guid WalletId, string Address, string PasswordHash, int SignOuts);

/// <summary>What decides whether the money in someone's wallet may move.</summary>
/// <param name="ApprovedUntil">The last day of the visa staff approved; null when there is none.</param>
/// <param name="FrozenByHolderAt">When the person froze the wallet; null when they did not.</param>
/// <param name="FrozenByStaffAt">When staff froze it; null when they did not.</param>
/// <param name="MoneyMayGoBack">
/// Whether, as far as the person's papers go, what is left may go back to the cards it came from. It may once staff have approved papers of
/// theirs, also after the visa has ended; it may not while that approval is taken back, nor when the last papers say that nobody may deal
/// with this person.
/// </param>
public sealed record WalletStanding(
    DateOnly? ApprovedUntil, DateTimeOffset? FrozenByHolderAt, DateTimeOffset? FrozenByStaffAt, bool MoneyMayGoBack)
{
    public bool IsFrozen => FrozenByHolderAt is not null || FrozenByStaffAt is not null;

    /// <summary>Why money can be neither added nor spent at this moment; null when it can.</summary>
    public GatewayRuleException? WhyMoneyStands(DateTimeOffset now) =>
        IsFrozen ? new GatewayRuleException("WALLET_FROZEN", "The wallet is frozen, so no money can be added or spent.")
        : ApprovedUntil is not { } until
            ? new GatewayRuleException("PAPERS_NOT_APPROVED", "Money can be added and spent once your passport and visa have been checked.")
        : DaysInIndia.Of(now) > until ? new GatewayRuleException("VISA_OVER", "Your visa has ended, so no money can be added or spent.")
        : null;

    /// <summary>Why nothing can go back to the cards it came from; null when it can.</summary>
    public GatewayRuleException? WhyNothingGoesBack() =>
        IsFrozen ? new GatewayRuleException("WALLET_FROZEN", "The wallet is frozen, so no money can go back to your card.")
        : MoneyMayGoBack ? null
        : new GatewayRuleException("PAPERS_NOT_APPROVED", "Your passport and visa are not approved, so no money can go back to your card.");

    /// <summary>Why no movement of this kind can be made at this moment; null when one can.</summary>
    public GatewayRuleException? WhyNot(WalletMovementKind kind, DateTimeOffset now) =>
        kind == WalletMovementKind.SentBack ? WhyNothingGoesBack() : WhyMoneyStands(now);
}

public enum WalletHolderActionKind
{
    SignedUp,

    /// <summary>The person sent a passport and a visa for staff to look at.</summary>
    PapersSent,

    /// <summary>The person sent papers that were refused at once, so nothing about them was kept, nor why.</summary>
    PapersNotAccepted,

    PapersApproved,
    PapersRejected,
    ApprovalRevoked,
    Frozen,
    FreezeLifted,
}

/// <summary>
/// One entry in the history of someone with a wallet. The history stays when what is known about the person has to go, so there is no name,
/// address or number in it.
/// </summary>
/// <param name="Sequence">1, 2, 3 and so on.</param>
/// <param name="Kind">What was done.</param>
/// <param name="Reviewer">Who of the staff did it; null when the person did it themselves.</param>
/// <param name="Reason">Why. Staff always say; the person never has to.</param>
/// <param name="CheckId">The papers it was about, if it was about any that were kept.</param>
/// <param name="OccurredAt">When.</param>
public sealed record WalletHolderAction(
    int Sequence, WalletHolderActionKind Kind, string? Reviewer, string? Reason, Guid? CheckId, DateTimeOffset OccurredAt);

/// <summary>
/// Someone with a wallet. Each person has one wallet and each wallet one person, so both have the same identifier. What is known about the
/// person is kept apart from the wallet and its movements: it has to go one day, and they have to stay.
/// <para>
/// They sign up with an e-mail address and a password, and then send the numbers of their passport and visa. A verification company says who
/// that is; staff see both papers and approve them. Money moves from then until the visa ends, except while the wallet is frozen. The person
/// can freeze it, because their phone is gone or somebody knows their password, and so can staff, for a reason. Whoever froze it lifts it.
/// </para>
/// </summary>
public sealed class WalletHolder
{
    public const int MaxReasonLength = 2_000;

    /// <summary>
    /// How often someone can send papers in 24 hours: enough to put a typing mistake right, too few to find out which numbers belong
    /// together. Each time the verification company is asked costs money too.
    /// </summary>
    public const int MaxPapersInADay = 5;

    private readonly List<PersonCheck> _papers;
    private readonly List<WalletHolderAction> _history;

    private WalletHolder(
        WalletSignIn signIn,
        DateTimeOffset signedUpAt,
        DateTimeOffset? frozenByHolderAt,
        DateTimeOffset? frozenByStaffAt,
        IEnumerable<PersonCheck> papers,
        IEnumerable<WalletHolderAction> history,
        int version)
    {
        SignIn = signIn;
        SignedUpAt = signedUpAt;
        FrozenByHolderAt = frozenByHolderAt;
        FrozenByStaffAt = frozenByStaffAt;
        _papers = [.. papers];
        _history = [.. history.OrderBy(action => action.Sequence)];
        Version = version;
    }

    public Guid WalletId => SignIn.WalletId;

    public WalletSignIn SignIn { get; private set; }

    /// <summary>When they proved that the address is theirs.</summary>
    public DateTimeOffset SignedUpAt { get; }

    public DateTimeOffset? FrozenByHolderAt { get; private set; }

    public DateTimeOffset? FrozenByStaffAt { get; private set; }

    /// <summary>All the papers they sent that staff had to look at, oldest first.</summary>
    public IReadOnlyList<PersonCheck> Papers => _papers.AsReadOnly();

    /// <summary>The papers that count: the ones they sent last. Null when they have sent none.</summary>
    public PersonCheck? LatestPapers => _papers.LastOrDefault();

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<WalletHolderAction> History => _history.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change; 0 until it is first kept.</summary>
    public int Version { get; internal set; }

    public WalletStanding Standing => new(
        LatestPapers is { Status: PersonCheckStatus.Approved } approved ? approved.VisaUntil : null,
        FrozenByHolderAt,
        FrozenByStaffAt,
        LatestPapers is { CanBeApproved: true } && _papers.FindLast(papers => papers.WasApproved) is { Status: not PersonCheckStatus.Revoked });

    /// <summary>Somebody who has just signed up. Nothing is known about them but their address.</summary>
    public static WalletHolder SignUp(Guid walletId, string address, string passwordHash, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        var holder = new WalletHolder(new WalletSignIn(walletId, address, passwordHash, SignOuts: 0), now, null, null, [], [], version: 0);
        holder.Record(WalletHolderActionKind.SignedUp, checkId: null, now);
        return holder;
    }

    /// <summary>
    /// Refuses when they cannot send papers now, so that the verification company is not asked for nothing: while staff are looking at the ones
    /// they sent, while they have a visa that is approved and has not ended, and when they have tried too often.
    /// </summary>
    public void EnsureCanSendPapers(DateTimeOffset now)
    {
        switch (LatestPapers)
        {
            case { Status: PersonCheckStatus.UnderReview }:
                throw new GatewayRuleException(
                    "PAPERS_UNDER_REVIEW", "We have your passport and visa numbers already. You can send others if these are not accepted.");
            case { Status: PersonCheckStatus.Approved } approved when !approved.IsOverAt(now):
                throw new GatewayRuleException("PAPERS_ALREADY_APPROVED", "Your passport and visa have been checked already.");
        }

        var tries = _history.Count(action =>
            action.Kind is WalletHolderActionKind.PapersSent or WalletHolderActionKind.PapersNotAccepted &&
            now - action.OccurredAt < TimeSpan.FromDays(1));
        if (tries >= MaxPapersInADay)
        {
            throw new GatewayRuleException(
                "TOO_MANY_PAPERS", $"A passport and visa can be sent at most {MaxPapersInADay} times in 24 hours. Try again later.");
        }
    }

    /// <summary>
    /// They send a passport and a visa, which the verification company has looked at. Staff decide, always: only a person who sees the papers
    /// and whoever holds them knows that they belong together. Papers whose visa has ended make way for these.
    /// </summary>
    public PersonCheck SendPapers(Guid checkId, PapersNumber passport, PapersNumber visa, PersonReport report, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(report);
        EnsureCanSendPapers(now);
        if (report.WhyRefused(now) is { } refusal)
        {
            throw refusal;
        }

        var sent = PersonCheck.Of(checkId, passport, visa, report, now);
        if (LatestPapers is { Status: PersonCheckStatus.Approved } ended)
        {
            _papers[^1] = ended with { Status = PersonCheckStatus.Replaced, Since = now };
        }

        _papers.Add(sent);
        Record(WalletHolderActionKind.PapersSent, checkId, now);
        return sent;
    }

    /// <summary>Notes that they sent papers which were refused at once. It counts as a try. Nothing else is kept, not even why.</summary>
    public void NotePapersNotAccepted(DateTimeOffset now)
    {
        EnsureCanSendPapers(now);
        Record(WalletHolderActionKind.PapersNotAccepted, checkId: null, now);
    }

    /// <summary>
    /// Staff have seen the passport and the visa, and they are this person's. The wallet stays with the first person it is approved for.
    /// Whether that person has another wallet only the store knows.
    /// </summary>
    public void ApprovePapers(Guid checkId, string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureSaidWhy(reviewer, reason);
        var waiting = PapersUnderReview(checkId);
        if (!waiting.CanBeApproved)
        {
            throw new GatewayRuleException(
                "PERSON_BLOCKED", "Somebody on a sanctions list, or with a passport that was reported lost, cannot be approved.");
        }

        if (waiting.IsOverAt(now))
        {
            throw new GatewayRuleException("VISA_OVER", "The visa has ended, so these papers can only be refused. The person can send newer ones.");
        }

        if (_papers.Find(earlier => earlier.WasApproved) is { } known && !waiting.IsOfTheSamePersonAs(known))
        {
            throw new GatewayRuleException(
                "ANOTHER_PERSON", "This wallet was approved for somebody else before, and stays theirs. This person needs a wallet of their own.");
        }

        Decide(waiting, PersonCheckStatus.Approved, WalletHolderActionKind.PapersApproved, reviewer, reason!, now);
    }

    /// <summary>Staff refuse the papers that are waiting. The person can send papers again.</summary>
    public void RejectPapers(Guid checkId, string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureSaidWhy(reviewer, reason);
        Decide(PapersUnderReview(checkId), PersonCheckStatus.Rejected, WalletHolderActionKind.PapersRejected, reviewer, reason!, now);
    }

    /// <summary>Staff take an approval back, for example because of something learned since. No money moves any more; the person can send papers again.</summary>
    public void RevokeApproval(Guid checkId, string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureSaidWhy(reviewer, reason);
        if (LatestPapers is not { Status: PersonCheckStatus.Approved } approved || approved.CheckId != checkId)
        {
            throw new GatewayRuleException("PAPERS_NOT_APPROVED", "Those papers are not approved, so there is no approval to take back. Load the person again.");
        }

        Decide(approved, PersonCheckStatus.Revoked, WalletHolderActionKind.ApprovalRevoked, reviewer, reason!, now);
    }

    /// <summary>
    /// The person freezes their wallet: no money moves, and whoever is signed in is signed out. That goes for a wallet they froze before, too:
    /// somebody may have signed in since.
    /// </summary>
    public void Freeze(DateTimeOffset now)
    {
        SignEverybodyOut();
        if (FrozenByHolderAt is null)
        {
            FrozenByHolderAt = now;
            Record(WalletHolderActionKind.Frozen, checkId: null, now);
        }
    }

    /// <summary>The person lifts the freeze that was theirs. One that staff made stays. Nothing happens when there is none.</summary>
    public void LiftFreeze(DateTimeOffset now)
    {
        if (FrozenByHolderAt is not null)
        {
            FrozenByHolderAt = null;
            Record(WalletHolderActionKind.FreezeLifted, checkId: null, now);
        }
    }

    /// <summary>Staff freeze the wallet. Whoever is signed in is signed out; they can sign in again and see that it is frozen.</summary>
    public void FreezeByStaff(string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureSaidWhy(reviewer, reason);
        if (FrozenByStaffAt is not null)
        {
            throw new GatewayRuleException("WALLET_ALREADY_FROZEN", "Staff have frozen this wallet already.");
        }

        SignEverybodyOut();
        FrozenByStaffAt = now;
        Record(WalletHolderActionKind.Frozen, checkId: null, now, reviewer, reason);
    }

    /// <summary>Staff lift the freeze that was theirs. One that the person made stays: only they know whether the danger is over.</summary>
    public void LiftFreezeByStaff(string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureSaidWhy(reviewer, reason);
        if (FrozenByStaffAt is null)
        {
            throw new GatewayRuleException(
                "WALLET_NOT_FROZEN", "Staff have not frozen this wallet. What the person froze themselves only they can lift.");
        }

        FrozenByStaffAt = null;
        Record(WalletHolderActionKind.FreezeLifted, checkId: null, now, reviewer, reason);
    }

    /// <summary>An independent copy, for stores that keep people in memory.</summary>
    public WalletHolder Copy() => new(SignIn, SignedUpAt, FrozenByHolderAt, FrozenByStaffAt, _papers, _history, Version);

    internal static WalletHolder Restore(
        WalletSignIn signIn,
        DateTimeOffset signedUpAt,
        DateTimeOffset? frozenByHolderAt,
        DateTimeOffset? frozenByStaffAt,
        IEnumerable<PersonCheck> papers,
        IEnumerable<WalletHolderAction> history,
        int version) =>
        new(signIn, signedUpAt, frozenByHolderAt, frozenByStaffAt, papers, history, version);

    private static void EnsureSaidWhy(string reviewer, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength)
        {
            throw new GatewayRuleException(
                "REASON_REQUIRED",
                $"Say why (at most {MaxReasonLength} characters). It is kept for ever, so write no name, address or number of the person in it.");
        }
    }

    /// <summary>The papers that are waiting for a decision, if they are the ones staff decided on: the person may have sent others since.</summary>
    private PersonCheck PapersUnderReview(Guid checkId) =>
        LatestPapers is { Status: PersonCheckStatus.UnderReview } waiting && waiting.CheckId == checkId
            ? waiting
            : throw new GatewayRuleException("PAPERS_NOT_UNDER_REVIEW", "Those papers are not waiting for a decision. Load the person again.");

    private void Decide(PersonCheck papers, PersonCheckStatus status, WalletHolderActionKind kind, string reviewer, string reason, DateTimeOffset now)
    {
        _papers[^1] = papers with { Status = status, Since = now };
        Record(kind, papers.CheckId, now, reviewer, reason);
    }

    private void SignEverybodyOut() => SignIn = SignIn with { SignOuts = SignIn.SignOuts + 1 };

    /// <summary>With a <paramref name="reviewer"/> it was staff, who say why; without one it was the person.</summary>
    private void Record(WalletHolderActionKind kind, Guid? checkId, DateTimeOffset now, string? reviewer = null, string? reason = null) =>
        _history.Add(new WalletHolderAction(_history.Count + 1, kind, reviewer, reason, checkId, now));
}
