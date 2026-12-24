using System.Globalization;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Domain.Merchants;

/// <summary>Where a merchant stands with the gateway.</summary>
public enum MerchantStatus
{
    /// <summary>Opened by staff, and not allowed to take payments yet.</summary>
    Onboarding,

    /// <summary>Allowed to take payments: its business is verified, and staff decided so.</summary>
    Active,

    /// <summary>Stopped by staff: no new business, while what it has already taken goes on as usual.</summary>
    Suspended,
}

public enum MerchantActionKind
{
    Opened,
    Activated,
    Suspended,
    Resumed,
    Renamed,
    TierChanged,
    TermsChanged,
    KeyCreated,
    KeyRevoked,
    Invited,
    SignInSet,
    SignInRemoved,
    WebhookSet,
    WebhookSecretReplaced,
    WebhookRemoved,
    ReturnUrlSet,
    ReturnUrlRemoved,
    BusinessSent,
    BusinessNotFound,
    BusinessApproved,
    BusinessRejected,
    BusinessApprovalRevoked,
}

/// <summary>
/// One entry in a merchant's history: who did what, when and why. <paramref name="Detail"/> says what it was set to, or which key
/// it was, so the history can be read without anything else.
/// </summary>
public sealed record MerchantAction(int Sequence, MerchantActionKind Kind, string Actor, string? Reason, string? Detail, DateTimeOffset OccurredAt);

/// <summary>
/// One of a merchant's API keys as the gateway keeps it: the key's SHA-256 (lowercase hex) and never the key itself, and its last four
/// characters so that people can tell two keys apart.
/// </summary>
public sealed record MerchantApiKey(
    Guid KeyId,
    string KeySha256,
    string Hint,
    string? Label,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset? LastUsedAt = null,
    DateTimeOffset? RevokedAt = null,
    string? RevokedBy = null)
{
    public bool IsActive => RevokedAt is null;
}

/// <summary>
/// The link staff made so that a merchant can set up its sign-in. The gateway keeps the SHA-256 (lowercase hex) of what makes the link
/// work and never the link. It works once, and until <paramref name="ExpiresAt"/>.
/// </summary>
public sealed record MerchantInvitation(Guid InvitationId, string TokenSha256, DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset ExpiresAt)
{
    public bool IsOpenAt(DateTimeOffset now) => now < ExpiresAt;
}

/// <summary>What a merchant signs in with, besides its ID.</summary>
/// <param name="SignInId">Tells this sign-in apart from the ones it had before.</param>
/// <param name="PasswordHash">Never the password itself.</param>
/// <param name="AuthenticatorKey">The key its authenticator app holds, encrypted: the gateway has to read it to check a code.</param>
/// <param name="SetAt">When the merchant set it.</param>
public sealed record MerchantSignIn(Guid SignInId, string PasswordHash, string AuthenticatorKey, DateTimeOffset SetAt);

/// <summary>Where a merchant's notifications go, and what they are signed with.</summary>
/// <param name="WebhookId">Another one each time either of them changes.</param>
/// <param name="Url">See <see cref="MerchantUrls"/>.</param>
/// <param name="Secret">What they are signed with, encrypted: the gateway has to read it to sign one.</param>
/// <param name="SetAt">When either of them last changed.</param>
/// <param name="SecretSetAt">When the secret was made. It stays the same when only the URL changes.</param>
public sealed record MerchantWebhook(Guid WebhookId, string Url, string Secret, DateTimeOffset SetAt, DateTimeOffset SecretSetAt);

/// <summary>How a merchant kept by the gateway is set up now.</summary>
/// <param name="ClientId">Its ID in the API and the books. It never changes.</param>
/// <param name="Name">The name customers see, and the one the holder of its bank account is compared with. Staff set it.</param>
/// <param name="Status">Whether it may take payments.</param>
/// <param name="Tier">The limits its payments are judged by.</param>
/// <param name="Fees">Its own fee terms; what is left out stays the gateway's rule.</param>
/// <param name="Schedule">Its own payout schedule; what is left out stays the gateway's rule.</param>
/// <param name="OpenedAt">When staff opened the account.</param>
/// <param name="ReturnUrl">Where the checkout sends its customers back to, if anywhere. The merchant sets it.</param>
public sealed record MerchantDetails(
    string ClientId,
    string Name,
    MerchantStatus Status,
    MerchantTier Tier,
    MerchantFeeTerms Fees,
    MerchantScheduleTerms Schedule,
    DateTimeOffset OpenedAt,
    string? ReturnUrl = null);

