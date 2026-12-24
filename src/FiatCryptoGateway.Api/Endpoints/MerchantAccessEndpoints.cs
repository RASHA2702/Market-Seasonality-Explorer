using System.Globalization;
using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Merchants;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// A merchant sets up its sign-in with the link staff made, signs in with its ID, its password and a code from its authenticator app,
/// sees its account, and sets what is its own (<see cref="MerchantSettingsEndpoints"/>). Only merchants the gateway keeps itself have a
/// sign-in.
/// </summary>
public static class MerchantAccessEndpoints
{
    public static IEndpointRouteBuilder MapMerchantAccessEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Nothing here may be kept by a browser or a proxy: the answers hold tokens, authenticator keys and what is the merchant's own.
        var all = app.MapGroup("/v1/account").AddEndpointFilter<GatewayErrorFilter>().AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        var anyone = all.MapGroup(string.Empty).AllowAnonymous().RequireRateLimiting(SignInLimits.Merchant);
        anyone.MapPost("/sign-in", SignIn).AddEndpointFilter(PublicPasswordChecks.TakeTurnsAsync);
        anyone.MapPost("/invitation", OpenInvitation);
        anyone.MapPost("/invitation/accept", AcceptInvitation);

        var merchant = all.MapGroup(string.Empty).RequireAuthorization(ApiPolicies.MerchantSession);
        merchant.MapPost("/sign-out", SignOut);
        merchant.MapGet("/", Get);
        merchant.MapMerchantSettings();
        merchant.MapMerchantDashboard();
        return app;
    }

    private static async Task<IResult> SignIn(
        MerchantSignInRequest? request, MerchantAccessService access, IOptions<MerchantAccessOptions> options, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        return await access.SignInAsync(request?.ClientId, request?.Password, request?.Code, cancellationToken) is { } signIn
            ? Results.Ok(MerchantSignInResponse.From(signIn, settings.SessionIdleMinutes))
            : Results.Json(
                new ErrorResponse(new ErrorDetail(
                    "SIGN_IN_FAILED",
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Sign-in failed. Check your merchant ID, your password and the current code from your authenticator app. " +
                        $"After {settings.MaxFailedAttempts} wrong codes in a row, sign-in pauses for {settings.LockoutMinutes} minutes."))),
                statusCode: StatusCodes.Status401Unauthorized);
    }

    private static async Task<IResult> SignOut(ClaimsPrincipal user, MerchantAccessService access, CancellationToken cancellationToken)
    {
        await access.SignOutAsync(user.GetSession(), cancellationToken);
        return Results.NoContent();
    }

    private static async Task<MerchantInvitationResponse> OpenInvitation(
        MerchantInvitationRequest? request, MerchantAccessService access, CancellationToken cancellationToken) =>
        MerchantInvitationResponse.From(await access.OpenInvitationAsync(request?.Invitation, cancellationToken));

    private static async Task<MerchantSignInResponse> AcceptInvitation(
        AcceptMerchantInvitationRequest? request, MerchantAccessService access, IOptions<MerchantAccessOptions> options, CancellationToken cancellationToken) =>
        MerchantSignInResponse.From(
            await access.AcceptInvitationAsync(request?.Invitation, request?.Password, request?.AuthenticatorKey, request?.Code, cancellationToken),
            options.Value.SessionIdleMinutes);

    private static async Task<OwnMerchantResponse> Get(
        ClaimsPrincipal user, MerchantRegistry registry, MerchantTermsView terms, CancellationToken cancellationToken)
    {
        var merchant = await registry.GetAsync(user.GetClientId(), cancellationToken);
        var details = merchant.Details;
        return new OwnMerchantResponse(
            details.ClientId,
            details.Name,
            details.Status.ToString(),
            details.Tier.ToString(),
            details.OpenedAt,
            terms.Pricing(details.ClientId, details.Fees),
            terms.Schedule(details.Schedule),
            MerchantBusinessResponse.From(merchant.Business),
            MerchantWebhookResponse.From(merchant.Webhook),
            details.ReturnUrl);
    }
}
