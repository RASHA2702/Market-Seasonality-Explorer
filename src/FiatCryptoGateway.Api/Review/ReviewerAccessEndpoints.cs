using System.Globalization;
using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Reviewers;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Review;

/// <summary>Reviewers sign in with a username, a password and a code from their authenticator app, and sign out.</summary>
public static class ReviewerAccessEndpoints
{
    public static IEndpointRouteBuilder MapReviewerAccess(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/v1/review/sign-in", SignIn).AllowAnonymous().RequireRateLimiting(SignInLimits.Reviewer);
        app.MapPost("/v1/review/sign-out", SignOut).RequireAuthorization(ApiPolicies.Reviewer);
        return app;
    }

    private static async Task<IResult> SignIn(
        ReviewerSignInRequest? request,
        HttpContext http,
        ReviewerAccessService access,
        IOptions<ReviewerAccessOptions> options,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var settings = options.Value;
        var signIn = await access.SignInAsync(request?.Username, request?.Password, request?.Code, cancellationToken);
        if (signIn is null)
        {
            return Results.Json(
                new ErrorResponse(new ErrorDetail(
                    "SIGN_IN_FAILED",
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Sign-in failed. Check your username, your password and the current code from your authenticator app. " +
                        $"After {settings.MaxFailedAttempts} failed attempts in a row, sign-in pauses for {settings.LockoutMinutes} minutes."))),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return Results.Ok(new ReviewerSignInResponse(
            signIn.Token,
            signIn.Identity.ExpiresAt,
            settings.SessionIdleMinutes,
            new ReviewerResponse(signIn.Identity.Account, signIn.Identity.DisplayName),
            signIn.History.PreviousSignInAt,
            signIn.History.FailedAttempts));
    }

    private static async Task<IResult> SignOut(ClaimsPrincipal user, ReviewerAccessService access, CancellationToken cancellationToken)
    {
        await access.SignOutAsync(user.GetSession(), cancellationToken);
        return Results.NoContent();
    }
}
