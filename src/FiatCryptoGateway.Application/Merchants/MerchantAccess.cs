using System.Buffers.Text;
using System.Security.Cryptography;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>The merchants' sign-in state, sessions and sign-in log.</summary>
public interface IMerchantAccessStore : IAccessStore;

/// <summary>What a merchant signs in with, and the name it is known by.</summary>
public sealed record MerchantSignInOwner(string Name, MerchantSignIn SignIn);

/// <summary>What the kept secrets of merchants are for (<see cref="SecretProtector"/>): each belongs to one merchant.</summary>
public static class MerchantSecrets
{
    public static string Authenticator(string clientId) => $"merchant-authenticator:{clientId}";

    /// <summary>What the merchant's notifications are signed with.</summary>
    public static string Webhook(string clientId) => $"merchant-webhook:{clientId}";
}

/// <summary>What someone who opens an invitation needs to set up the merchant's sign-in.</summary>
/// <param name="ClientId">What the merchant signs in with, besides the password and the code.</param>
/// <param name="Name">The merchant's name, so that whoever opened the link sees that it is theirs.</param>
/// <param name="ExpiresAt">Until when the link works.</param>
/// <param name="ReplacesSignIn">Whether the merchant has a sign-in, which stops working once this one is set.</param>
/// <param name="AuthenticatorKey">A new key for the authenticator app. It is made for whoever is looking and kept nowhere until they send it back.</param>
/// <param name="AuthenticatorLink">The same key as a link, for a QR code.</param>
public sealed record InvitedMerchant(
    string ClientId, string Name, DateTimeOffset ExpiresAt, bool ReplacesSignIn, string AuthenticatorKey, string AuthenticatorLink);

