using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Auth;

/// <summary>
/// Authenticates the session someone opened by signing in with a password and an authenticator code. The session is checked on every
/// request, so signing out, idling or a changed account ends it at once.
/// </summary>
public abstract class SessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AccessService access, string role)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SessionClaim = "session";
    public const string ExpiresClaim = "session_expires";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (await access.AuthenticateAsync(GatewayAuthentication.BearerToken(Request), Context.RequestAborted) is not { } person)
        {
            return AuthenticateResult.Fail("The session has ended.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ApiKeyAuthenticationHandler.ClientIdClaim, person.Account),
                new Claim(ClaimTypes.Role, role),
                new Claim(ClaimTypes.Name, person.DisplayName),
                new Claim(SessionClaim, person.SessionId.ToString()),
                new Claim(ExpiresClaim, person.ExpiresAt.ToString("O", CultureInfo.InvariantCulture)),
            ],
            Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}

/// <summary><c>Authorization: Bearer rvs_…</c>: a reviewer.</summary>
public sealed class ReviewerSessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ReviewerAccessService access)
    : SessionAuthenticationHandler(options, logger, encoder, access, ApiPolicies.Reviewer)
{
    public const string SchemeName = "ReviewerSession";
}

/// <summary>
/// <c>Authorization: Bearer mcs_…</c>: a person who signed in for a merchant. It is another role than the merchant's API key has. A person
/// manages the account and never takes a payment; a key takes payments and never touches the account's keys, notifications or sign-in, so
/// that one that got out cannot make another. Looking after what was paid (refunds, disputes, where the merchant is paid) is for both.
/// </summary>
public sealed class MerchantSessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, MerchantAccessService access)
    : SessionAuthenticationHandler(options, logger, encoder, access, ApiPolicies.MerchantSession)
{
    public const string SchemeName = "MerchantSession";
}

/// <summary>Chooses how a request is authenticated: the session of a reviewer, a merchant or a person with a wallet, or else a merchant's API key.</summary>
public static class GatewayAuthentication
{
    public const string Scheme = "Gateway";

    public static string SchemeFor(HttpRequest request)
    {
        var token = BearerToken(request);
        return ReviewerAccessService.IsSessionToken(token) ? ReviewerSessionAuthenticationHandler.SchemeName
            : MerchantAccessService.IsSessionToken(token) ? MerchantSessionAuthenticationHandler.SchemeName
            : WalletAccessService.IsSessionToken(token) ? WalletSessionAuthenticationHandler.SchemeName
            : ApiKeyAuthenticationHandler.SchemeName;
    }

    public static string? BearerToken(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        const string prefix = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith(prefix, StringComparison.Ordinal) ? header[prefix.Length..].Trim() : null;
    }

    /// <summary>The person behind a request authorised with the Reviewer or the MerchantSession policy.</summary>
    public static AccessIdentity GetSession(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new AccessIdentity(
            user.GetClientId(),
            user.FindFirstValue(ClaimTypes.Name) ?? user.GetClientId(),
            Guid.Parse(user.FindFirstValue(SessionAuthenticationHandler.SessionClaim)
                ?? throw new InvalidOperationException("Only someone who signed in has a session.")),
            DateTimeOffset.Parse(user.FindFirstValue(SessionAuthenticationHandler.ExpiresClaim)!, CultureInfo.InvariantCulture));
    }
}
