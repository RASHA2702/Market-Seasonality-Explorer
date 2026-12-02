using System.Security.Claims;
using System.Text.Json;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>Payments the customer makes in crypto: what a merchant calls, and the simulations that stand in for the network.</summary>
public static class CryptoPaymentEndpoints
{
    public static IEndpointRouteBuilder MapCryptoPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/crypto-payments/assets", ListAcceptedAssets);
        api.MapPost("/crypto-payments", CreatePayment);
        api.MapGet("/crypto-payments/{paymentId:guid}", GetPayment);
        api.MapGet("/crypto-payments/{paymentId:guid}/ledger", GetLedger);

        // The customer's transfer and the network's blocks, simulated while no real custody partner is connected.
        var sandbox = app.MapGroup("/v1/sandbox").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        sandbox.MapPost("/crypto-payments/{paymentId:guid}/deposit", SimulateDeposit);
        sandbox.MapPost("/crypto-payments/{paymentId:guid}/confirm", SimulateConfirmations);

        // The compliance officer's queue and decisions on payments in crypto, across all merchants. Reviewers only.
        var review = app.MapGroup("/v1/review/crypto-payments").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet("/queue", GetReviewQueue);
        review.MapGet("/frozen", GetFrozen);
        review.MapGet("/{paymentId:guid}", GetReviewPayment);
        review.MapPost("/{paymentId:guid}/approve", (Guid paymentId, ReviewActionRequest? request, ClaimsPrincipal user, CryptoPaymentReviewService reviews, CheckoutLinks links, CancellationToken ct) =>
            Review(paymentId, request, ReviewActionKind.Approve, user, reviews, links, ct));
        review.MapPost("/{paymentId:guid}/reject", (Guid paymentId, ReviewActionRequest? request, ClaimsPrincipal user, CryptoPaymentReviewService reviews, CheckoutLinks links, CancellationToken ct) =>
            Review(paymentId, request, ReviewActionKind.Reject, user, reviews, links, ct));
        review.MapPost("/{paymentId:guid}/freeze", (Guid paymentId, ReviewActionRequest? request, ClaimsPrincipal user, CryptoPaymentReviewService reviews, CheckoutLinks links, CancellationToken ct) =>
            Review(paymentId, request, ReviewActionKind.FreezeAndReport, user, reviews, links, ct));
        review.MapPost("/{paymentId:guid}/release", (Guid paymentId, ReviewActionRequest? request, ClaimsPrincipal user, CryptoPaymentReviewService reviews, CheckoutLinks links, CancellationToken ct) =>
            Review(paymentId, request, ReviewActionKind.ReleaseForRefund, user, reviews, links, ct));

