using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// What a merchant's person sees of its money once signed in: the balance, the statement, its payments, refunds and disputes, and where it is
/// paid. Everything its server has a route for is answered by that route's own handler, so the two can never disagree; the lists of
/// payments and of refunds are the page's own.
/// </summary>
internal static class MerchantDashboardEndpoints
{
    public static void MapMerchantDashboard(this RouteGroupBuilder merchant)
    {
        merchant.MapGet("/balance", MerchantAccountEndpoints.GetBalance);
        merchant.MapGet("/statement", MerchantAccountEndpoints.GetStatement);
        merchant.MapGet("/payments", ListPayments);
        merchant.MapGet("/payments/{paymentId:guid}", GetPayment);
        merchant.MapGet("/refunds", ListRefunds);
        merchant.MapGet("/disputes", DisputeEndpoints.List);
        merchant.MapGet("/settlement/wallets", GatewayEndpoints.ListSettlementWallets);
        merchant.MapGet("/payout-destinations", PayoutDestinationEndpoints.List);
    }

    /// <summary>
    /// The merchant's payments, newest first: <paramref name="limit"/> of them (25 unless asked, 1 to 100), after the payment
    /// <paramref name="before"/>, only those with the payment or customer ID <paramref name="find"/>.
    /// </summary>
    private static async Task<MerchantPaymentPageResponse> ListPayments(
        string? find, Guid? before, int? limit, ClaimsPrincipal user, MerchantPaymentService payments, CancellationToken cancellationToken) =>
        MerchantPaymentPageResponse.From(await payments.ListAsync(user.GetClientId(), find, before, limit, cancellationToken));

    private static async Task<MerchantPaymentResponse> GetPayment(
        Guid paymentId, ClaimsPrincipal user, MerchantPaymentService payments, CheckoutLinks links, CancellationToken cancellationToken) =>
        MerchantPaymentResponse.From(await payments.GetAsync(user.GetClientId(), paymentId, cancellationToken), links);

    /// <summary>The merchant's refunds of all its payments, newest first, by the same rules as its payments.</summary>
    private static async Task<MerchantRefundPageResponse> ListRefunds(
        Guid? before, int? limit, ClaimsPrincipal user, MerchantRefundService refunds, CancellationToken cancellationToken) =>
        MerchantRefundPageResponse.From(await refunds.ListForMerchantAsync(user.GetClientId(), before, limit, cancellationToken));
}