/// <summary>
/// A merchant kept by the gateway itself (the ones written in its settings are not). Staff open the account, decide when it may take
/// payments, and set its limits and commercial terms. Its API keys, where its notifications go and where its customers return to are its
/// own: staff can take them away and never set them. It sends its business to be checked, and staff decide when the check alone does not:
/// until its business is verified it takes no payments and stays on the standard limits.
/// Everything done to it is kept in <see cref="History"/> with who did it and, for everything staff do, why. Nothing in the history is
/// ever changed.
/// </summary>
public sealed class Merchant
{
    public const int MaxReasonLength = 2_000;
    public const int MaxLabelLength = 100;

    /// <summary>Keys in use at once: enough to replace one without stopping, few enough to keep an eye on.</summary>
    public const int MaxActiveKeys = 5;

    /// <summary>
    /// How often a merchant can send its business in 24 hours: enough to put a typing mistake right, too few to find out which numbers
    /// exist. Each time the verification company is asked costs money too.
    /// </summary>
    public const int MaxBusinessChecksInADay = 10;

    private readonly List<MerchantApiKey> _keys;
    private readonly List<MerchantAction> _history;

    private Merchant(
        MerchantDetails details,
        MerchantInvitation? invitation,
        MerchantSignIn? signIn,
        MerchantWebhook? webhook,
        BusinessCheck? business,
        IEnumerable<MerchantApiKey> keys,
        IEnumerable<MerchantAction> history,
        int version)
    {
        Details = details;
        Invitation = invitation;
        SignIn = signIn;
        Webhook = webhook;
        Business = business;
        _keys = [.. keys];
        _history = [.. history.OrderBy(action => action.Sequence)];
        Version = version;
    }

    public MerchantDetails Details { get; private set; }

    public string ClientId => Details.ClientId;

    public MerchantStatus Status => Details.Status;

    /// <summary>The latest link to set up its sign-in, if it was not used or taken back. It may have expired.</summary>
    public MerchantInvitation? Invitation { get; private set; }

    /// <summary>What it signs in with; null until it has set that up, and after staff removed it.</summary>
    public MerchantSignIn? SignIn { get; private set; }

    /// <summary>Where its notifications go; null when it gets none.</summary>
    public MerchantWebhook? Webhook { get; private set; }

    /// <summary>The business it sent last, with what was found; null when it has sent none. The history tells of the earlier ones.</summary>
    public BusinessCheck? Business { get; private set; }

    /// <summary>In the order they were made, the revoked ones too.</summary>
    public IReadOnlyList<MerchantApiKey> Keys => _keys.AsReadOnly();

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<MerchantAction> History => _history.AsReadOnly();

    /// <summary>The stored version this copy was loaded at, used to refuse saving over a newer change; 0 until it is first kept.</summary>
    public int Version { get; internal set; }

    /// <summary>Opens an account. It starts onboarding, on the standard limits, and with no API key.</summary>
    public static Merchant Open(
        string? clientId,
        string? name,
        MerchantFeeTerms fees,
        MerchantScheduleTerms schedule,
        string reviewer,
        string? reason,
        DateTimeOffset now)
    {
        if (!MerchantIds.IsValid(clientId))
        {
            throw new GatewayRuleException("INVALID_MERCHANT_ID", $"A merchant ID has {MerchantIds.IdRule}.");
        }

        if (MerchantIds.IsReserved(clientId!))
        {
            throw new GatewayRuleException("MERCHANT_ID_TAKEN", "The gateway uses that name itself; choose another merchant ID.");
        }

        EnsureName(name);
        EnsureTerms(fees, schedule);
        var details = new MerchantDetails(clientId!, name!, MerchantStatus.Onboarding, MerchantTier.Standard, fees, schedule, now);
        var merchant = new Merchant(details, invitation: null, signIn: null, webhook: null, business: null, [], [], version: 0);
        merchant.Change(details, MerchantActionKind.Opened, reviewer, reason, $"{name}. {InWords(fees, schedule)}", now);
        return merchant;
    }

    /// <summary>Lets the merchant start taking payments. Its business must be verified by then.</summary>
    public void Activate(string reviewer, string? reason, DateTimeOffset now)
    {
        Require(MerchantStatus.Onboarding, "MERCHANT_NOT_ONBOARDING", "Only a merchant that is still onboarding can be activated.");
        RequireVerifiedBusiness("it cannot be activated");
        Change(Details with { Status = MerchantStatus.Active }, MerchantActionKind.Activated, reviewer, reason, null, now);
    }

