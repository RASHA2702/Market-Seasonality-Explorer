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

/// <summary>An account's sign-in state: failures in a row, any pause, and the last authenticator step used.</summary>
public sealed record AccessGuard(int FailedAttempts, DateTimeOffset? LockedUntil, long LastTotpStep)
{
    public static readonly AccessGuard Fresh = new(0, null, 0);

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

    /// <summary>Logs an attempt refused because sign-in was paused. It does not lengthen the pause.</summary>
    Task RecordBlockedAsync(string account, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Marks authenticator step <paramref name="totpStep"/> used, clears the failure count, opens the session and logs
    /// the sign-in, all at once. Returns false, changing nothing, if that step or a later one was already used, or if
    /// sign-in is paused at the session's creation time.
    /// </summary>
    Task<bool> OpenSessionAsync(AccessSession session, long totpStep, CancellationToken cancellationToken);

    Task<AccessSession?> FindSessionAsync(byte[] tokenSha256, CancellationToken cancellationToken);

    /// <summary>Records that an open session was used at <paramref name="now"/>.</summary>
    Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Ends an open session at its holder's request and logs it; false if it had already ended.</summary>
    Task<bool> EndSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The account's sign-in log, newest first.</summary>
    Task<IReadOnlyList<AccessEvent>> ListEventsAsync(string account, int limit, CancellationToken cancellationToken);
}

/// <summary>Someone who can sign in, and what their password and their codes are checked against.</summary>
/// <param name="Name">What they sign in as.</param>
/// <param name="DisplayName">What the page calls them.</param>
/// <param name="PasswordHash">See <see cref="PasswordHashing"/>. The password itself is never kept.</param>
/// <param name="AuthenticatorKey">The base32 key their authenticator app holds.</param>
public sealed record AccessAccount(string Name, string DisplayName, string PasswordHash, string AuthenticatorKey);

/// <summary>How long a session lasts, and when repeated failures pause sign-in.</summary>
public sealed record AccessRules(int SessionIdleMinutes, int SessionMaxHours, int MaxFailedAttempts, int LockoutMinutes);

/// <summary>Who is behind a session.</summary>
public sealed record AccessIdentity(string Account, string DisplayName, Guid SessionId, DateTimeOffset ExpiresAt);

/// <summary>A successful sign-in: the session token, and what its holder should know about earlier sign-ins.</summary>
public sealed record AccessSignIn(string Token, AccessIdentity Identity, DateTimeOffset? PreviousSignInAt, int FailedAttemptsSincePrevious);

/// <summary>
/// Signs people in with a password and a code from their authenticator app, and recognises their sessions. Reviewers and merchants
/// sign in the same way; who has an account, and under which rules, is what the derived classes say.
/// <list type="bullet">
/// <item>Every failure looks the same to the caller (unknown name, wrong password or code, a reused code, a paused
/// sign-in), takes about as long, and is logged. After <see cref="AccessRules.MaxFailedAttempts"/> failures in
/// a row, sign-in pauses for <see cref="AccessRules.LockoutMinutes"/>.</item>
/// <item>A session token is 256 random bits; only its SHA-256 is stored. A session ends when its holder signs out,
/// after <see cref="AccessRules.SessionIdleMinutes"/> without use, after <see cref="AccessRules.SessionMaxHours"/>, or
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
    private const int HistoryScanned = 100;
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    // Checked against when the name is unknown, so that takes as long as a real check.
    private static readonly Lazy<string> DecoyHash = new(() => PasswordHashing.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(16))));

    protected abstract AccessRules Rules { get; }

    /// <summary>The account that signs in with <paramref name="name"/> (in lowercase); null when nobody does.</summary>
    protected abstract Task<AccessAccount?> FindAccountAsync(string name, CancellationToken cancellationToken);

    /// <summary>Null for any failure, deliberately without saying which part was wrong.</summary>
    public async Task<AccessSignIn?> SignInAsync(string? name, string? password, string? code, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var account = string.IsNullOrWhiteSpace(name) ? null : await FindAccountAsync(name.Trim().ToLowerInvariant(), cancellationToken);
        if (account is null)
        {
            PasswordHashing.Verify(password ?? string.Empty, DecoyHash.Value);

            // What was typed is not logged: it may be a password entered in the wrong field.
            LogUnknownAccount(logger, who);
            return null;
        }

        var guard = await store.GetGuardAsync(account.Name, cancellationToken);
        var passwordMatches = PasswordHashing.Verify(password ?? string.Empty, account.PasswordHash);
        var step = Totp.Match(Base32.TryDecode(account.AuthenticatorKey), code, now, guard.LastTotpStep);
        if (guard.IsLockedAt(now))
        {
            await store.RecordBlockedAsync(account.Name, now, cancellationToken);
            LogBlocked(logger, who, account.Name);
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

        var session = await store.FindSessionAsync(HashToken(token), cancellationToken);
        var now = time.GetUtcNow();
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
            await store.TouchSessionAsync(session.SessionId, now, cancellationToken);
        }

        return Identity(account, session);
    }

    public async Task SignOutAsync(AccessIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (await store.EndSessionAsync(identity.SessionId, time.GetUtcNow(), cancellationToken))
        {
            LogSignedOut(logger, who, identity.Account, identity.SessionId);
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
        var history = await store.ListEventsAsync(account.Name, HistoryScanned, cancellationToken);
        var token = tokenPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
        var session = new AccessSession(
            Guid.NewGuid(), HashToken(token), account.Name, Fingerprint(account), now, now, now.AddHours(Rules.SessionMaxHours), EndedAt: null);
        if (!await store.OpenSessionAsync(session, totpStep, cancellationToken))
        {
            return null;
        }

        LogSignedIn(logger, who, account.Name, session.SessionId);
        var previous = history.FirstOrDefault(entry => entry.Kind == AccessEventKind.SignedIn);
        var failedSince = history
            .TakeWhile(entry => entry.Kind != AccessEventKind.SignedIn)
            .Count(entry => entry.Kind is AccessEventKind.SignInFailed or AccessEventKind.SignInBlocked);
        return new AccessSignIn(token, Identity(account, session), previous?.OccurredAt, failedSince);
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
        if (await store.RecordFailureAsync(account, now, rules.MaxFailedAttempts, now.AddMinutes(rules.LockoutMinutes), cancellationToken))
        {
            LogLockedOut(logger, who, account, rules.MaxFailedAttempts, rules.LockoutMinutes);
        }
        else
        {
            LogFailed(logger, who, account);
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
