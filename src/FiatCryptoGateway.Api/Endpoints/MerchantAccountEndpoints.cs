using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Settlement;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// A merchant reads what the gateway holds for it, what it owes the gateway, a statement of both, and the schedule it is paid on.
/// </summary>
public static class MerchantAccountEndpoints
{
    public static IEndpointRouteBuilder MapMerchantAccountEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/balance", GetBalance);
        api.MapGet("/statement", GetStatement);
        api.MapGet("/settlement/schedule", GetSettlementSchedule);

        // The compliance officer's view across merchants. Reviewers only look: they cannot record a repayment or write a debt off yet.
        var review = app.MapGroup("/v1/review/merchants").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet("/owing", ListOwingForReview);
        return app;
    }

    /// <summary>The merchants that owe the gateway money, the one that has owed longest first.</summary>
    private static async Task<IEnumerable<OwingMerchantResponse>> ListOwingForReview(
        MerchantAccountService accounts, MerchantDirectory merchants, CancellationToken cancellationToken)
    {
        var owing = await accounts.ListOwingAsync(nothingWaitingOnly: false, cancellationToken);
        var names = await merchants.NamesAsync(owing.Select(view => view.ClientId), cancellationToken);
        return owing.Select(view => OwingMerchantResponse.From(view, names[view.ClientId]));
    }

    /// <summary>The schedule the merchant is paid on: its own terms laid over the gateway's, which is what its next payment will use.</summary>
    private static async Task<SettlementScheduleResponse> GetSettlementSchedule(
        ClaimsPrincipal user, SettlementSchedules schedules, MerchantDirectory merchants, CancellationToken cancellationToken)
    {
        var clientId = user.GetClientId();
        var terms = await merchants.TermsAsync(clientId, cancellationToken);
        return SettlementScheduleResponse.From(await schedules.ForAsync(clientId, cancellationToken), terms.Schedule.IsCustom);
    }

    internal static async Task<MerchantBalanceResponse> GetBalance(ClaimsPrincipal user, MerchantAccountService accounts, CancellationToken cancellationToken) =>
        MerchantBalanceResponse.From(await accounts.GetBalanceAsync(user.GetClientId(), cancellationToken));

    /// <summary>
    /// The books for the days <paramref name="from"/> to <paramref name="to"/> (yyyy-MM-dd, both included, India time like the
    /// daily report): the last 30 days unless asked. <paramref name="limit"/> movements (100 unless asked, 1 to 500) after the
    /// first <paramref name="skip"/>.
    /// </summary>
    internal static async Task<StatementResponse> GetStatement(
        string? from,
        string? to,
        int? skip,
        int? limit,
        ClaimsPrincipal user,
        MerchantAccountService accounts,
        CancellationToken cancellationToken) =>
        StatementResponse.FromView(await accounts.GetStatementAsync(
            user.GetClientId(),
            from is null ? null : GatewayEndpoints.ParseDay(from),
            to is null ? null : GatewayEndpoints.ParseDay(to),
            skip,
            limit,
            cancellationToken));
}
