using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// The PIN that a person pays with, and the phones that open their wallet with it: a phone that is remembered keeps a secret, and that and the PIN
/// take the place of the password and the mailed code.
/// </summary>
public static class WalletPinEndpoints
{
    public static IEndpointRouteBuilder MapWalletPinEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var all = app.MapGroup("/v1/wallet").AddEndpointFilter<GatewayErrorFilter>().WithAnswersNotKept();
        all.MapPost("/phones/session", OpenOnPhone).AllowAnonymous().RequireRateLimiting(SignInLimits.WalletSignIn);

        var holder = all.MapGroup(string.Empty).RequireAuthorization(ApiPolicies.WalletHolder);
        holder.MapPut("/pin", ChoosePin).AddEndpointFilter(PublicPasswordChecks.TakeTurnsAsync).RequireRateLimiting(SignInLimits.WalletSignIn);
        holder.MapPost("/phones", RememberPhone);
        holder.MapDelete("/phones/{phoneId:guid}", ForgetPhone);
        return app;
    }

    private static async Task<WalletPersonResponse> ChoosePin(
        HttpContext http, WalletAccessService access, TimeProvider time, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletPinRequest>(http, cancellationToken);
        var holder = await access.ChoosePinAsync(http.User.GetWallet().WalletId, request.Password, request.Pin, cancellationToken);
        return WalletPersonResponse.From(holder, time.GetUtcNow());
    }

    private static async Task<IResult> RememberPhone(ClaimsPrincipal user, WalletAccessService access, CancellationToken cancellationToken)
    {
        var phone = await access.RememberPhoneAsync(user.GetWallet().WalletId, cancellationToken);
        return Results.Json(new WalletPhoneResponse(phone.PhoneId, phone.Secret), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ForgetPhone(
        Guid phoneId, ClaimsPrincipal user, WalletAccessService access, CancellationToken cancellationToken)
    {
        await access.ForgetPhoneAsync(user.GetWallet().WalletId, phoneId, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>A phone that is not remembered is told so with 401, whatever PIN came with it: then it takes the password and a mailed code.</summary>
    private static async Task<IResult> OpenOnPhone(
        HttpContext http,
        WalletAccessService access,
        WalletService wallets,
        WalletCardMoney cards,
        IOptions<WalletAccessOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletPhoneSignInRequest>(http, cancellationToken);
        if (await access.OpenOnPhoneAsync(request.Secret, request.Pin, cancellationToken) is not { } signIn)
        {
            return Results.Json(
                new ErrorResponse(new ErrorDetail("PHONE_NOT_KNOWN", "This phone no longer opens the wallet. Sign in with your password.")),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var wallet = await WalletEndpoints.ReadAsync(Guid.Parse(signIn.Identity.Account), wallets, cards, time, cancellationToken);
        return Results.Json(
            WalletSignedInResponse.From(signIn, options.Value.SessionIdleMinutes, wallet), statusCode: StatusCodes.Status201Created);
    }
}
