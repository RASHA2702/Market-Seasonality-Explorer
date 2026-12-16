using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Application.Merchants;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api;

/// <summary>Each merchant's own terms, from its API client settings. A merchant with none gets the gateway's standard rules.</summary>
public sealed class ConfiguredMerchantTerms(IOptions<ApiKeyOptions> keys) : IMerchantTerms
{
    public MerchantTerms Find(string clientId)
    {
        var client = keys.Value.Clients.FirstOrDefault(candidate => string.Equals(candidate.ClientId, clientId, StringComparison.Ordinal));
        return client?.Fees is { } fees ? new MerchantTerms(fees.ToTerms()) : MerchantTerms.Standard;
    }
}
