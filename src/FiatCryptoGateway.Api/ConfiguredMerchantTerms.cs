using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api;

/// <summary>
/// Each merchant's own terms (fees and payout schedule), from its API client settings. A merchant with none gets the gateway's
/// standard rules.
/// </summary>
public sealed class ConfiguredMerchantTerms(IOptions<ApiKeyOptions> keys) : IMerchantTerms
{
    public MerchantTerms Find(string clientId)
    {
        var client = keys.Value.Clients.FirstOrDefault(candidate => string.Equals(candidate.ClientId, clientId, StringComparison.Ordinal));
        return client is null || (client.Fees is null && client.SettlementSchedule is null)
            ? MerchantTerms.Standard
            : new MerchantTerms(client.Fees?.ToTerms() ?? MerchantFeeTerms.None, client.SettlementSchedule?.ToTerms() ?? MerchantScheduleTerms.None);
    }
}