    /// <summary>Stops the merchant taking new business. What it has already taken goes on as usual.</summary>
    public void Suspend(string reviewer, string? reason, DateTimeOffset now)
    {
        Require(MerchantStatus.Active, "MERCHANT_NOT_ACTIVE", "Only an active merchant can be suspended.");
        Change(Details with { Status = MerchantStatus.Suspended }, MerchantActionKind.Suspended, reviewer, reason, null, now);
    }

    /// <summary>Lets a suspended merchant take payments again, if its business is still verified: an approval can have been taken back.</summary>
    public void Resume(string reviewer, string? reason, DateTimeOffset now)
    {
        Require(MerchantStatus.Suspended, "MERCHANT_NOT_SUSPENDED", "Only a suspended merchant can be resumed.");
        RequireVerifiedBusiness("it cannot be resumed");
        Change(Details with { Status = MerchantStatus.Active }, MerchantActionKind.Resumed, reviewer, reason, null, now);
    }

    /// <summary>
    /// Corrects the name. Staff only: the holder's name on a bank account is compared with it, so someone who got into a merchant's
    /// own settings must not be able to make it match theirs. False, with nothing recorded, when it is already the name.
    /// </summary>
    public bool Rename(string? name, string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureName(name);
        return ChangeIfNew(Details with { Name = name! }, MerchantActionKind.Renamed, reviewer, reason, name, now);
    }

    /// <summary>
    /// Puts the merchant on other limits: the higher ones only when its business is verified. False, with nothing recorded, when it is
    /// already on them.
    /// </summary>
    public bool SetTier(MerchantTier tier, string reviewer, string? reason, DateTimeOffset now)
    {
        if (!Enum.IsDefined(tier))
        {
            throw new ArgumentOutOfRangeException(nameof(tier), tier, "Not a known tier.");
        }

        if (tier != Details.Tier && tier != MerchantTier.Standard)
        {
            RequireVerifiedBusiness("it cannot have the higher limits");
        }

        return ChangeIfNew(Details with { Tier = tier }, MerchantActionKind.TierChanged, reviewer, reason, tier.ToString(), now);
    }

    /// <summary>
    /// Replaces the merchant's own commercial terms; what is left out becomes the gateway's rule. They apply to payments quoted and
    /// bought from now on. False, with nothing recorded, when they are already its terms.
    /// </summary>
    public bool SetTerms(MerchantFeeTerms fees, MerchantScheduleTerms schedule, string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureTerms(fees, schedule);
        return ChangeIfNew(
            Details with { Fees = fees, Schedule = schedule }, MerchantActionKind.TermsChanged, reviewer, reason, InWords(fees, schedule), now);
    }

    /// <summary>
    /// Staff make a link with which the merchant sets up its sign-in: the first time, or again when it lost its password or its phone. A
    /// link made before stops working. The sign-in it has goes on working until the new link is used.
    /// </summary>
    public void Invite(Guid invitationId, string tokenSha256, DateTimeOffset expiresAt, string reviewer, string? reason, DateTimeOffset now)
    {
        EnsureSha256(tokenSha256, nameof(tokenSha256));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(expiresAt, now);
        Change(Details, MerchantActionKind.Invited, reviewer, reason, $"Link that works until {InWords(expiresAt)}", now);
        Invitation = new MerchantInvitation(invitationId, tokenSha256, now, reviewer, expiresAt);
    }

    /// <summary>
    /// The merchant sets what it signs in with, using the link staff made. The link is used up, and what it signed in with before stops
    /// working.
    /// </summary>
    public void SetSignIn(string tokenSha256, Guid signInId, string passwordHash, string authenticatorKey, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(authenticatorKey);
        if (Invitation is not { } invitation || invitation.TokenSha256 != tokenSha256 || !invitation.IsOpenAt(now))
        {
            throw InvitationNotValid();
        }

        var replaced = SignIn is { } earlier ? $"In place of the sign-in from {InWords(earlier.SetAt)}" : null;
        Change(Details, MerchantActionKind.SignInSet, ClientId, null, replaced, now);
        Invitation = null;
        SignIn = new MerchantSignIn(signInId, passwordHash, authenticatorKey, now);
    }

