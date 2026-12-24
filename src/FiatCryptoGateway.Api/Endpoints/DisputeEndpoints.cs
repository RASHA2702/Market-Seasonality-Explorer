using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// A merchant sees the disputes card networks opened on its payments, answers each with its evidence or accepts it. In the
/// sandbox, a merchant can also have the simulated card network open one and rule on it, to see what happens when a customer's
/// bank disputes a payment.
/// </summary>
public static class DisputeEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>What a reviewer is shown: the disputes still going (up to this many), and the latest ones that ended (<see cref="ReviewEndedLimit"/>).</summary>
    public const int ReviewOngoingLimit = 500;
    public const int ReviewEndedLimit = 50;

    public static IEndpointRouteBuilder MapDisputeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/disputes", List);
        api.MapGet("/disputes/{disputeId:guid}", Get);
        api.MapGet("/orders/{orderId:guid}/disputes", ListForOrder);
        api.MapPost("/disputes/{disputeId:guid}/evidence", Answer);
        api.MapPost("/disputes/{disputeId:guid}/accept", Accept);

        // The compliance officer's view of every merchant's disputes. Reviewers only watch: the merchant answers, the network rules.
        var review = app.MapGroup("/v1/review/disputes").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet(string.Empty, ListOngoingForReview);
        review.MapGet("/ended", ListEndedForReview);
        review.MapGet("/{disputeId:guid}", GetForReview);
        review.MapGet("/{disputeId:guid}/webhooks", GetWebhookDeliveries);

        // The card network's side, simulated while no real network is connected.
        var sandbox = app.MapGroup("/v1/sandbox").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        sandbox.MapPost("/orders/{orderId:guid}/dispute", Simulate);
        sandbox.MapPost("/disputes/{disputeId:guid}/decide", Decide);
        return app;
    }

    /// <summary>The merchant's disputes, newest first: <paramref name="limit"/> of them (50 unless asked, 1 to 200).</summary>
    internal static async Task<IEnumerable<DisputeResponse>> List(int? limit, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        (await disputes.ListAsync(user.GetClientId(), Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit), cancellationToken)).Select(DisputeResponse.From);

    private static async Task<DisputeResponse> Get(Guid disputeId, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        DisputeResponse.From(await disputes.GetAsync(user.GetClientId(), disputeId, cancellationToken));

    private static async Task<IEnumerable<DisputeResponse>> ListForOrder(
        Guid orderId, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        (await disputes.ListForOrderAsync(user.GetClientId(), orderId, cancellationToken)).Select(DisputeResponse.From);

    /// <summary>The disputes still going, of every merchant: those the merchant may still answer and those the network is deciding, the nearest deadline first.</summary>
    private static async Task<IEnumerable<ReviewDisputeResponse>> ListOngoingForReview(
        CardDisputeService disputes, MerchantDirectory merchants, TimeProvider time, CancellationToken cancellationToken) =>
        await ForReviewAsync(await disputes.ListOngoingAsync(ReviewOngoingLimit, cancellationToken), merchants, time.GetUtcNow(), cancellationToken);

    /// <summary>The latest disputes that ended (won or lost), of every merchant, the one that ended last first.</summary>
    private static async Task<IEnumerable<ReviewDisputeResponse>> ListEndedForReview(
        CardDisputeService disputes, MerchantDirectory merchants, TimeProvider time, CancellationToken cancellationToken) =>
        await ForReviewAsync(await disputes.ListEndedAsync(ReviewEndedLimit, cancellationToken), merchants, time.GetUtcNow(), cancellationToken);

    private static async Task<IEnumerable<ReviewDisputeResponse>> ForReviewAsync(
        IReadOnlyList<CardDispute> found, MerchantDirectory merchants, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var names = await merchants.NamesAsync(found.Select(dispute => dispute.ClientId), cancellationToken);
        return found.Select(dispute => ReviewDisputeResponse.From(dispute, names[dispute.ClientId], now));
    }

    private static async Task<ReviewDisputeResponse> GetForReview(
        Guid disputeId, CardDisputeService disputes, MerchantDirectory merchants, TimeProvider time, CancellationToken cancellationToken)
    {
        var dispute = await disputes.GetForReviewAsync(disputeId, cancellationToken);
        return ReviewDisputeResponse.From(dispute, await merchants.NameAsync(dispute.ClientId, cancellationToken), time.GetUtcNow());
    }

    /// <summary>How each notification to the merchant about the dispute went.</summary>
    private static async Task<IEnumerable<WebhookDeliveryResponse>> GetWebhookDeliveries(
        Guid disputeId, CardDisputeService disputes, IOutbox outbox, CancellationToken cancellationToken)
    {
        await disputes.GetForReviewAsync(disputeId, cancellationToken); // 404 for an unknown dispute
        return (await outbox.ListForAggregateAsync(disputeId, cancellationToken)).Select(WebhookDeliveryResponse.From);
    }

    /// <summary>
    /// The merchant answers the dispute with its evidence, in its own words, before the network's deadline. The same answer sent
    /// again is the same answer; a different one is refused, because an answer is final.
    /// </summary>
    internal static async Task<DisputeResponse> Answer(
        Guid disputeId, AnswerDisputeRequest? request, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        DisputeResponse.From(await disputes.AnswerAsync(user.GetClientId(), disputeId, request?.Text, cancellationToken));

    /// <summary>The merchant does not contest the dispute, which is lost at once. Accepting again changes nothing.</summary>
    internal static async Task<DisputeResponse> Accept(Guid disputeId, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        DisputeResponse.From(await disputes.AcceptAsync(user.GetClientId(), disputeId, cancellationToken));

    /// <summary>
    /// The simulated card network rules on the dispute and tells the gateway, as a real network would: for the merchant (only
    /// once the merchant has answered) or against it. Asking again for the way the dispute already ended gives the dispute.
    /// </summary>
    private static async Task<DisputeResponse> Decide(
        Guid disputeId, DecideDisputeRequest? request, ClaimsPrincipal user, SandboxDisputeSimulator network, CancellationToken cancellationToken)
    {
        var outcome = ParseOutcome(request?.Outcome);
        return DisputeResponse.From(await network.DecideAsync(user.GetClientId(), disputeId, outcome, cancellationToken));
    }

    /// <summary>
    /// The simulated card network disputes the order's card payment, takes the money back and tells the gateway, as a real
    /// network would. Asking again gives the same dispute: a network disputes a payment once.
    /// </summary>
    private static async Task<DisputeResponse> Simulate(
        Guid orderId,
        SimulateDisputeRequest? request,
        ClaimsPrincipal user,
        SandboxDisputeSimulator network,
        CancellationToken cancellationToken)
    {
        var reason = ParseReason(request?.Reason);
        var dispute = await network.OpenAsync(user.GetClientId(), orderId, request?.Amount, reason, cancellationToken);
        return DisputeResponse.From(dispute);
    }

    private static CardDisputeReason ParseReason(string? text) =>
        text is null ? CardDisputeReason.Fraud : EnumNames.Parse<CardDisputeReason>("reason", text);

    private static CardDisputeOutcome ParseOutcome(string? text) => EnumNames.Parse<CardDisputeOutcome>("outcome", text ?? string.Empty);

}
