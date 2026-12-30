using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// Staff see the passport and visa that people with a wallet sent, decide about them, and can freeze a wallet. Every change needs a reason
/// and is kept in the person's history. They see what people do with cards too, but cannot move anybody's money, and cannot lift a freeze that
/// the person made.
/// </summary>
public static class WalletReviewEndpoints
{
    public static IEndpointRouteBuilder MapWalletReviewEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var wallets = app.MapGroup("/v1/review/wallets")
            .RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>().WithAnswersNotKept();
        wallets.MapGet("/card-money", (WalletReviewView view, CancellationToken ct) => view.ListCardMoneyOnItsWayAsync(ct));
        var people = wallets.MapGroup("/people");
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

/// <summary>What staff are shown of people's money.</summary>
public sealed class WalletReviewView(
    WalletService wallets, ITopUpStore topUps, ISendBackStore sendBacks, IOptions<AlertOptions> alerts, TimeProvider time)
{
    /// <summary>The most staff are shown of what somebody did with cards, the last first.</summary>
    public const int MostOfOnePerson = 50;

    /// <summary>The most staff are shown of everybody's card money on its way, what has waited longest first.</summary>
    public const int MostOnItsWay = 200;

    /// <summary>A person after whatever was done to them, with what is in their wallet and what they did with cards.</summary>
    public async Task<ReviewWalletPersonResponse> ShowAsync(Task<WalletHolder> person, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        var holder = await person;
        var wallet = await wallets.GetAsync(holder.WalletId, cancellationToken);
        var added = await topUps.ListLatestAsync(holder.WalletId, MostOfOnePerson, cancellationToken);
        var sentBack = await sendBacks.ListLatestAsync(holder.WalletId, MostOfOnePerson, cancellationToken);
        var now = time.GetUtcNow();
        return ReviewWalletPersonResponse.From(
            holder,
            wallet.Balances,
            [.. Shown(added, sentBack, now).OrderByDescending(money => money.AskedAt).Take(MostOfOnePerson)],
            now);
    }

    /// <summary>
    /// The card money of everybody that is on its way, whatever has waited longest first. The gateway brings all of it to an end by itself, so there is
    /// something here for more than a moment only when it cannot.
    /// </summary>
    public async Task<IReadOnlyList<ReviewCardMoneyResponse>> ListCardMoneyOnItsWayAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var adding = await topUps.ListUnfinishedAsync(now, MostOnItsWay, cancellationToken);
        var goingBack = await sendBacks.ListUnfinishedAsync(now, MostOnItsWay, cancellationToken);
        return [.. Shown(adding, goingBack, now).OrderBy(money => money.Since).Take(MostOnItsWay)];
    }

    private IEnumerable<ReviewCardMoneyResponse> Shown(IEnumerable<TopUp> added, IEnumerable<SendBack> sentBack, DateTimeOffset now) =>
        added.Select(topUp => ReviewCardMoneyResponse.From(topUp, now, alerts.Value))
            .Concat(sentBack.Select(sendBack => ReviewCardMoneyResponse.From(sendBack, now, alerts.Value)));
}
