using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Assets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>A merchant reads the fee terms its payments are quoted with.</summary>
public static class PricingEndpoints
{
    public static IEndpointRouteBuilder MapPricingEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/pricing", GetPricing);
        return app;
    }

    /// <summary>The merchant's own terms laid over the gateway's rules, which is what its next quote will use.</summary>
    private static async Task<PricingResponse> GetPricing(
        ClaimsPrincipal user, IOptions<PricingOptions> pricing, MerchantDirectory merchants, AssetCatalog catalog, CancellationToken cancellationToken)
    {
        var clientId = user.GetClientId();
        var fees = (await merchants.TermsAsync(clientId, cancellationToken)).Fees;
        return PricingResponse.From(fees.ApplyTo(pricing.Value.ToPolicy(catalog), clientId), fees.IsCustom);
    }
}