/// <summary>
/// The merchants' own sign-in (see <see cref="AuthenticatorAccessService"/>): the merchant's ID, a password and a code from an authenticator app. It
/// starts with an invitation, a link that staff make and pass on. Whoever opens the link first sets the password and the
/// authenticator, so staff never know either, and must send it where only the merchant reads it. Each merchant has one sign-in.
/// <para>
/// Anyone on the internet can try to sign in here, and a merchant's ID is no secret. So wrong passwords are counted, and never pause a
/// merchant's sign-in. Wrong codes after the right password do: they take someone who knows the password.
/// </para>
/// </summary>
public sealed partial class MerchantAccessService(
    IMerchantAccessStore access,
    IMerchantStore merchants,
    MerchantRegistry registry,
    SecretProtector secrets,
    IOptions<MerchantAccessOptions> options,
    IOptions<CheckoutOptions> pages,
    TimeProvider time,
    ILogger<MerchantAccessService> logger)
    : AuthenticatorAccessService("Merchant", TokenPrefix, access, time, logger)
{
    public const string TokenPrefix = "mcs_";
    public const string InvitationPrefix = "mci_";

    /// <summary>What an authenticator app calls the gateway, next to the merchant's ID.</summary>
    public const string Issuer = "Gateway sandbox";

    private const int InvitationBytes = 32;
    private static readonly int InvitationLength = InvitationPrefix.Length + Base64Url.GetEncodedLength(InvitationBytes);

    protected override AccessOptions Rules => options.Value;

    protected override bool WrongPasswordsPause => false;

    public static bool IsSessionToken(string? token) => HasPrefix(token, TokenPrefix);

    /// <summary>
    /// Makes the link with which the merchant sets up its sign-in. The link is returned here and kept nowhere. What makes it work comes
    /// after the '#', which a browser does not send, so that it is in no server's log.
    /// </summary>
    public async Task<(Merchant Merchant, Uri Link)> InviteAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken)
    {
        // Before the link is made, so that nobody opens one that could not be used. A merchant there is none of is the first thing to say.
        await registry.GetAsync(clientId, cancellationToken);
        secrets.RequireKey();
        var token = InvitationPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(InvitationBytes));
        var merchant = await registry.InviteAsync(
            clientId, MerchantApiKeys.Hash(token), TimeSpan.FromDays(options.Value.InvitationDays), reviewer, reason, cancellationToken);
        return (merchant, pages.Value.PublicPage($"merchant#invitation={token}"));
    }

    /// <summary>
    /// What setting up the sign-in needs, for whoever has the link. It can be opened again until it is used. The authenticator key is
    /// another one each time: someone who only looked, staff included, knows nothing about the key that is set in the end.
    /// </summary>
    public async Task<InvitedMerchant> OpenInvitationAsync(string? token, CancellationToken cancellationToken)
    {
        var merchant = await FindInvitedAsync(token, cancellationToken);
        var key = Totp.NewSecret();
        return new InvitedMerchant(
            merchant.ClientId,
            merchant.Details.Name,
            merchant.Invitation!.ExpiresAt,
            merchant.SignIn is not null,
            key,
            Totp.SetupLink(Issuer, merchant.ClientId, key));
    }

    /// <summary>
    /// Sets the merchant's sign-in and signs it in. The code proves that the authenticator app has the key, so nobody ends up with a
    /// sign-in they cannot use. The link is used up, and what the merchant signed in with before, and every session of it, ends.
    /// </summary>
    public async Task<AccessSignIn> AcceptInvitationAsync(
        string? token, string? password, string? authenticatorKey, string? code, CancellationToken cancellationToken)
    {
        var merchant = await FindInvitedAsync(token, cancellationToken);
        if (!PasswordHashing.IsAllowedPassword(password))
        {
            throw new GatewayRuleException(
                "PASSWORD_NOT_ALLOWED",
                $"Choose a password of {PasswordHashing.MinimumPasswordLength} to {PasswordHashing.MaximumPasswordLength} characters.");
        }

        if (Base32.TryDecode(authenticatorKey) is not { Length: Totp.SecretBytes } secret)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "Send back the authenticatorKey that came with the invitation.");
        }

        var now = Time.GetUtcNow();
        if (Totp.Match(secret, code, now, lastUsedStep: 0) is not { } step)
        {
            throw new GatewayRuleException(
                "CODE_NOT_VALID",
                "That is not the current code for this key. Wait for the next code, and check that your phone sets its time automatically.");
        }

        var key = Base32.Encode(secret);
        var account = new AuthenticatorAccount(merchant.ClientId, merchant.Details.Name, PasswordHashing.Hash(password!), key);
        await registry.SetSignInAsync(
            account.Name, MerchantApiKeys.Hash(token!), account.PasswordHash, secrets.Protect(key, MerchantSecrets.Authenticator(account.Name)), cancellationToken);
        await Store.StartAfreshAsync(account.Name, cancellationToken);
        return await OpenSessionAsync(account, step, now, cancellationToken)
            ?? throw new GatewayRuleException("SIGN_IN_AGAIN", "Your sign-in is set. Sign in with it, using the next code from your authenticator app.");
    }

    protected override async Task<AuthenticatorAccount?> FindAuthenticatorAccountAsync(string name, CancellationToken cancellationToken)
    {
        if (!MerchantIds.IsValid(name) || await merchants.FindSignInAsync(name, cancellationToken) is not { } found)
        {
            return null;
        }

        try
        {
            var key = secrets.Reveal(found.SignIn.AuthenticatorKey, MerchantSecrets.Authenticator(name));
            return new AuthenticatorAccount(name, found.Name, found.SignIn.PasswordHash, key);
        }
        catch (SecretUnreadableException exception)
        {
            LogUnreadable(Logger, name, exception.Message);
            return null;
        }
    }

    private async Task<Merchant> FindInvitedAsync(string? token, CancellationToken cancellationToken)
    {
        if (HasPrefix(token, InvitationPrefix) && token!.Length == InvitationLength &&
            await merchants.FindInvitedAsync(MerchantApiKeys.Hash(token), cancellationToken) is { } clientId &&
            await merchants.FindAsync(clientId, cancellationToken) is { Invitation: { } invitation } merchant &&
            invitation.TokenSha256 == MerchantApiKeys.Hash(token) && invitation.IsOpenAt(Time.GetUtcNow()))
        {
            return merchant;
        }

        throw Merchant.InvitationNotValid();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Merchant {ClientId} cannot sign in. {Problem}")]
    private static partial void LogUnreadable(ILogger logger, string clientId, string problem);
}
