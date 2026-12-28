using System.Security.Claims;
using System.Text.Encodings.Web;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Auth;

/// <summary>
/// <c>Authorization: Bearer wls_…</c>: the app of a person with a wallet. The session is checked on every request, so disconnecting the app
/// ends it at once. It has no client ID and a role of its own, so nothing that is a merchant's or a reviewer's opens with it, nor a wallet
/// with theirs.
/// </summary>
public sealed class WalletSessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, WalletService wallets)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "WalletSession";
    public const string WalletClaim = "wallet";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (await wallets.AuthenticateAsync(GatewayAuthentication.BearerToken(Request), Context.RequestAborted) is not { } holder)
        {
            return AuthenticateResult.Fail("The session has ended.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Role, ApiPolicies.WalletHolder),
                new Claim(WalletClaim, holder.WalletId.ToString()),
                new Claim(SessionAuthenticationHandler.SessionClaim, holder.SessionId.ToString()),
            ],
            Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}

public static class WalletHolderExtensions
{
    /// <summary>The wallet behind a request authorised with the WalletHolder policy.</summary>
    public static WalletIdentity GetWallet(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new WalletIdentity(
            Guid.Parse(user.FindFirstValue(WalletSessionAuthenticationHandler.WalletClaim)
                ?? throw new InvalidOperationException("Only a wallet's app has a wallet.")),
            Guid.Parse(user.FindFirstValue(SessionAuthenticationHandler.SessionClaim)!));
    }
}
