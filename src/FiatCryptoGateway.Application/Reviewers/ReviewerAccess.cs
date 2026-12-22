using FiatCryptoGateway.Application.Access;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Reviewers;

/// <summary>The reviewers' sign-in state, sessions and sign-in log.</summary>
public interface IReviewerAccessStore : IAccessStore;

/// <summary>Signs reviewers in (see <see cref="AccessService"/>). Their accounts are settings: <see cref="ReviewerAccessOptions"/>.</summary>
public sealed class ReviewerAccessService(
    IReviewerAccessStore store,
    IOptions<ReviewerAccessOptions> options,
    TimeProvider time,
    ILogger<ReviewerAccessService> logger)
    : AccessService("Reviewer", TokenPrefix, store, time, logger)
{
    public const string TokenPrefix = "rvs_";

    protected override AccessRules Rules =>
        new(options.Value.SessionIdleMinutes, options.Value.SessionMaxHours, options.Value.MaxFailedAttempts, options.Value.LockoutMinutes);

    public static bool IsSessionToken(string? token) => HasPrefix(token, TokenPrefix);

    protected override Task<AccessAccount?> FindAccountAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult(
            options.Value.Find(name) is { } reviewer
                ? new AccessAccount(reviewer.Username, ReviewerNames.DisplayNameOf(reviewer), reviewer.PasswordHash, reviewer.TotpSecret)
                : null);
}
