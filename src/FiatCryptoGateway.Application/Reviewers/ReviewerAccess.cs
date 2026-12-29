using FiatCryptoGateway.Application.Access;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Reviewers;

/// <summary>The reviewers' sign-in state, sessions and sign-in log.</summary>
public interface IReviewerAccessStore : IAccessStore;

/// <summary>Signs reviewers in (see <see cref="AuthenticatorAccessService"/>). Their accounts are settings: <see cref="ReviewerAccessOptions"/>.</summary>
public sealed class ReviewerAccessService(
    IReviewerAccessStore store,
    IOptions<ReviewerAccessOptions> options,
    TimeProvider time,
    ILogger<ReviewerAccessService> logger)
    : AuthenticatorAccessService("Reviewer", TokenPrefix, store, time, logger)
{
    public const string TokenPrefix = "rvs_";

    protected override AccessOptions Rules => options.Value;

    public static bool IsSessionToken(string? token) => HasPrefix(token, TokenPrefix);

    protected override Task<AuthenticatorAccount?> FindAuthenticatorAccountAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult(
            options.Value.Find(name) is { } reviewer
                ? new AuthenticatorAccount(reviewer.Username, ReviewerNames.DisplayNameOf(reviewer), reviewer.PasswordHash, reviewer.TotpSecret)
                : null);
}
