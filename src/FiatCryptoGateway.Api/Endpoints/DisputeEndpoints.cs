using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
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

    public static IEndpointRouteBuilder MapDisputeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/disputes", List);
        api.MapGet("/disputes/{disputeId:guid}", Get);
        api.MapGet("/orders/{orderId:guid}/disputes", ListForOrder);
        api.MapPost("/disputes/{disputeId:guid}/evidence", Answer);
        api.MapPost("/disputes/{disputeId:guid}/accept", Accept);

        // The card network's side, simulated while no real network is connected.
        var sandbox = app.MapGroup("/v1/sandbox").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        sandbox.MapPost("/orders/{orderId:guid}/dispute", Simulate);
        sandbox.MapPost("/disputes/{disputeId:guid}/decide", Decide);
        return app;
    }

    /// <summary>The merchant's disputes, newest first: <paramref name="limit"/> of them (50 unless asked, 1 to 200).</summary>
    private static async Task<IEnumerable<DisputeResponse>> List(int? limit, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        (await disputes.ListAsync(user.GetClientId(), Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit), cancellationToken)).Select(DisputeResponse.From);

    private static async Task<DisputeResponse> Get(Guid disputeId, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        DisputeResponse.From(await disputes.GetAsync(user.GetClientId(), disputeId, cancellationToken));

    private static async Task<IEnumerable<DisputeResponse>> ListForOrder(
        Guid orderId, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        (await disputes.ListForOrderAsync(user.GetClientId(), orderId, cancellationToken)).Select(DisputeResponse.From);

    /// <summary>
    /// The merchant answers the dispute with its evidence, in its own words, before the network's deadline. The same answer sent
    /// again is the same answer; a different one is refused, because an answer is final.
    /// </summary>
    private static async Task<DisputeResponse> Answer(
        Guid disputeId, AnswerDisputeRequest? request, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
        DisputeResponse.From(await disputes.AnswerAsync(user.GetClientId(), disputeId, request?.Text, cancellationToken));

    /// <summary>The merchant does not contest the dispute, which is lost at once. Accepting again changes nothing.</summary>
    private static async Task<DisputeResponse> Accept(Guid disputeId, ClaimsPrincipal user, CardDisputeService disputes, CancellationToken cancellationToken) =>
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
        text is null ? CardDisputeReason.Fraud : ParseName<CardDisputeReason>("reason", text);

    private static CardDisputeOutcome ParseOutcome(string? text) => ParseName<CardDisputeOutcome>("outcome", text ?? string.Empty);

    /// <summary>One of the enumeration's names, in any case and with or without spaces around it, and nothing else.</summary>
    private static T ParseName<T>(string field, string text)
        where T : struct, Enum
    {
        // By name only: Enum.TryParse would also take numbers and lists of names.
        var named = Enum.GetValues<T>().Where(value => string.Equals(value.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count == 1
            ? named[0]
            : throw new GatewayRuleException(
                "INVALID_REQUEST", $"{field} must be one of {string.Join(", ", Enum.GetNames<T>().Select(name => $"\"{name}\""))}.");
    }
}