    /// <summary>Staff stop the merchant signing in, and a link that could still be used. Its API keys go on working: they are revoked one by one.</summary>
    public void RemoveSignIn(string reviewer, string? reason, DateTimeOffset now)
    {
        var openLink = Invitation?.IsOpenAt(now) == true;
        if (SignIn is null && !openLink)
        {
            throw new GatewayRuleException("NO_MERCHANT_SIGN_IN", "The merchant has no sign-in to remove, and no link that can still be used.");
        }

        var removed = SignIn is null ? "The link that was not used yet" : openLink ? "The sign-in, and a link that was not used yet" : "The sign-in";
        Change(Details, MerchantActionKind.SignInRemoved, reviewer, reason, removed, now);
        Invitation = null;
        SignIn = null;
    }

    /// <summary>
    /// The merchant sets where its notifications go. They stay signed with what they are signed with now; the first time there is nothing
    /// yet, and <paramref name="newSecret"/> (encrypted) becomes that. False, with nothing recorded, when they go there already.
    /// </summary>
    public bool SetWebhook(Guid webhookId, string url, string? newSecret, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        RequireNotSuspended("where its notifications go cannot change");
        if (Webhook?.Url == url)
        {
            return false;
        }

        var secret = Webhook?.Secret ?? newSecret;
        ArgumentException.ThrowIfNullOrWhiteSpace(secret, nameof(newSecret));
        Change(Details, MerchantActionKind.WebhookSet, ClientId, null, MerchantUrls.SiteOf(url), now);
        Webhook = new MerchantWebhook(webhookId, url, secret, now, Webhook?.SecretSetAt ?? now);
        return true;
    }

    /// <summary>
    /// Replaces what the merchant's notifications are signed with, at once. A suspended merchant can do it too: its refunds and disputes go
    /// on, and it must be able to stop using a secret that got out.
    /// </summary>
    public void ReplaceWebhookSecret(Guid webhookId, string secret, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        if (Webhook is not { } webhook)
        {
            throw new GatewayRuleException("NO_WEBHOOK", "There is nowhere for notifications to go yet. Their secret is made when you set where.");
        }

        Change(Details, MerchantActionKind.WebhookSecretReplaced, ClientId, null, null, now);
        Webhook = webhook with { WebhookId = webhookId, Secret = secret, SetAt = now, SecretSetAt = now };
    }

    /// <summary>Stops the merchant's notifications: the merchant itself, or staff with a reason. False, with nothing recorded, when it gets none.</summary>
    public bool RemoveWebhook(string actor, string? reason, DateTimeOffset now)
    {
        EnsureReason(MerchantActionKind.WebhookRemoved, actor, reason);
        if (Webhook is not { } webhook)
        {
            return false;
        }

        Change(Details, MerchantActionKind.WebhookRemoved, actor, reason, MerchantUrls.SiteOf(webhook.Url), now);
        Webhook = null;
        return true;
    }

    /// <summary>The merchant sets where the checkout sends its customers back to. False, with nothing recorded, when that is where already.</summary>
    public bool SetReturnUrl(string url, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        RequireNotSuspended("where its customers return to cannot change");
        if (Details.ReturnUrl == url)
        {
            return false;
        }

        Change(Details with { ReturnUrl = url }, MerchantActionKind.ReturnUrlSet, ClientId, null, url, now);
        return true;
    }

    /// <summary>
    /// Takes the way back to the merchant off its checkout pages: the merchant itself, or staff with a reason. False, with nothing
    /// recorded, when there is none.
    /// </summary>
    public bool RemoveReturnUrl(string actor, string? reason, DateTimeOffset now)
    {
        EnsureReason(MerchantActionKind.ReturnUrlRemoved, actor, reason);
        if (Details.ReturnUrl is not { } url)
        {
            return false;
        }

        Change(Details with { ReturnUrl = null }, MerchantActionKind.ReturnUrlRemoved, actor, reason, url, now);
        return true;
    }

