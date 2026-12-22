using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Merchants;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// What a merchant sets itself once it has signed in: its API keys, where its notifications go, and where the checkout sends its
/// customers back to. A secret is in the answer that made it and nowhere else.
/// </summary>
internal static class MerchantSettingsEndpoints
{
    public static void MapMerchantSettings(this RouteGroupBuilder merchant)
    {
        merchant.MapGet("/keys", ListKeys);
        merchant.MapPost("/keys", CreateKey);
        merchant.MapPost("/keys/{keyId:guid}/revoke", RevokeKey);

        merchant.MapPut("/webhook", SetWebhook);
        merchant.MapDelete("/webhook", async (ClaimsPrincipal user, MerchantOwnSettings settings, CancellationToken ct) =>
        {
            await settings.RemoveWebhookAsync(user.GetClientId(), ct);
            return Results.NoContent();
        });
        merchant.MapPost("/webhook/secret", async (ClaimsPrincipal user, MerchantOwnSettings settings, CancellationToken ct) =>
            MerchantWebhookSetResponse.From(await settings.ReplaceWebhookSecretAsync(user.GetClientId(), ct)));

        merchant.MapPut("/return-url", SetReturnUrl);
        merchant.MapDelete("/return-url", async (ClaimsPrincipal user, MerchantOwnSettings settings, CancellationToken ct) =>
        {
            await settings.RemoveReturnUrlAsync(user.GetClientId(), ct);
            return Results.NoContent();
        });
    }

    /// <summary>Every key the merchant ever made, revoked ones too, in the order they were made.</summary>
    private static async Task<IEnumerable<MerchantKeyResponse>> ListKeys(ClaimsPrincipal user, MerchantRegistry registry, CancellationToken cancellationToken)
    {
        var merchant = await registry.GetAsync(user.GetClientId(), cancellationToken);
        return merchant.Keys.Select(key => MerchantKeyResponse.From(key, merchant.ClientId));
    }

    private static async Task<IResult> CreateKey(HttpContext http, ClaimsPrincipal user, MerchantRegistry registry, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<CreateMerchantKeyRequest>(http, cancellationToken);
        var (key, secret) = await registry.CreateKeyAsync(user.GetClientId(), request.Label, cancellationToken);
        return Results.Json(
            new CreatedMerchantKeyResponse(secret, MerchantKeyResponse.From(key, user.GetClientId())), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<MerchantKeyResponse> RevokeKey(Guid keyId, ClaimsPrincipal user, MerchantRegistry registry, CancellationToken cancellationToken) =>
        MerchantKeyResponse.From(await registry.RevokeKeyAsync(user.GetClientId(), keyId, cancellationToken), user.GetClientId());

    private static async Task<MerchantWebhookSetResponse> SetWebhook(
        HttpContext http, ClaimsPrincipal user, MerchantOwnSettings settings, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<MerchantUrlRequest>(http, cancellationToken);
        return MerchantWebhookSetResponse.From(await settings.SetWebhookAsync(user.GetClientId(), request.Url, cancellationToken));
    }

    private static async Task<MerchantReturnUrlResponse> SetReturnUrl(
        HttpContext http, ClaimsPrincipal user, MerchantOwnSettings settings, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<MerchantUrlRequest>(http, cancellationToken);
        var merchant = await settings.SetReturnUrlAsync(user.GetClientId(), request.Url, cancellationToken);
        return new MerchantReturnUrlResponse(merchant.Details.ReturnUrl!);
    }
}
