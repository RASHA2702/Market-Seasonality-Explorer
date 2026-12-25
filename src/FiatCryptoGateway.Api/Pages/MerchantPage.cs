using System.Globalization;
using System.Text.Json;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Pages;

/// <summary>
/// The merchants' own page. Someone with the link staff made sets up the merchant's sign-in here; after that the merchant signs in, sees its
/// money and its payments, refunds one, answers a dispute, says where it is paid, sends its business to be verified, makes and revokes its
/// API keys, and sets where its notifications go and where its customers return to. The session token stays in the page's memory (no
/// cookie, so no cross-site request forgery, and nothing left behind when the page closes).
/// </summary>
public static class MerchantPage
{
    private static readonly EmbeddedPage Page = new("MerchantPage.html");

    public static IEndpointRouteBuilder MapMerchantPage(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/merchant", Show);
        return app;
    }

    private static IResult Show(
        HttpContext http,
        IOptions<MerchantAccessOptions> access,
        IOptions<ReconciliationOptions> reconciliation,
        IOptions<SettlementOptions> settlement,
        IOptions<GatewaySafetyOptions> safety)
    {
        var sandbox = safety.Value.Mode == GatewayMode.Sandbox;
        var networks = settlement.Value.NetworkList;
        return Page.Show(
            http.Response,
            ("__TIME_ZONE__", reconciliation.Value.TimeZone),
            ("__SANDBOX__", sandbox ? "true" : "false"),
            ("__NETWORKS__", Json(networks)),
            ("__TEST_BUSINESSES__", Json(sandbox ? SandboxBusinesses.All : [])),
            ("__TEST_ACCOUNTS__", Json(sandbox ? SandboxBeneficiaries.All : [])),
            ("__TEST_IFSC__", SandboxBeneficiaries.TestIfsc),
            ("__TEST_WALLETS__", Json(sandbox ? SandboxWalletScreening.TestWallets.Where(wallet => networks.Contains(wallet.Network)) : [])),
            ("__IDLE_MINUTES__", Number(access.Value.SessionIdleMinutes)),
            ("__MIN_PASSWORD__", Number(PasswordHashing.MinimumPasswordLength)),
            ("__MAX_PASSWORD__", Number(PasswordHashing.MaximumPasswordLength)),
            ("__MAX_KEYS__", Number(Merchant.MaxActiveKeys)),
            ("__MAX_LABEL__", Number(Merchant.MaxLabelLength)),
            ("__MAX_URL__", Number(MerchantUrls.MaxLength)),
            ("__MAX_FIND__", Number(MerchantPaymentSearch.MaxLength)),
            ("__MAX_REFUND_REASON__", Number(MerchantRefund.MaxReasonLength)),
            ("__MAX_EVIDENCE__", Number(CardDispute.MaxEvidenceLength)),
            ("__MAX_WALLET_LABEL__", Number(MerchantSettlement.MaxLabelLength)),
            ("__MAX_ACCOUNT_LABEL__", Number(MerchantPayouts.MaxLabelLength)));
    }

    private static string Json<T>(IEnumerable<T> list) => JsonSerializer.Serialize(list, JsonSerializerOptions.Web);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