    /// <summary>
    /// Refuses when the merchant cannot send its business now, so that the verification company is not asked for nothing. A suspended
    /// merchant can: a business that is verified again is how it comes back when an approval was taken back.
    /// </summary>
    public void EnsureCanSendBusiness(DateTimeOffset now)
    {
        if (Business is { Status: BusinessCheckStatus.UnderReview })
        {
            throw new GatewayRuleException("BUSINESS_UNDER_REVIEW", "The business is being looked at already. Another can be sent if it is not accepted.");
        }

        if (Business is { Status: BusinessCheckStatus.Approved })
        {
            throw new GatewayRuleException("BUSINESS_ALREADY_VERIFIED", "The business is verified already.");
        }

        var tries = _history.Count(action =>
            action.Kind is MerchantActionKind.BusinessSent or MerchantActionKind.BusinessNotFound && now - action.OccurredAt < TimeSpan.FromDays(1));
        if (tries >= MaxBusinessChecksInADay)
        {
            throw new GatewayRuleException(
                "TOO_MANY_BUSINESS_CHECKS", $"A business can be sent at most {MaxBusinessChecksInADay} times in 24 hours. Try again later.");
        }
    }

    /// <summary>
    /// The merchant sends its business, which the verification company has looked at. In the merchant's own name and with nothing found, it
    /// is approved at once; otherwise a reviewer decides.
    /// </summary>
    public BusinessCheck SendBusiness(Guid checkId, BusinessNumber number, BusinessReport report, DateTimeOffset now)
    {
        EnsureCanSendBusiness(now);
        var check = BusinessCheck.Of(checkId, number, report, Details.Name, now);
        var outcome = check.Status == BusinessCheckStatus.Approved ? "nothing to look at, so it is verified" : "for a reviewer to decide";
        Change(Details, MerchantActionKind.BusinessSent, ClientId, null, $"{InWords(check)}: {outcome}", now);
        Business = check;
        return check;
    }

    /// <summary>Notes that the verification company knows no such business. It counts as a try, and the merchant can send another.</summary>
    public void NoteBusinessNotFound(BusinessNumber number, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(number);
        EnsureCanSendBusiness(now);
        Change(Details, MerchantActionKind.BusinessNotFound, ClientId, null, number.Masked, now);
    }

    /// <summary>A reviewer accepts the business that is waiting. One on a sanctions list can never be approved.</summary>
    public void ApproveBusiness(Guid checkId, string reviewer, string? reason, DateTimeOffset now)
    {
        var waiting = BusinessUnderReview(checkId);
        if (!waiting.CanBeApproved)
        {
            throw new GatewayRuleException("BUSINESS_BLOCKED", "A business that is on a sanctions list, or whose owner is, cannot be approved.");
        }

        Decide(waiting, BusinessCheckStatus.Approved, MerchantActionKind.BusinessApproved, reviewer, reason, now);
    }

    /// <summary>A reviewer refuses the business that is waiting. The merchant can send its business again.</summary>
    public void RejectBusiness(Guid checkId, string reviewer, string? reason, DateTimeOffset now) =>
        Decide(BusinessUnderReview(checkId), BusinessCheckStatus.Rejected, MerchantActionKind.BusinessRejected, reviewer, reason, now);

    /// <summary>
    /// A reviewer takes an approval back, for example because of something learned since. The merchant can send its business again. It must
    /// not be active or on the higher limits then: both are only for a merchant whose business is verified.
    /// </summary>
    public void RevokeBusinessApproval(Guid checkId, string reviewer, string? reason, DateTimeOffset now)
    {
        if (Business is not { Status: BusinessCheckStatus.Approved } approved || approved.CheckId != checkId)
        {
            throw new GatewayRuleException("BUSINESS_NOT_VERIFIED", "That business is not verified, so there is no approval to take back. Load the merchant again.");
        }

        if (Status == MerchantStatus.Active)
        {
            throw new GatewayRuleException("MERCHANT_STILL_ACTIVE", "Suspend the merchant first: only one whose business is verified can be active.");
        }

        if (Details.Tier != MerchantTier.Standard)
        {
            throw new GatewayRuleException(
                "MERCHANT_ON_HIGHER_LIMITS", "Put the merchant on the standard limits first: the higher ones are only for one whose business is verified.");
        }

        Decide(approved, BusinessCheckStatus.Revoked, MerchantActionKind.BusinessApprovalRevoked, reviewer, reason, now);
    }

    public MerchantApiKey? FindKey(Guid keyId) => _keys.FirstOrDefault(key => key.KeyId == keyId);

