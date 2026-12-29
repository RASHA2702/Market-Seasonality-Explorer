using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Access;

public enum AccessEventKind
{
    SignedIn,
    SignInFailed,
    LockedOut,
    SignInBlocked,
    SignedOut,
}

/// <summary>One entry in the append-only log of sign-ins.</summary>
public sealed record AccessEvent(string Account, AccessEventKind Kind, DateTimeOffset OccurredAt, Guid? SessionId);

/// <summary>What has happened since an account last signed in.</summary>
/// <param name="PreviousSignInAt">When that was; null when it never has.</param>
/// <param name="FailedAttempts">The failures in the log since, the ones refused during a pause included.</param>
/// <param name="WrongPasswords">The sign-ins with a wrong password that were only counted (<see cref="IAccessStore.CountWrongPasswordAsync"/>).</param>
public sealed record AccessHistory(DateTimeOffset? PreviousSignInAt, int FailedAttempts, int WrongPasswords);

/// <summary>
/// An account's sign-in state: failures in a row, any pause, the last authenticator step used, and the wrong passwords since it last
/// signed in that were only counted.
/// </summary>
public sealed record AccessGuard(int FailedAttempts, DateTimeOffset? LockedUntil, long LastTotpStep, int WrongPasswords)
{
    public static readonly AccessGuard Fresh = new(0, null, 0, 0);

    public bool IsLockedAt(DateTimeOffset now) => LockedUntil > now;
}

/// <summary>Someone who is signed in. Only the SHA-256 of the token is kept.</summary>
public sealed record AccessSession(
    Guid SessionId,
    byte[] TokenSha256,
    string Account,
    byte[] CredentialFingerprint,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? EndedAt);

/// <summary>Sign-in state, sessions and the sign-in log. Every method is atomic, across instances too.</summary>
public interface IAccessStore
{
    Task<AccessGuard> GetGuardAsync(string account, CancellationToken cancellationToken);

    /// <summary>
    /// Counts a failed sign-in and logs it. When it is failure number <paramref name="maxFailedAttempts"/> in a row,
    /// sign-in pauses until <paramref name="lockedUntil"/>, the count starts again, and the pause is logged; returns
    /// whether this failure started a pause.
    /// </summary>
    Task<bool> RecordFailureAsync(string account, DateTimeOffset now, int maxFailedAttempts, DateTimeOffset lockedUntil, CancellationToken cancellationToken);

    /// <summary>
    /// Counts a sign-in with a wrong password that leads to no pause. It is not in the log, which is kept for ever and which anyone could
    /// fill this way. The count starts again when the account signs in.
    /// </summary>
    Task CountWrongPasswordAsync(string account, CancellationToken cancellationToken);

