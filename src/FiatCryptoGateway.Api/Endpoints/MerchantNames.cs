using FiatCryptoGateway.Api.Auth;

namespace FiatCryptoGateway.Api.Endpoints;

internal static class MerchantNames
{
    /// <summary>The name customers see for a merchant, which a blank one is refused at startup; without one, its client ID.</summary>
    public static string Of(ApiKeyOptions merchants, string clientId)
    {
        ArgumentNullException.ThrowIfNull(merchants);
        return merchants.Clients.FirstOrDefault(client => client.ClientId == clientId)?.DisplayName ?? clientId;
    }
}
