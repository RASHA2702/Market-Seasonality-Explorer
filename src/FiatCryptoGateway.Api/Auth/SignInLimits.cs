using System.Threading.RateLimiting;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Auth;

/// <summary>
/// What keeps guessing slow, keeps the checking of passwords from loading the server, and keeps one address from filling the sandbox with
/// movements of test money or trying out cards.
/// </summary>
public static class SignInLimits
{
    public const string Reviewer = "reviewer-sign-in";
    public const string Merchant = "merchant-sign-in";
    public const string Wallet = "sandbox-wallet";
    public const string WalletSignIn = "wallet-sign-in";

    /// <summary>
    /// Limits requests per network address: sign-ins before any password is checked, and movements of money in wallets with the steps to add some
    /// by card. Behind a proxy that is not trusted to say who is asking, every request shares the proxy's address; limit at the proxy too.
    /// </summary>
    public static IServiceCollection AddSignInLimits(this IServiceCollection services)
    {
        services.AddSingleton(_ => new PublicPasswordChecks(atOnce: Math.Max(1, Environment.ProcessorCount / 2), waiting: 16));
        return services.AddRateLimiter(limiter =>
        {
            limiter.AddPolicy(Reviewer, http => PerAddress<ReviewerAccessOptions>(http, options => options.SignInAttemptsPerMinute));
            limiter.AddPolicy(Merchant, http => PerAddress<MerchantAccessOptions>(http, options => options.SignInAttemptsPerMinute));
            limiter.AddPolicy(Wallet, http => PerAddress<WalletOptions>(http, options => options.SandboxRequestsPerMinute));
            limiter.AddPolicy(WalletSignIn, http => PerAddress<WalletAccessOptions>(http, options => options.SignInAttemptsPerMinute));
            limiter.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.Headers.RetryAfter = "60";
                var policy = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new ErrorResponse(policy is Wallet or WalletSignIn
                        ? new ErrorDetail("TOO_MANY_REQUESTS", "Too many requests from this address. Wait a minute and try again.")
                        : new ErrorDetail("TOO_MANY_ATTEMPTS", "Too many sign-in attempts from this address. Wait a minute and try again.")),
                    cancellationToken);
            };
        });
    }

    private static RateLimitPartition<string> PerAddress<TOptions>(HttpContext http, Func<TOptions, int> permitsPerMinute)
        where TOptions : class =>
        RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute(http.RequestServices.GetRequiredService<IOptions<TOptions>>().Value),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
}

/// <summary>
/// Checking a password takes a processor a good part of a second, on purpose. Anyone on the internet can ask for it where merchants and
/// people with a wallet sign in, from as many addresses as they have. So only <paramref name="atOnce"/> are checked there at once, which
/// leaves room for payments; <paramref name="waiting"/> more wait for their turn, and the others are told to try again.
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
