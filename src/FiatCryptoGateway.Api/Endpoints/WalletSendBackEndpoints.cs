using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// Sending what is left in a wallet back to the cards it came from. The app first asks what each card would get and shows that; its owner then
/// agrees to all of it. After any answer that got lost, the app agrees again, which does nothing twice, or asks how far it has got.
/// </summary>
public static class WalletSendBackEndpoints
{
    public static IEndpointRouteBuilder MapWalletSendBackEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var sendBacks = app.MapGroup("/v1/wallet/send-backs")
            .AddEndpointFilter<GatewayErrorFilter>()
            .WithAnswersNotKept()
            .RequireAuthorization(ApiPolicies.WalletHolder);
        sendBacks.MapPost(string.Empty, async (ClaimsPrincipal user, SendBackService service, CancellationToken ct) =>
            Results.Json(
                WalletSendBackResponse.From(await service.OfferAsync(user.GetWallet().WalletId, ct)), statusCode: StatusCodes.Status201Created))
            .RequireRateLimiting(SignInLimits.Wallet);
        sendBacks.MapGet("/{offerId:guid}", async (Guid offerId, ClaimsPrincipal user, SendBackService service, CancellationToken ct) =>
            WalletSendBackResponse.From(await service.GetAsync(user.GetWallet().WalletId, offerId, ct)));

        // What was agreed to is done to the end, also when the phone loses its connection meanwhile: so this is not given the request's own token.
        sendBacks.MapPost("/{offerId:guid}/confirm", async (Guid offerId, ClaimsPrincipal user, SendBackService service) =>
            WalletSendBackResponse.From(await service.ConfirmAsync(user.GetWallet().WalletId, offerId, CancellationToken.None)))
            .RequireRateLimiting(SignInLimits.Wallet);
        return app;
    }
}