        // Payouts of rupees that the gateway will not send by itself: sent again, or to the merchant's current destination.
        review.MapGet("/payouts", GetPayoutQueue);
        review.MapPost("/{paymentId:guid}/retry-payout", async (Guid paymentId, ReviewActionRequest? request, ClaimsPrincipal user, CryptoPaymentReviewService reviews, CheckoutLinks links, CancellationToken ct) =>
            ReviewCryptoPaymentResponse.From(await reviews.RetryPayoutAsync(paymentId, user.GetClientId(), request?.Reason ?? string.Empty, ct), links));
        review.MapPost("/{paymentId:guid}/redirect-payout", async (Guid paymentId, ReviewActionRequest? request, ClaimsPrincipal user, CryptoPaymentReviewService reviews, CheckoutLinks links, CancellationToken ct) =>
            ReviewCryptoPaymentResponse.From(await reviews.RedirectPayoutAsync(paymentId, user.GetClientId(), request?.Reason ?? string.Empty, ct), links));
        return app;
    }

    private static async Task<IEnumerable<CryptoPayoutQueueItemResponse>> GetPayoutQueue(
        CryptoPaymentReviewService reviews, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return (await reviews.GetPayoutQueueAsync(cancellationToken)).Select(item => CryptoPayoutQueueItemResponse.From(item, now));
    }

    private static async Task<IEnumerable<CryptoReviewQueueItemResponse>> GetReviewQueue(CryptoPaymentReviewService reviews, CancellationToken cancellationToken) =>
        (await reviews.GetQueueAsync(cancellationToken)).Select(CryptoReviewQueueItemResponse.From);

    private static async Task<IEnumerable<CryptoReviewQueueItemResponse>> GetFrozen(CryptoPaymentReviewService reviews, CancellationToken cancellationToken) =>
        (await reviews.GetFrozenAsync(cancellationToken)).Select(CryptoReviewQueueItemResponse.From);

    private static async Task<ReviewCryptoPaymentResponse> GetReviewPayment(
        Guid paymentId,
        CryptoPaymentReviewService reviews,
        CheckoutLinks links,
        CancellationToken cancellationToken) =>
        ReviewCryptoPaymentResponse.From(await reviews.GetPaymentAsync(paymentId, cancellationToken), links);

    private static async Task<ReviewCryptoPaymentResponse> Review(
        Guid paymentId,
        ReviewActionRequest? request,
        ReviewActionKind kind,
        ClaimsPrincipal user,
        CryptoPaymentReviewService reviews,
        CheckoutLinks links,
        CancellationToken cancellationToken) =>
        ReviewCryptoPaymentResponse.From(
            await reviews.ReviewAsync(paymentId, kind, user.GetClientId(), request?.Reason ?? string.Empty, request?.ReportReference, cancellationToken),
            links);

    private static IEnumerable<AssetResponse> ListAcceptedAssets(AssetCatalog catalog, IOptions<CryptoPaymentOptions> options) =>
        options.Value.ToAcceptedAssets(catalog).Select(AssetResponse.From);

    /// <summary>
    /// Creates a payment exactly once per Idempotency-Key. A retry with the same key and body replays the first response; the
    /// same key with a different body is refused.
    /// </summary>
    private static Task<IResult> CreatePayment(
        HttpContext http,
        CryptoPaymentService payments,
        CheckoutLinks links,
        IIdempotencyStore idempotency,
        IOptions<JsonOptions> jsonOptions,
        CancellationToken cancellationToken) =>
        IdempotentCreate.RunAsync(
            http,
            idempotency,
            jsonOptions,
            (body, json, token) => ExecuteCreateAsync(body, http.User.GetClientId(), payments, links, json, token),
            cancellationToken);

    private static async Task<StoredResponse> ExecuteCreateAsync(
        string body,
        string clientId,
        CryptoPaymentService payments,
        CheckoutLinks links,
        JsonSerializerOptions json,
        CancellationToken cancellationToken)
    {
        try
        {
            var request = JsonSerializer.Deserialize<CreateCryptoPaymentRequest>(body, json);
            if (request is null ||
                string.IsNullOrWhiteSpace(request.PriceCurrency) ||
                request.PriceAmount is not { } amount ||
                string.IsNullOrWhiteSpace(request.PayAsset) ||
                string.IsNullOrWhiteSpace(request.CustomerId))
            {
                return IdempotentCreate.Failure(
                    json, StatusCodes.Status400BadRequest, "INVALID_REQUEST", "priceCurrency, priceAmount, payAsset and customerId are required.");
            }

            var payment = await payments.CreateAsync(
                clientId, new CreateCryptoPaymentCommand(request.PriceCurrency, amount, request.PayAsset, request.CustomerId, request.SettleIn), cancellationToken);
            return new StoredResponse(StatusCodes.Status201Created, JsonSerializer.Serialize(CryptoPaymentResponse.From(payment, links), json));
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

    private static async Task<CryptoPaymentResponse> GetPayment(
        Guid paymentId,
        ClaimsPrincipal user,
        CryptoPaymentService payments,
        CheckoutLinks links,
        CancellationToken cancellationToken) =>
        CryptoPaymentResponse.From(await payments.GetAsync(user.GetClientId(), paymentId, cancellationToken), links);

    private static async Task<IEnumerable<LedgerEntryResponse>> GetLedger(
        Guid paymentId,
        ClaimsPrincipal user,
        CryptoPaymentService payments,
        ILedgerStore ledger,
        CancellationToken cancellationToken)
    {
        var payment = await payments.GetAsync(user.GetClientId(), paymentId, cancellationToken);
        return (await ledger.ListAsync(payment.PaymentId, cancellationToken)).Select(LedgerEntryResponse.From);
    }

    /// <summary>
    /// A test customer sends crypto to the payment's deposit address: the exact amount by default, from a made-up wallet, and
    /// confirmed at once. Another amount, another wallet (the sandbox's risky and blocked ones, for example), or no
    /// confirmation yet can be asked for.
    /// </summary>
    private static async Task<CryptoPaymentResponse> SimulateDeposit(
        Guid paymentId,
        SimulateCryptoDepositRequest? request,
        ClaimsPrincipal user,
        CryptoPaymentService payments,
        CheckoutLinks links,
        SandboxChain chain,
        ICustodyProvider custody,
        CancellationToken cancellationToken)
    {
        var payment = await payments.GetAsync(user.GetClientId(), paymentId, cancellationToken);
        var asset = payment.Quote.PayAmount.Asset;
        var address = payment.DepositAddress ?? throw new GatewayRuleException("PAYMENT_STATE_CONFLICT", "The payment has no deposit address.");
        var amount = request?.Amount is { } paid ? new Money(paid, asset) : payment.Quote.PayAmount;
        var from = string.IsNullOrWhiteSpace(request?.From)
            ? SandboxCryptoPaymentProvider.TestPayerAddress(asset.Id.Network ?? string.Empty)
            : request.From;
        if (!custody.IsValidAddress(asset, from))
        {
            throw new GatewayRuleException("INVALID_ADDRESS", $"from is not a valid {asset.Id.Network} address.");
        }

        chain.Send(from, address, amount);
        if (request?.Confirmed != false)
        {
            chain.Mine(custody.RequiredConfirmations(asset));
        }

        return CryptoPaymentResponse.From(await payments.ProcessAsync(paymentId, cancellationToken), links);
    }

    /// <summary>
    /// Adds blocks to the simulated chain (enough to confirm, by default), then moves the payment on. The chain is shared, so
    /// other payments' transfers gain the same blocks; the sweep moves those on.
    /// </summary>
    private static async Task<CryptoPaymentResponse> SimulateConfirmations(
        Guid paymentId,
        SimulateBlocksRequest? request,
        ClaimsPrincipal user,
        CryptoPaymentService payments,
        CheckoutLinks links,
        SandboxChain chain,
        ICustodyProvider custody,
        CancellationToken cancellationToken)
    {
        var payment = await payments.GetAsync(user.GetClientId(), paymentId, cancellationToken);
        var blocks = request?.Blocks ?? custody.RequiredConfirmations(payment.Quote.PayAmount.Asset);
        if (blocks is < 1 or > 1_000)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "blocks must be between 1 and 1000.");
        }

        chain.Mine(blocks);
        return CryptoPaymentResponse.From(await payments.ProcessAsync(paymentId, cancellationToken), links);
    }
}