    /// <summary>Adds a key the merchant has just made. The caller shows the key once and passes only its hash and last characters.</summary>
    public MerchantApiKey AddKey(Guid keyId, string keySha256, string hint, string? label, DateTimeOffset now)
    {
        EnsureSha256(keySha256, nameof(keySha256));
        if (hint is not { Length: 4 })
        {
            throw new ArgumentException("A key is told apart by its last four characters.", nameof(hint));
        }

        RequireNotSuspended("no API key can be made");
        if (label is not null && !MerchantIds.IsReadable(label, MaxLabelLength))
        {
            throw new GatewayRuleException("INVALID_REQUEST", $"A label has 1 to {MaxLabelLength} visible characters, or leave it out.");
        }

        if (_keys.Count(key => key.IsActive) >= MaxActiveKeys)
        {
            throw new GatewayRuleException("TOO_MANY_API_KEYS", $"A merchant can have at most {MaxActiveKeys} API keys in use; revoke one first.");
        }

        var added = new MerchantApiKey(keyId, keySha256, hint, label, now, ClientId);
        _keys.Add(added);
        Change(Details, MerchantActionKind.KeyCreated, ClientId, null, InWords(added), now);
        return added;
    }

    /// <summary>
    /// Stops a key working, whatever the merchant's status: the merchant itself, or staff with a reason. A key that is already revoked is
    /// returned as it is, with nothing recorded, so that a request sent twice does no harm.
    /// </summary>
    public MerchantApiKey RevokeKey(Guid keyId, string actor, string? reason, DateTimeOffset now)
    {
        EnsureReason(MerchantActionKind.KeyRevoked, actor, reason);
        var index = _keys.FindIndex(key => key.KeyId == keyId);
        if (index < 0)
        {
            throw new GatewayRuleException("API_KEY_NOT_FOUND", "The API key does not exist.");
        }

        if (!_keys[index].IsActive)
        {
            return _keys[index];
        }

        Change(Details, MerchantActionKind.KeyRevoked, actor, reason, InWords(_keys[index]), now);
        return _keys[index] = _keys[index] with { RevokedAt = now, RevokedBy = actor };
    }

    /// <summary>An independent copy, for stores that keep merchants in memory.</summary>
    public Merchant Copy() => new(Details, Invitation, SignIn, Webhook, Business, _keys, _history, Version);

    /// <summary>What someone is told whose link does not work: the same whether it was used, replaced, taken back, has expired or never was one.</summary>
    public static GatewayRuleException InvitationNotValid() =>
        new("INVITATION_NOT_VALID", "This link does not work. It was used already, a newer one was made, or it has expired. Ask for a new link.");

    internal static Merchant Restore(
        MerchantDetails details,
        MerchantInvitation? invitation,
        MerchantSignIn? signIn,
        MerchantWebhook? webhook,
        BusinessCheck? business,
        IEnumerable<MerchantApiKey> keys,
        IEnumerable<MerchantAction> history,
        int version) =>
        new(details, invitation, signIn, webhook, business, keys, history, version);

    /// <summary>
    /// The business that is waiting for a decision, if it is the one the reviewer decided on: the merchant may have sent another since.
    /// </summary>
    private BusinessCheck BusinessUnderReview(Guid checkId) =>
        Business is { Status: BusinessCheckStatus.UnderReview } waiting && waiting.CheckId == checkId
            ? waiting
            : throw new GatewayRuleException("BUSINESS_NOT_UNDER_REVIEW", "That business is not waiting for a decision. Load the merchant again.");

    private void Decide(BusinessCheck check, BusinessCheckStatus status, MerchantActionKind kind, string reviewer, string? reason, DateTimeOffset now)
    {
        Change(Details, kind, reviewer, reason, InWords(check), now);
        Business = check with { Status = status, Since = now };
    }

    private bool ChangeIfNew(MerchantDetails details, MerchantActionKind kind, string reviewer, string? reason, string? detail, DateTimeOffset now)
    {
        // Asked for first, so that a request without one is refused whether or not it changes anything.
        EnsureReason(kind, reviewer, reason);
        if (details == Details)
        {
            return false;
        }

        Change(details, kind, reviewer, reason, detail, now);
        return true;
    }

    private void Change(MerchantDetails details, MerchantActionKind kind, string actor, string? reason, string? detail, DateTimeOffset now)
    {
        EnsureReason(kind, actor, reason);
        Details = details;
        _history.Add(new MerchantAction(_history.Count + 1, kind, actor, reason, detail, now));
    }

    private void Require(MerchantStatus status, string code, string message)
    {
        if (Status != status)
        {
            throw new GatewayRuleException(code, message);
        }
    }

