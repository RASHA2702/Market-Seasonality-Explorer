using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// Staff see the passport and visa that people with a wallet sent, decide about them, and can freeze a wallet. Every change needs a reason
/// and is kept in the person's history. They cannot move anybody's money, and cannot lift a freeze that the person made.
/// </summary>
public static class WalletReviewEndpoints
{
    public static IEndpointRouteBuilder MapWalletReviewEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var people = app.MapGroup("/v1/review/wallets/people")
            .RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>().WithAnswersNotKept();
        people.MapGet("/", async (WalletPeople all, TimeProvider time, CancellationToken ct) =>
            WalletPeopleResponse.From(await all.ListAsync(ct), time.GetUtcNow()));
        people.MapPost("/find", Find);
        people.MapGet("/{walletId:guid}", (Guid walletId, WalletPeople all, WalletReviewView view, CancellationToken ct) => view.ShowAsync(all.GetAsync(walletId, ct), ct));
        people.MapPost("/{walletId:guid}/papers/{checkId:guid}/approve", (Guid walletId, Guid checkId, ReasonRequest? request, ClaimsPrincipal user, WalletPeople all, WalletReviewView view, CancellationToken ct) =>
            view.ShowAsync(all.ApproveAsync(walletId, checkId, user.GetClientId(), request?.Reason, ct), ct));
        people.MapPost("/{walletId:guid}/papers/{checkId:guid}/reject", (Guid walletId, Guid checkId, ReasonRequest? request, ClaimsPrincipal user, WalletPeople all, WalletReviewView view, CancellationToken ct) =>
            view.ShowAsync(all.RejectAsync(walletId, checkId, user.GetClientId(), request?.Reason, ct), ct));
        people.MapPost("/{walletId:guid}/papers/{checkId:guid}/revoke", (Guid walletId, Guid checkId, ReasonRequest? request, ClaimsPrincipal user, WalletPeople all, WalletReviewView view, CancellationToken ct) =>
            view.ShowAsync(all.RevokeApprovalAsync(walletId, checkId, user.GetClientId(), request?.Reason, ct), ct));
        people.MapPost("/{walletId:guid}/freeze", (Guid walletId, ReasonRequest? request, ClaimsPrincipal user, WalletPeople all, WalletReviewView view, CancellationToken ct) =>
            view.ShowAsync(all.FreezeByStaffAsync(walletId, user.GetClientId(), request?.Reason, ct), ct));
        people.MapPost("/{walletId:guid}/unfreeze", (Guid walletId, ReasonRequest? request, ClaimsPrincipal user, WalletPeople all, WalletReviewView view, CancellationToken ct) =>
            view.ShowAsync(all.LiftFreezeByStaffAsync(walletId, user.GetClientId(), request?.Reason, ct), ct));
        return app;
    }

    /// <summary>Whoever signs in with an address. It comes in the body: servers and proxies write the URL of every request to their logs.</summary>
    private static async Task<ReviewWalletPersonResponse> Find(HttpContext http, WalletPeople all, WalletReviewView view, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<FindWalletPersonRequest>(http, cancellationToken);
        return await view.ShowAsync(all.GetByAddressAsync(request.Email, cancellationToken), cancellationToken);
    }
}

/// <summary>Shows staff a person after whatever was done to them, with what is in their wallet.</summary>
public sealed class WalletReviewView(WalletService wallets, TimeProvider time)
{
    public async Task<ReviewWalletPersonResponse> ShowAsync(Task<WalletHolder> person, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        var holder = await person;
        var wallet = await wallets.GetAsync(holder.WalletId, cancellationToken);
        return ReviewWalletPersonResponse.From(holder, wallet.Balances, time.GetUtcNow());
    }
}