    /// <summary>Logs an attempt refused because sign-in was paused. It does not lengthen the pause.</summary>
    Task RecordBlockedAsync(string account, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Forgets the failures, any pause and the codes that were used. Only for an account that has just been given another authenticator
    /// key, with which none of them has anything to do. The log stays.
    /// </summary>
    Task StartAfreshAsync(string account, CancellationToken cancellationToken);

    /// <summary>
    /// Marks authenticator step <paramref name="totpStep"/> used, clears both counts, opens the session and logs
    /// the sign-in, all at once. Returns false, changing nothing, if that step or a later one was already used, or if
    /// sign-in is paused at the session's creation time. The step is null for someone who signs in without an authenticator.
    /// </summary>
    Task<bool> OpenSessionAsync(AccessSession session, long? totpStep, CancellationToken cancellationToken);

    Task<AccessSession?> FindSessionAsync(byte[] tokenSha256, CancellationToken cancellationToken);

    /// <summary>Records that an open session was used at <paramref name="now"/>.</summary>
    Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Ends an open session at its holder's request and logs it; false if it had already ended.</summary>
    Task<bool> EndSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>What has happened since the account last signed in, however much that is.</summary>
    Task<AccessHistory> ReadHistoryAsync(string account, CancellationToken cancellationToken);

    /// <summary>The account's sign-in log, newest first.</summary>
    Task<IReadOnlyList<AccessEvent>> ListEventsAsync(string account, int limit, CancellationToken cancellationToken);
}

/// <summary>Someone who can sign in.</summary>
/// <param name="Name">What the gateway calls the account. The log names it.</param>
/// <param name="DisplayName">What the page calls them.</param>
/// <param name="Credentials">What they sign in with, as the gateway keeps it. When any of it changes, their sessions end.</param>
public record AccessAccount(string Name, string DisplayName, string Credentials);

/// <summary>Who is behind a session.</summary>
public sealed record AccessIdentity(string Account, string DisplayName, Guid SessionId, DateTimeOffset ExpiresAt);

/// <summary>A successful sign-in: the session token, and what happened between the sign-in before it and this one.</summary>
public sealed record AccessSignIn(string Token, AccessIdentity Identity, AccessHistory History);

/// <summary>
/// The sessions of people who signed in. How they sign in, who has an account and under which rules is what the derived classes say:
/// reviewers and merchants with an authenticator app (<see cref="AuthenticatorAccessService"/>), people with a wallet with a code that is
/// mailed to them.
/// <para>
/// A session token is 256 random bits; only its SHA-256 is stored. A session ends when its holder signs out, after
/// <see cref="AccessOptions.SessionIdleMinutes"/> without use, after <see cref="AccessOptions.SessionMaxHours"/>, or when the account is
/// removed or what it signs in with changes. After <see cref="AccessOptions.MaxFailedAttempts"/> failures in a row, sign-in pauses for
/// <see cref="AccessOptions.LockoutMinutes"/>.
/// </para>
/// </summary>
/// <param name="who">What the log calls these people, such as "Reviewer".</param>
/// <param name="tokenPrefix">What their session tokens start with, so that one kind is never taken for the other.</param>
/// <param name="store">Their sign-in state and sessions, kept apart from everyone else's.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">Where sign-ins and failures are logged.</param>
public abstract partial class AccessService(string who, string tokenPrefix, IAccessStore store, TimeProvider time, ILogger logger)
{
    private const int TokenBytes = 32;
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    // Checked against when the name is unknown, so that takes as long as a real check.
    private static readonly Lazy<string> DecoyHash = new(() => PasswordHashing.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(16))));

    protected IAccessStore Store { get; } = store;

    protected TimeProvider Time { get; } = time;

    protected ILogger Logger { get; } = logger;

    protected abstract AccessOptions Rules { get; }

    /// <summary>The account with this <see cref="AccessAccount.Name"/>; null when there is none, or none any more.</summary>
    protected abstract Task<AccessAccount?> FindAccountAsync(string name, CancellationToken cancellationToken);

    /// <summary>Who a session token belongs to, or null if the session has ended for any reason.</summary>
    public async Task<AccessIdentity?> AuthenticateAsync(string? token, CancellationToken cancellationToken)
    {
        if (!HasPrefix(token, tokenPrefix) || token!.Length > 100)
        {
            return null;
        }

        var session = await Store.FindSessionAsync(HashToken(token), cancellationToken);
        var now = Time.GetUtcNow();
        if (session is null || session.EndedAt is not null || now >= session.ExpiresAt ||
            now - session.LastSeenAt > TimeSpan.FromMinutes(Rules.SessionIdleMinutes))
        {
            return null;
        }

        var account = await FindAccountAsync(session.Account, cancellationToken);
        if (account is null || !CryptographicOperations.FixedTimeEquals(Fingerprint(account), session.CredentialFingerprint))
        {
            return null;
        }

        if (now - session.LastSeenAt >= TouchInterval)
        {
            await Store.TouchSessionAsync(session.SessionId, now, cancellationToken);
        }

        return Identity(account, session);
    }

    public async Task SignOutAsync(AccessIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (await Store.EndSessionAsync(identity.SessionId, Time.GetUtcNow(), cancellationToken))
        {
            LogSignedOut(Logger, who, identity.Account, identity.SessionId);
        }
    }

    protected static bool HasPrefix(string? token, string prefix) => token is not null && token.StartsWith(prefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether this is the password with that hash. When there is no hash, because nobody has the name that was given, the answer is no and
    /// takes as long.
    /// </summary>
    protected static bool IsPassword(string? password, string? hash) =>
        PasswordHashing.Verify(password ?? string.Empty, hash ?? DecoyHash.Value) && hash is not null;

    /// <summary>
    /// Opens a session for an account whose password and code have been checked. Null when sign-in is paused, or when the code was one from
    /// an authenticator app (for <paramref name="totpStep"/>) that was already used.
    /// </summary>
    protected async Task<AccessSignIn?> OpenSessionAsync(AccessAccount account, long? totpStep, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var history = await Store.ReadHistoryAsync(account.Name, cancellationToken);
        var token = tokenPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
        var session = new AccessSession(
            Guid.NewGuid(), HashToken(token), account.Name, Fingerprint(account), now, now, now.AddHours(Rules.SessionMaxHours), EndedAt: null);
        if (!await Store.OpenSessionAsync(session, totpStep, cancellationToken))
        {
            return null;
        }

        LogSignedIn(Logger, who, account.Name, session.SessionId);
        return new AccessSignIn(token, Identity(account, session), history);
    }

    /// <summary>Counts and logs a failure that leads to a pause when there are too many in a row.</summary>
    protected async Task FailAsync(string account, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rules = Rules;
        if (await Store.RecordFailureAsync(account, now, rules.MaxFailedAttempts, now.AddMinutes(rules.LockoutMinutes), cancellationToken))
        {
            LogLockedOut(Logger, who, account, rules.MaxFailedAttempts, rules.LockoutMinutes);
        }
        else
        {
            LogFailed(Logger, who, account);
        }
    }

    /// <summary>Counts a wrong password that leads to no pause.</summary>
    protected async Task CountWrongPasswordAsync(string account, CancellationToken cancellationToken)
    {
        await Store.CountWrongPasswordAsync(account, cancellationToken);
        LogFailed(Logger, who, account);
    }

    /// <summary>Whether sign-in is paused. If so, that somebody tried is logged.</summary>
    protected async Task<bool> IsBlockedAsync(string account, AccessGuard guard, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        if (!guard.IsLockedAt(now))
        {
            return false;
        }

        await Store.RecordBlockedAsync(account, now, cancellationToken);
        LogBlocked(Logger, who, account);
        return true;
    }

    /// <summary>Logs that somebody tried a name nobody has. What was typed is not logged: it may be a password entered in the wrong field.</summary>
    protected void LogUnknown() => LogUnknownAccount(Logger, who);

    private static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Changes whenever what the account signs in with changes, which ends its sessions.</summary>
    private static byte[] Fingerprint(AccessAccount account) => SHA256.HashData(Encoding.UTF8.GetBytes(account.Credentials));

    private static AccessIdentity Identity(AccessAccount account, AccessSession session) =>
        new(account.Name, account.DisplayName, session.SessionId, session.ExpiresAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Who} {Account} signed in (session {SessionId}).")]
    private static partial void LogSignedIn(ILogger logger, string who, string account, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Who} {Account} signed out (session {SessionId}).")]
    private static partial void LogSignedOut(ILogger logger, string who, string account, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Who} sign-in failed for {Account}.")]
    private static partial void LogFailed(ILogger logger, string who, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Who} sign-in for {Account} paused for {Minutes} minutes after {Attempts} failures in a row.")]
    private static partial void LogLockedOut(ILogger logger, string who, string account, int attempts, int minutes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Who} sign-in for {Account} refused: sign-in is paused after repeated failures.")]
    private static partial void LogBlocked(ILogger logger, string who, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Who} sign-in failed: nobody signs in with that name.")]
    private static partial void LogUnknownAccount(ILogger logger, string who);
}
