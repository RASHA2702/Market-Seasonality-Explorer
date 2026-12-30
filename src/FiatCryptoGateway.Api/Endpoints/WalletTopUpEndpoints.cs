using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// Adding money to a wallet with a card. The app first asks what it costs and shows that; sending the card is how its owner agrees. When their bank
/// wants a code, the app sends that too. After any answer that got lost, the app asks how far it has got.
/// </summary>
public static class WalletTopUpEndpoints
{
    public static IEndpointRouteBuilder MapWalletTopUpEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var topUps = app.MapGroup("/v1/wallet/top-ups")
            .AddEndpointFilter<GatewayErrorFilter>()
            .WithAnswersNotKept()
            .RequireAuthorization(ApiPolicies.WalletHolder);
        topUps.MapGet("/terms", async (ClaimsPrincipal user, TopUpService service, IOptions<GatewaySafetyOptions> safety, CancellationToken ct) =>
            WalletTopUpTermsResponse.From(await service.GetRulesAsync(user.GetWallet().WalletId, ct), safety.Value.Mode == GatewayMode.Sandbox));
        topUps.MapPost(string.Empty, Offer).RequireRateLimiting(SignInLimits.Wallet);
        topUps.MapGet("/{topUpId:guid}", async (Guid topUpId, ClaimsPrincipal user, TopUpService service, CancellationToken ct) =>
            WalletTopUpResponse.From(await service.GetAsync(user.GetWallet().WalletId, topUpId, ct)));
        topUps.MapPost("/{topUpId:guid}/card", GiveCard).RequireRateLimiting(SignInLimits.Wallet);
        topUps.MapPost("/{topUpId:guid}/code", GiveCode).RequireRateLimiting(SignInLimits.Wallet);
        return app;
    }

    private static async Task<IResult> Offer(HttpContext http, TopUpService service, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletTopUpRequest>(http, cancellationToken);
        var offer = await service.OfferAsync(
            http.User.GetWallet().WalletId, WalletEndpoints.AmountOf(request.Amount), request.Currency, cancellationToken);
        return Results.Json(WalletTopUpResponse.From(offer), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<WalletTopUpResponse> GiveCard(Guid topUpId, HttpContext http, TopUpService service, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletCardRequest>(http, cancellationToken);
        var card = new CardInput(
            request.Number ?? string.Empty, request.ExpiryMonth ?? 0, request.ExpiryYear ?? 0, request.SecurityCode ?? string.Empty, holderName: null);
        return await FinishAsync(service.PayAsync(http.User.GetWallet().WalletId, topUpId, card, CancellationToken.None));
    }

    private static async Task<WalletTopUpResponse> GiveCode(Guid topUpId, HttpContext http, TopUpService service, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletCardCodeRequest>(http, cancellationToken);
        return await FinishAsync(service.AnswerAsync(http.User.GetWallet().WalletId, topUpId, request.Code, CancellationToken.None));
    }

    /// <summary>
    /// What was agreed to is done to the end, also when the phone loses its connection meanwhile: that is why neither step is given the request's own
    /// token. Otherwise the bank would have been asked, and nobody would know the answer.
    /// </summary>
    private static async Task<WalletTopUpResponse> FinishAsync(Task<TopUp> step) => WalletTopUpResponse.From(await step);
}
