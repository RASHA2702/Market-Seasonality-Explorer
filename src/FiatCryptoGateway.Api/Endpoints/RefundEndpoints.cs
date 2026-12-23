using System.Security.Claims;
using System.Text.Json;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>A merchant refunds all or part of a payment it has been paid for, and sees an order's refunds.</summary>
public static class RefundEndpoints
{
    /// <summary>How many pending refunds a reviewer is shown, the oldest first.</summary>
    public const int PendingLimit = 200;

    public static IEndpointRouteBuilder MapRefundEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapPost("/orders/{orderId:guid}/refunds", Create);
        api.MapGet("/orders/{orderId:guid}/refunds", List);

        // The compliance officer's view of refunds the payment network has not yet confirmed, across all merchants.
        var review = app.MapGroup("/v1/review/refunds").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet("/pending", ListPendingForReview);
        return app;
    }

    /// <summary>The refunds the network has not yet confirmed, oldest first. The gateway sends them again by itself.</summary>
    private static async Task<IEnumerable<ReviewPendingRefundResponse>> ListPendingForReview(
        MerchantRefundService refunds, MerchantDirectory merchants, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var pending = await refunds.ListPendingForReviewAsync(PendingLimit, cancellationToken);
        var names = await merchants.NamesAsync(pending.Select(refund => refund.ClientId), cancellationToken);
        return pending.Select(refund => ReviewPendingRefundResponse.From(refund, names[refund.ClientId], now));
    }

    /// <summary>
    /// Refunds exactly once per Idempotency-Key. A retry with the same key and body replays the first response, so a merchant
    /// whose connection dropped can ask again without refunding twice.
    /// </summary>
    internal static Task<IResult> Create(
        Guid orderId,
        HttpContext http,
        MerchantRefundService refunds,
        IIdempotencyStore idempotency,
        IOptions<JsonOptions> jsonOptions,
        CancellationToken cancellationToken) =>
        IdempotentCreate.RunAsync(
            http,
            idempotency,
            jsonOptions,
            (body, json, token) => ExecuteCreateAsync(body, http.User.GetClientId(), orderId, refunds, json, token),
            cancellationToken);

    private static async Task<StoredResponse> ExecuteCreateAsync(
        string body,
        string clientId,
        Guid orderId,
        MerchantRefundService refunds,
        JsonSerializerOptions json,
        CancellationToken cancellationToken)
    {
        try
        {
            var request = JsonSerializer.Deserialize<CreateRefundRequest>(body, json);
            if (request?.Amount is not { } amount || string.IsNullOrWhiteSpace(request.Currency) || string.IsNullOrWhiteSpace(request.Reason))
            {
                return IdempotentCreate.Failure(json, StatusCodes.Status400BadRequest, "INVALID_REQUEST", "amount, currency and reason are required.");
            }

            var refund = await refunds.RefundAsync(clientId, orderId, new RefundCommand(amount, request.Currency, request.Reason), cancellationToken);
            return new StoredResponse(StatusCodes.Status201Created, JsonSerializer.Serialize(RefundResponse.From(refund), json));
        }
        catch (JsonException)
        {
            return IdempotentCreate.Failure(json, StatusCodes.Status400BadRequest, "INVALID_JSON", "The request body is not valid JSON.");
        }
        catch (GatewayRuleException exception)
        {
            return IdempotentCreate.Failure(json, StatusCodes.Status422UnprocessableEntity, exception.Code, exception.Message);
        }
        catch (ResourceNotFoundException exception)
        {
            return IdempotentCreate.Failure(json, StatusCodes.Status404NotFound, exception.Code, exception.Message);
        }
    }

    private static async Task<IEnumerable<RefundResponse>> List(
        Guid orderId,
        ClaimsPrincipal user,
        MerchantRefundService refunds,
        CancellationToken cancellationToken) =>
        (await refunds.ListAsync(user.GetClientId(), orderId, cancellationToken)).Select(RefundResponse.From);
}
