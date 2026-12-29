using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Access;

/// <summary>Someone who signs in with a password and an authenticator app, and what both are checked against.</summary>
/// <param name="Name">What they sign in as.</param>
/// <param name="DisplayName">What the page calls them.</param>
/// <param name="PasswordHash">See <see cref="PasswordHashing"/>. The password itself is never kept.</param>
/// <param name="AuthenticatorKey">The base32 key their authenticator app holds.</param>
public sealed record AuthenticatorAccount(string Name, string DisplayName, string PasswordHash, string AuthenticatorKey)
    : AccessAccount(Name, DisplayName, PasswordHash + "\n" + AuthenticatorKey);

/// <summary>
/// Signs people in with a password and a code from their authenticator app. Reviewers and merchants sign in the same way.
/// <para>
/// Every failure looks the same to the caller (unknown name, wrong password or code, a reused code, a paused sign-in), takes about as long,
/// and is logged. Whether a wrong password leads to a pause is up to <see cref="WrongPasswordsPause"/>.
/// </para>
/// </summary>
/// <param name="who">What the log calls these people, such as "Reviewer".</param>
/// <param name="tokenPrefix">What their session tokens start with, so that one kind is never taken for the other.</param>
/// <param name="store">Their sign-in state and sessions, kept apart from everyone else's.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">Where sign-ins and failures are logged.</param>
public abstract class AuthenticatorAccessService(string who, string tokenPrefix, IAccessStore store, TimeProvider time, ILogger logger)
    : AccessService(who, tokenPrefix, store, time, logger)
{
    /// <summary>
    /// Whether wrong passwords lead to a pause. Not where anyone can reach the sign-in and learn the name of an account: by guessing,
    /// they could keep its owner out. A wrong code after the right password always leads to one.
    /// </summary>
    protected virtual bool WrongPasswordsPause => true;

    /// <summary>The account that signs in with <paramref name="name"/> (in lowercase); null when nobody does.</summary>
    protected abstract Task<AuthenticatorAccount?> FindAuthenticatorAccountAsync(string name, CancellationToken cancellationToken);

    protected sealed override async Task<AccessAccount?> FindAccountAsync(string name, CancellationToken cancellationToken) =>
        await FindAuthenticatorAccountAsync(name, cancellationToken);

    /// <summary>Null for any failure, deliberately without saying which part was wrong.</summary>
    public async Task<AccessSignIn?> SignInAsync(string? name, string? password, string? code, CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow();
        var account = string.IsNullOrWhiteSpace(name)
            ? null
            : await FindAuthenticatorAccountAsync(name.Trim().ToLowerInvariant(), cancellationToken);
        if (account is null)
        {
            IsPassword(password, hash: null);
            LogUnknown();
            return null;
        }

        var guard = await Store.GetGuardAsync(account.Name, cancellationToken);
        var passwordMatches = IsPassword(password, account.PasswordHash);
        var step = Totp.Match(Base32.TryDecode(account.AuthenticatorKey), code, now, guard.LastTotpStep);
        if (!passwordMatches && !WrongPasswordsPause)
        {
            await CountWrongPasswordAsync(account.Name, cancellationToken);
            return null;
        }

        if (await IsBlockedAsync(account.Name, guard, now, cancellationToken))
        {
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
}