    /// <summary><paramref name="so"/> completes "The merchant's business is not verified, so ...".</summary>
    private void RequireVerifiedBusiness(string so)
    {
        if (Business is not { Status: BusinessCheckStatus.Approved })
        {
            throw new GatewayRuleException("BUSINESS_NOT_VERIFIED", $"The merchant's business is not verified, so {so}.");
        }
    }

    /// <summary><paramref name="so"/> completes "The merchant is suspended, so ...".</summary>
    private void RequireNotSuspended(string so)
    {
        if (Status == MerchantStatus.Suspended)
        {
            throw new GatewayRuleException("MERCHANT_SUSPENDED", $"The merchant is suspended, so {so}.");
        }
    }

    /// <summary>Staff always say why. A merchant need not, for what it does itself: no reviewer has a merchant's ID.</summary>
    private void EnsureReason(MerchantActionKind kind, string actor, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (reason is null && actor == ClientId && IsDoneByMerchants(kind))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength)
        {
            throw new GatewayRuleException("REASON_REQUIRED", $"Every change to a merchant needs a reason (at most {MaxReasonLength} characters).");
        }
    }

    private static bool IsDoneByMerchants(MerchantActionKind kind) => kind is
        MerchantActionKind.KeyCreated or MerchantActionKind.KeyRevoked or
        MerchantActionKind.SignInSet or
        MerchantActionKind.WebhookSet or MerchantActionKind.WebhookSecretReplaced or MerchantActionKind.WebhookRemoved or
        MerchantActionKind.ReturnUrlSet or MerchantActionKind.ReturnUrlRemoved or
        MerchantActionKind.BusinessSent or MerchantActionKind.BusinessNotFound;

    private static void EnsureSha256(string hash, string name)
    {
        if (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("It is kept as the lowercase hex of its SHA-256.", name);
        }
    }

    private static void EnsureName(string? name)
    {
        if (!MerchantIds.IsValidName(name))
        {
            throw new GatewayRuleException(
                "INVALID_MERCHANT_NAME", $"A merchant's name has 1 to {MerchantIds.MaxNameLength} visible characters, with no space before or after.");
        }
    }

    private static void EnsureTerms(MerchantFeeTerms fees, MerchantScheduleTerms schedule)
    {
        ArgumentNullException.ThrowIfNull(fees);
        ArgumentNullException.ThrowIfNull(schedule);
        var problems = fees.Problems().Concat(schedule.Problems()).ToList();
        if (problems.Count > 0)
        {
            throw new GatewayRuleException("INVALID_MERCHANT_TERMS", string.Join(' ', problems));
        }
    }

    private static string InWords(DateTimeOffset at) => at.ToUniversalTime().ToString("d MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string InWords(BusinessCheck check) => $"{check.Registration}, registered as {check.RegisteredName}";

    private static string InWords(MerchantApiKey key) => key.Label is null ? $"Key ending {key.Hint}" : $"Key ending {key.Hint} ({key.Label})";

    private static string InWords(MerchantFeeTerms fees, MerchantScheduleTerms schedule)
    {
        var fee = new List<string>();
        if (fees.ServiceFeeBasisPoints is { } basisPoints)
        {
            fee.Add(FormattableString.Invariant($"{basisPoints / 100m:0.00}%"));
        }

        if (fees.FixedFee is { } fixedFee)
        {
            fee.Add(FormattableString.Invariant($"fixed fee ₹{fixedFee:0.00}"));
        }

        if (fees.MinimumFee is { } minimumFee)
        {
            fee.Add(FormattableString.Invariant($"minimum fee ₹{minimumFee:0.00}"));
        }

        var payouts = new List<string>();
        if (schedule.Mode is { } mode)
        {
            payouts.Add(mode == SettlementMode.Daily ? "daily" : "at once");
        }

        if (schedule.CutOff is { } cutOff)
        {
            payouts.Add(FormattableString.Invariant($"cut-off {cutOff:HH':'mm} UTC"));
        }

        if (schedule.DelayDays is { } days)
        {
            payouts.Add(FormattableString.Invariant($"{days} {(days == 1 ? "day" : "days")} after the cut-off"));
        }

        return $"Fees: {(fee.Count == 0 ? "the gateway's" : string.Join(", ", fee))}. " +
            $"Payouts: {(payouts.Count == 0 ? "the gateway's schedule" : string.Join(", ", payouts))}.";
    }
}
