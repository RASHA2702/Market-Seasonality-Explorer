using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api;

/// <summary>
/// The merchants in the gateway's settings: each API client's name, terms, checkout return address and webhook
/// (<c>Gateway:ApiKeys</c>), and whether it is on the higher limits (<c>Gateway:Risk:VerifiedMerchants</c>).
/// </summary>
public sealed class ConfiguredMerchants(IOptions<ApiKeyOptions> keys, IOptions<RiskOptions> risk) : IConfiguredMerchants
{
    public IReadOnlyList<MerchantProfile> All => [.. keys.Value.Clients.Select(Profile)];

    public MerchantProfile? Find(string clientId) => Client(clientId) is { } client ? Profile(client) : null;

    public MerchantWebhookTarget? WebhookTarget(string clientId) =>
        Client(clientId) is { WebhookUrl: { } url, WebhookSecret: { Length: > 0 } secret } ? new MerchantWebhookTarget(url, secret) : null;

    private ApiKeyClient? Client(string clientId) =>
        keys.Value.Clients.FirstOrDefault(client => string.Equals(client.ClientId, clientId, StringComparison.Ordinal));

    private MerchantProfile Profile(ApiKeyClient client) =>
        new(client.ClientId, client.DisplayName ?? client.ClientId, risk.Value.TierOf(client.ClientId), Terms(client), client.CheckoutReturnUrl);

    private static MerchantTerms Terms(ApiKeyClient client) =>
        client.Fees is null && client.SettlementSchedule is null
            ? MerchantTerms.Standard
            : new MerchantTerms(client.Fees?.ToTerms() ?? MerchantFeeTerms.None, client.SettlementSchedule?.ToTerms() ?? MerchantScheduleTerms.None);
}
