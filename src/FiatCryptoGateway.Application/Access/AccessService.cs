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
    /// sign-in is paused at the session's creation time.
    /// </summary>
    Task<bool> OpenSessionAsync(AccessSession session, long totpStep, CancellationToken cancellationToken);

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

/// <summary>Someone who can sign in, and what their password and their codes are checked against.</summary>
/// <param name="Name">What they sign in as.</param>
/// <param name="DisplayName">What the page calls them.</param>
/// <param name="PasswordHash">See <see cref="PasswordHashing"/>. The password itself is never kept.</param>
/// <param name="AuthenticatorKey">The base32 key their authenticator app holds.</param>
public sealed record AccessAccount(string Name, string DisplayName, string PasswordHash, string AuthenticatorKey);

/// <summary>Who is behind a session.</summary>
public sealed record AccessIdentity(string Account, string DisplayName, Guid SessionId, DateTimeOffset ExpiresAt);

/// <summary>A successful sign-in: the session token, and what happened between the sign-in before it and this one.</summary>
public sealed record AccessSignIn(string Token, AccessIdentity Identity, AccessHistory History);

/// <summary>
/// Signs people in with a password and a code from their authenticator app, and recognises their sessions. Reviewers and merchants
/// sign in the same way; who has an account, and under which rules, is what the derived classes say.
/// <list type="bullet">
/// <item>Every failure looks the same to the caller (unknown name, wrong password or code, a reused code, a paused
/// sign-in), takes about as long, and is logged. After <see cref="AccessOptions.MaxFailedAttempts"/> failures in
/// a row, sign-in pauses for <see cref="AccessOptions.LockoutMinutes"/>. Whether a wrong password is such a failure is up to
/// <see cref="WrongPasswordsPause"/>.</item>
/// <item>A session token is 256 random bits; only its SHA-256 is stored. A session ends when its holder signs out,
/// after <see cref="AccessOptions.SessionIdleMinutes"/> without use, after <see cref="AccessOptions.SessionMaxHours"/>, or
/// when the account is removed or its password or authenticator key changes.</item>
/// </list>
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

    /// <summary>
    /// Whether wrong passwords lead to a pause. Not where anyone can reach the sign-in and learn the name of an account: by guessing,
    /// they could keep its owner out. A wrong code after the right password always leads to one.
    /// </summary>
    protected virtual bool WrongPasswordsPause => true;

    /// <summary>The account that signs in with <paramref name="name"/> (in lowercase); null when nobody does.</summary>
    protected abstract Task<AccessAccount?> FindAccountAsync(string name, CancellationToken cancellationToken);

    /// <summary>Null for any failure, deliberately without saying which part was wrong.</summary>
    public async Task<AccessSignIn?> SignInAsync(string? name, string? password, string? code, CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow();
        var account = string.IsNullOrWhiteSpace(name) ? null : await FindAccountAsync(name.Trim().ToLowerInvariant(), cancellationToken);
        if (account is null)
        {
            PasswordHashing.Verify(password ?? string.Empty, DecoyHash.Value);

            // What was typed is not logged: it may be a password entered in the wrong field.
            LogUnknownAccount(Logger, who);
            return null;
        }

        var guard = await Store.GetGuardAsync(account.Name, cancellationToken);
        var passwordMatches = PasswordHashing.Verify(password ?? string.Empty, account.PasswordHash);
        var step = Totp.Match(Base32.TryDecode(account.AuthenticatorKey), code, now, guard.LastTotpStep);
        if (!passwordMatches && !WrongPasswordsPause)
        {
            await Store.CountWrongPasswordAsync(account.Name, cancellationToken);
            LogFailed(Logger, who, account.Name);
            return null;
        }

        if (guard.IsLockedAt(now))
        {
            await Store.RecordBlockedAsync(account.Name, now, cancellationToken);
            LogBlocked(Logger, who, account.Name);
            return null;
        }

        if (passwordMatches && step is { } unused && await OpenSessionAsync(account, unused, now, cancellationToken) is { } signIn)
        {
            return signIn;
        }

        // Also when the same code was used at the same moment elsewhere, or sign-in was paused meanwhile.
        await FailAsync(account.Name, now, cancellationToken);
        return null;
    }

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
    /// Opens a session for an account whose code for <paramref name="totpStep"/> has been checked. Null when that code was already
    /// used or sign-in is paused.
    /// </summary>
    protected async Task<AccessSignIn?> OpenSessionAsync(AccessAccount account, long totpStep, DateTimeOffset now, CancellationToken cancellationToken)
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

    private static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Changes whenever the account's password or authenticator key changes, which ends its sessions.</summary>
    private static byte[] Fingerprint(AccessAccount account) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(account.PasswordHash + "\n" + account.AuthenticatorKey));

    private static AccessIdentity Identity(AccessAccount account, AccessSession session) =>
        new(account.Name, account.DisplayName, session.SessionId, session.ExpiresAt);

    private async Task FailAsync(string account, DateTimeOffset now, CancellationToken cancellationToken)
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
