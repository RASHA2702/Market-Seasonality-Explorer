using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// Staff open merchants, decide about the business each one sends and when it may take payments, set its limits, terms and name, and give
/// it the link to set up its sign-in. What a merchant sets itself, staff can take away and never set. Every change needs a reason and is
/// kept in the merchant's history. Merchants in the gateway's settings can be read here and are changed there.
/// </summary>
public static class MerchantReviewEndpoints
{
    public static IEndpointRouteBuilder MapMerchantReviewEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // No merchant can be called "owing", which is a list of its own under the same path (MerchantAccountEndpoints).
        var review = app.MapGroup("/v1/review/merchants").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet("/", List);
        review.MapPost("/", Open);
        review.MapGet("/{clientId}", Get);
        review.MapPost("/{clientId}/activate", (string clientId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.ActivateAsync(clientId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/suspend", (string clientId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.SuspendAsync(clientId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/resume", (string clientId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.ResumeAsync(clientId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/business/{checkId:guid}/approve", (string clientId, Guid checkId, ReasonRequest? request, ClaimsPrincipal user, BusinessVerification businesses, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(businesses.ApproveAsync(clientId, checkId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/business/{checkId:guid}/reject", (string clientId, Guid checkId, ReasonRequest? request, ClaimsPrincipal user, BusinessVerification businesses, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(businesses.RejectAsync(clientId, checkId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/business/{checkId:guid}/revoke", (string clientId, Guid checkId, ReasonRequest? request, ClaimsPrincipal user, BusinessVerification businesses, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(businesses.RevokeApprovalAsync(clientId, checkId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/name", Rename);
        review.MapPost("/{clientId}/tier", SetTier);
        review.MapPost("/{clientId}/terms", SetTerms);
        review.MapPost("/{clientId}/invitation", Invite);
        review.MapPost("/{clientId}/sign-in/remove", (string clientId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.RemoveSignInAsync(clientId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/keys/{keyId:guid}/revoke", (string clientId, Guid keyId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.RevokeKeyByReviewerAsync(clientId, keyId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/webhook/remove", (string clientId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.RemoveWebhookByReviewerAsync(clientId, user.GetClientId(), request?.Reason, ct)));
        review.MapPost("/{clientId}/return-url/remove", (string clientId, ReasonRequest? request, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken ct) =>
            view.ShowAsync(registry.RemoveReturnUrlByReviewerAsync(clientId, user.GetClientId(), request?.Reason, ct)));
        return app;
    }

    /// <summary>Every merchant: the ones staff opened, the newest first, then the ones in the settings in the order they are written there.</summary>
    private static async Task<IEnumerable<MerchantSummaryResponse>> List(
        MerchantRegistry registry, IConfiguredMerchants configured, CancellationToken cancellationToken)
    {
        var kept = await registry.ListAsync(cancellationToken);
        return kept.Select(merchant => new MerchantSummaryResponse(
                merchant.Details.ClientId,
                merchant.Details.Name,
                MerchantReviewView.KeptByTheGateway,
                merchant.Details.Status.ToString(),
                merchant.Details.Tier.ToString(),
                merchant.Business?.Status.ToString(),
                merchant.Details.OpenedAt))
            .Concat(configured.All.Select(merchant => new MerchantSummaryResponse(
                merchant.ClientId,
                merchant.Name,
                MerchantReviewView.KeptInTheSettings,
                merchant.Status.ToString(),
                merchant.Tier.ToString(),
                Business: null,
                OpenedAt: null)));
    }

    private static async Task<ReviewMerchantResponse> Get(
        string clientId, MerchantRegistry registry, IConfiguredMerchants configured, MerchantReviewView view, CancellationToken cancellationToken) =>
        configured.Find(clientId) is { } merchant ? view.Show(merchant) : view.Show(await registry.GetAsync(clientId, cancellationToken));

    private static async Task<IResult> Open(
        HttpContext http, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<OpenMerchantRequest>(http, cancellationToken);
        var opened = await registry.OpenAsync(
            request.ClientId,
            request.Name,
            request.Fees?.ToTerms() ?? MerchantFeeTerms.None,
            request.Schedule?.ToTerms() ?? MerchantScheduleTerms.None,
            user.GetClientId(),
            request.Reason,
            cancellationToken);
        return Results.Json(view.Show(opened), statusCode: StatusCodes.Status201Created);
    }

    /// <summary>A link for the merchant to set up its sign-in with. The answer is the only place it is ever shown.</summary>
    private static async Task<InviteMerchantResponse> Invite(
        string clientId,
        ReasonRequest? request,
        HttpContext http,
        ClaimsPrincipal user,
        MerchantAccessService access,
        MerchantReviewView view,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (merchant, link) = await access.InviteAsync(clientId, user.GetClientId(), request?.Reason, cancellationToken);
        return new InviteMerchantResponse(link, view.Show(merchant));
    }

    private static async Task<ReviewMerchantResponse> Rename(
        string clientId, HttpContext http, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<MerchantNameRequest>(http, cancellationToken);
        return view.Show(await registry.RenameAsync(clientId, request.Name, user.GetClientId(), request.Reason, cancellationToken));
    }

    private static async Task<ReviewMerchantResponse> SetTier(
        string clientId, HttpContext http, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<MerchantTierRequest>(http, cancellationToken);
        var tier = EnumNames.Parse<MerchantTier>("tier", request.Tier ?? string.Empty);
        return view.Show(await registry.SetTierAsync(clientId, tier, user.GetClientId(), request.Reason, cancellationToken));
    }

    private static async Task<ReviewMerchantResponse> SetTerms(
        string clientId, HttpContext http, ClaimsPrincipal user, MerchantRegistry registry, MerchantReviewView view, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<MerchantTermsRequest>(http, cancellationToken);
        if (request is not { Fees: { } fees, Schedule: { } schedule })
        {
            // Asked for in so many words, so that nobody puts a merchant back on the gateway's schedule by changing its fee.
            throw new GatewayRuleException(
                "INVALID_REQUEST",
                "Send both fees and schedule: together they replace the merchant's own terms. An empty one, {}, means the gateway's rules.");
        }

        return view.Show(await registry.SetTermsAsync(
            clientId, fees.ToTerms(), schedule.ToTerms(), user.GetClientId(), request.Reason, cancellationToken));
    }
}

/// <summary>The price and the payout schedule a merchant's next payment will use: its own terms, and the gateway's rules for the rest.</summary>
public sealed class MerchantTermsView(IOptions<PricingOptions> pricing, AssetCatalog catalog, SettlementSchedules schedules)
{
    public PricingResponse Pricing(string clientId, MerchantFeeTerms fees)
    {
        ArgumentNullException.ThrowIfNull(fees);
        return PricingResponse.From(fees.ApplyTo(pricing.Value.ToPolicy(catalog), clientId), fees.IsCustom);
    }

    public SettlementScheduleResponse Schedule(MerchantScheduleTerms schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return SettlementScheduleResponse.From(schedule.ApplyTo(schedules.Default), schedule.IsCustom);
    }
}

/// <summary>Shows a merchant to a reviewer.</summary>
public sealed class MerchantReviewView(MerchantTermsView terms, IConfiguredMerchants configured)
{
    public const string KeptByTheGateway = "Gateway";
    public const string KeptInTheSettings = "Settings";

    public async Task<ReviewMerchantResponse> ShowAsync(Task<Merchant> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Show(await change);
    }

    public ReviewMerchantResponse Show(Merchant merchant)
    {
        ArgumentNullException.ThrowIfNull(merchant);
        var details = merchant.Details;
        var profile = new MerchantProfile(
            details.ClientId, details.Name, details.Tier, new MerchantTerms(details.Fees, details.Schedule), Status: details.Status);
        return Show(profile) with
        {
            KeptIn = KeptByTheGateway,
            OpenedAt = details.OpenedAt,
            Business = ReviewMerchantBusinessResponse.From(merchant.Business),
            SignInSetAt = merchant.SignIn?.SetAt,
            Invitation = ReviewMerchantInvitationResponse.From(merchant.Invitation),
            Webhook = ReviewMerchantWebhookResponse.From(merchant.Webhook),
            ReturnUrl = details.ReturnUrl,
            Keys = [.. merchant.Keys.Select(ReviewMerchantKeyResponse.From)],
            History = [.. merchant.History.Select(MerchantActionResponse.From)],
        };
    }

    /// <summary>A merchant in the settings.</summary>
    public ReviewMerchantResponse Show(MerchantProfile merchant)
    {
        ArgumentNullException.ThrowIfNull(merchant);
        var (fees, schedule) = (merchant.Terms.Fees, merchant.Terms.Schedule);
        return new ReviewMerchantResponse(
            merchant.ClientId,
            merchant.Name,
            KeptInTheSettings,
            merchant.Status.ToString(),
            merchant.Tier.ToString(),
            OpenedAt: null,
            MerchantFeesResponse.From(fees),
            MerchantScheduleResponse.From(schedule),
            terms.Pricing(merchant.ClientId, fees),
            terms.Schedule(schedule),
            Business: null,
            SignInSetAt: null,
            Invitation: null,
            configured.WebhookTarget(merchant.ClientId) is { } target
                ? new ReviewMerchantWebhookResponse(MerchantUrls.SiteOf(target.Url.AbsoluteUri), SetAt: null, SecretSetAt: null)
                : null,
            merchant.CheckoutReturnUrl?.AbsoluteUri,
            Keys: [],
            History: []);
    }
}
