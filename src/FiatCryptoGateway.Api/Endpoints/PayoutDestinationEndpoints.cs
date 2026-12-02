using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>Where a merchant is paid in rupees: the bank accounts and UPI addresses it registers.</summary>
public static class PayoutDestinationEndpoints
{
    public static IEndpointRouteBuilder MapPayoutDestinationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/payout-destinations", List);
        api.MapPost("/payout-destinations", Register);
        api.MapPost("/payout-destinations/{destinationId:guid}/disable", Disable);

        // The compliance officer's queue and decisions on payout destinations, across all merchants. Reviewers only.
        var review = app.MapGroup("/v1/review/payout-destinations").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet(string.Empty, ListForReview);
        review.MapGet("/{destinationId:guid}", GetForReview);
        review.MapGet("/{destinationId:guid}/webhooks", GetWebhookDeliveries);
        review.MapPost("/{destinationId:guid}/approve", (Guid destinationId, ReasonRequest? request, ClaimsPrincipal user, PayoutDestinationService payouts, IOptions<ApiKeyOptions> merchants, TimeProvider time, CancellationToken ct) =>
            Decide(payouts.ApproveAsync(destinationId, user.GetClientId(), request?.Reason, ct), merchants.Value, time));
        review.MapPost("/{destinationId:guid}/reject", (Guid destinationId, ReasonRequest? request, ClaimsPrincipal user, PayoutDestinationService payouts, IOptions<ApiKeyOptions> merchants, TimeProvider time, CancellationToken ct) =>
            Decide(payouts.RejectAsync(destinationId, user.GetClientId(), request?.Reason, ct), merchants.Value, time));
        review.MapPost("/{destinationId:guid}/disable", (Guid destinationId, ReasonRequest? request, ClaimsPrincipal user, PayoutDestinationService payouts, IOptions<ApiKeyOptions> merchants, TimeProvider time, CancellationToken ct) =>
            Decide(payouts.DisableByReviewerAsync(destinationId, user.GetClientId(), request?.Reason, ct), merchants.Value, time));
        return app;
    }

    private static async Task<IEnumerable<ReviewPayoutDestinationResponse>> ListForReview(
        PayoutDestinationService payouts,
        IOptions<ApiKeyOptions> merchants,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return (await payouts.ListForReviewAsync(cancellationToken))
            .Select(destination => ReviewPayoutDestinationResponse.From(destination, MerchantName(merchants.Value, destination.ClientId), now));
    }

    private static async Task<ReviewPayoutDestinationResponse> GetForReview(
        Guid destinationId,
        PayoutDestinationService payouts,
        IOptions<ApiKeyOptions> merchants,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var destination = await payouts.GetForReviewAsync(destinationId, cancellationToken);
        return ReviewPayoutDestinationResponse.From(destination, MerchantName(merchants.Value, destination.ClientId), time.GetUtcNow());
    }

    private static async Task<IEnumerable<WebhookDeliveryResponse>> GetWebhookDeliveries(
        Guid destinationId,
        PayoutDestinationService payouts,
        IOutbox outbox,
        CancellationToken cancellationToken)
    {
        await payouts.GetForReviewAsync(destinationId, cancellationToken);              // 404 for an unknown destination
        return (await outbox.ListForAggregateAsync(destinationId, cancellationToken)).Select(WebhookDeliveryResponse.From);
    }

    private static async Task<ReviewPayoutDestinationResponse> Decide(Task<PayoutDestination> decision, ApiKeyOptions merchants, TimeProvider time)
    {
        var destination = await decision;
        return ReviewPayoutDestinationResponse.From(destination, MerchantName(merchants, destination.ClientId), time.GetUtcNow());
    }

    /// <summary>The name customers see for a merchant, which a blank one is refused at startup; without one, its client ID.</summary>
    private static string MerchantName(ApiKeyOptions merchants, string clientId) =>
        merchants.Clients.FirstOrDefault(client => client.ClientId == clientId)?.DisplayName ?? clientId;

    private static async Task<IEnumerable<PayoutDestinationResponse>> List(
        ClaimsPrincipal user,
        PayoutDestinationService payouts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return (await payouts.ListAsync(user.GetClientId(), cancellationToken)).Select(destination => PayoutDestinationResponse.From(destination, now));
    }

    /// <summary>Registers a destination: 201 when new, 200 when the same account was already registered and is in use or waiting.</summary>
    private static async Task<IResult> Register(
        RegisterPayoutDestinationRequest? request,
        ClaimsPrincipal user,
        PayoutDestinationService payouts,
        IOptions<ApiKeyOptions> merchants,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var clientId = user.GetClientId();
        var merchantName = MerchantName(merchants.Value, clientId);
        var kind = ParseKind(request);
        var (destination, created) = kind == PayoutDestinationKind.BankAccount
            ? await payouts.RegisterBankAccountAsync(clientId, merchantName, request!.AccountNumber, request.Ifsc, request.Label, cancellationToken)
            : await payouts.RegisterUpiAddressAsync(clientId, merchantName, request!.UpiAddress, request.Label, cancellationToken);
        var response = PayoutDestinationResponse.From(destination, time.GetUtcNow());
        return created ? Results.Json(response, statusCode: StatusCodes.Status201Created) : Results.Ok(response);
    }

    private static async Task<PayoutDestinationResponse> Disable(
        Guid destinationId,
        ClaimsPrincipal user,
        PayoutDestinationService payouts,
        TimeProvider time,
        CancellationToken cancellationToken) =>
        PayoutDestinationResponse.From(await payouts.DisableByMerchantAsync(user.GetClientId(), destinationId, cancellationToken), time.GetUtcNow());

    /// <summary>
    /// The kind of destination, and only the fields that belong to it: a bank account has an account number and an IFSC code, a
    /// UPI address has an address. A request that mixes them is refused rather than guessed at.
    /// </summary>
    private static PayoutDestinationKind ParseKind(RegisterPayoutDestinationRequest? request)
    {
        var kinds = string.Join(" or ", Enum.GetNames<PayoutDestinationKind>().Select(name => $"\"{name}\""));
        var named = request?.Kind is { } text
            ? Enum.GetValues<PayoutDestinationKind>().Where(kind => string.Equals(kind.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        if (request is null || named.Count != 1)
        {
            throw new GatewayRuleException("INVALID_REQUEST", $"kind is required: {kinds}.");
        }

        var kind = named[0];
        var hasBankFields = request.AccountNumber is not null || request.Ifsc is not null;
        if (kind == PayoutDestinationKind.BankAccount && request.UpiAddress is not null)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "A bank account has an accountNumber and an ifsc, not a upiAddress.");
        }

        if (kind == PayoutDestinationKind.UpiAddress && hasBankFields)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "A UPI address has a upiAddress, not an accountNumber or an ifsc.");
        }

        return kind;
    }
}
