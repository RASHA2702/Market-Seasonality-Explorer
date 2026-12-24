using System.Threading.RateLimiting;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reviewers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Auth;

/// <summary>What keeps guessing slow, and keeps the checking of passwords from loading the server.</summary>
public static class SignInLimits
{
    public const string Reviewer = "reviewer-sign-in";
    public const string Merchant = "merchant-sign-in";

    /// <summary>
    /// Limits sign-in requests per network address, before any password is checked. Behind a proxy that is not trusted to say who is
    /// asking, every request shares the proxy's address; limit at the proxy too.
    /// </summary>
    public static IServiceCollection AddSignInLimits(this IServiceCollection services)
    {
        services.AddSingleton(_ => new PublicPasswordChecks(atOnce: Math.Max(1, Environment.ProcessorCount / 2), waiting: 16));
        return services.AddRateLimiter(limiter =>
        {
            limiter.AddPolicy(Reviewer, PerAddress<ReviewerAccessOptions>);
            limiter.AddPolicy(Merchant, PerAddress<MerchantAccessOptions>);
            limiter.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new ErrorResponse(new ErrorDetail("TOO_MANY_ATTEMPTS", "Too many sign-in attempts from this address. Wait a minute and try again.")),
                    cancellationToken);
            };
        });
    }

    private static RateLimitPartition<string> PerAddress<TOptions>(HttpContext http)
        where TOptions : AccessOptions =>
        RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = http.RequestServices.GetRequiredService<IOptions<TOptions>>().Value.SignInAttemptsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
}

/// <summary>
/// Checking a password takes a processor a good part of a second, on purpose. Anyone on the internet can ask for it on the merchants'
/// sign-in, from as many addresses as they have. So only <paramref name="atOnce"/> are checked there at once, which leaves room for
/// payments; <paramref name="waiting"/> more wait for their turn, and the others are told to try again.
/// </summary>
public sealed class PublicPasswordChecks(int atOnce, int waiting) : IDisposable
{
    private readonly ConcurrencyLimiter _turns = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = atOnce,
        QueueLimit = waiting,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });

    /// <summary>An endpoint filter: runs the endpoint when it is this request's turn.</summary>
    public static async ValueTask<object?> TakeTurnsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var http = context.HttpContext;
        using var turn = await http.RequestServices.GetRequiredService<PublicPasswordChecks>()._turns.AcquireAsync(1, http.RequestAborted);
        if (turn.IsAcquired)
        {
            return await next(context);
        }

        http.Response.Headers.RetryAfter = "10";
        return Results.Json(
            new ErrorResponse(new ErrorDetail("SIGN_IN_BUSY", "Too many people are signing in just now. Wait a few seconds and try again.")),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    public void Dispose() => _turns.Dispose();
}
