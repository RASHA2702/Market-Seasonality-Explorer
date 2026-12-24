using System.Globalization;
using System.Text.Json.Serialization;
using FiatCryptoGateway.Api.Endpoints;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// A merchant's own fee terms, as a reviewer sets them: rupees for the two fees. What is left out becomes the gateway's rule, so a
/// field the gateway does not know is refused: a misspelled one would otherwise quietly put the merchant on that rule.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MerchantFeesRequest(int? ServiceFeeBasisPoints, decimal? FixedFee, decimal? MinimumFee)
{
    public MerchantFeeTerms ToTerms() => new(ServiceFeeBasisPoints, FixedFee, MinimumFee);
}

/// <summary>
/// A merchant's own payout schedule, as a reviewer sets it: <c>Immediate</c> or <c>Daily</c>, with a cut-off in UTC (<c>HH:mm</c>) and
/// a delay in days. What is left out becomes the gateway's rule, and a field the gateway does not know is refused.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MerchantScheduleRequest(string? Mode, string? CutOffUtc, int? DelayDays)
{
    public MerchantScheduleTerms ToTerms() => new(Mode is null ? null : EnumNames.Parse<SettlementMode>("mode", Mode), ParseCutOff(), DelayDays);

    private TimeOnly? ParseCutOff()
    {
        if (CutOffUtc is null)
        {
            return null;
        }

        return SettlementSchedule.TryParseCutOff(CutOffUtc, out var cutOff)
            ? cutOff
            : throw new GatewayRuleException("INVALID_MERCHANT_TERMS", "cutOffUtc must be a time of day in UTC written HH:mm, like 12:30.");
    }
}

/// <summary>A new merchant account. <c>Fees</c> and <c>Schedule</c> are optional: without them the gateway's rules apply.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OpenMerchantRequest(string? ClientId, string? Name, MerchantFeesRequest? Fees, MerchantScheduleRequest? Schedule, string? Reason);

/// <summary>Both parts of a merchant's own terms, which replace the ones it has.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MerchantTermsRequest(MerchantFeesRequest? Fees, MerchantScheduleRequest? Schedule, string? Reason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MerchantNameRequest(string? Name, string? Reason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MerchantTierRequest(string? Tier, string? Reason);

/// <summary>A merchant's own fee terms. A null means that the gateway's rule applies.</summary>
public sealed record MerchantFeesResponse(int? ServiceFeeBasisPoints, string? FixedFee, string? MinimumFee)
{
    public static MerchantFeesResponse From(MerchantFeeTerms fees)
    {
        ArgumentNullException.ThrowIfNull(fees);
        return new MerchantFeesResponse(fees.ServiceFeeBasisPoints, Rupees(fees.FixedFee), Rupees(fees.MinimumFee));
    }

    private static string? Rupees(decimal? amount) => amount?.ToString("F2", CultureInfo.InvariantCulture);
}

/// <summary>A merchant's own payout schedule. A null means that the gateway's rule applies.</summary>
public sealed record MerchantScheduleResponse(string? Mode, string? CutOffUtc, int? DelayDays)
{
    public static MerchantScheduleResponse From(MerchantScheduleTerms schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return new MerchantScheduleResponse(
            schedule.Mode?.ToString(), schedule.CutOff is { } cutOff ? SettlementSchedule.FormatCutOff(cutOff) : null, schedule.DelayDays);
    }
}

/// <summary>
/// A merchant in the reviewer's list. <c>KeptIn</c> is <c>Gateway</c> for one that staff opened here, or <c>Settings</c> for one written
/// in the gateway's settings, which is always active and is changed there (<c>OpenedAt</c> is null for it). <c>Business</c> is where the
/// business it sent last stands (<c>UnderReview</c>, <c>Approved</c>, <c>Rejected</c> or <c>Revoked</c>): null when it has sent none, and
/// for a merchant in the settings.
/// </summary>
public sealed record MerchantSummaryResponse(
    string ClientId, string Name, string KeptIn, string Status, string Tier, string? Business, DateTimeOffset? OpenedAt);

/// <summary>One of a merchant's API keys: how to tell it apart (its last four characters), and never the key or its hash.</summary>
public sealed record ReviewMerchantKeyResponse(
    Guid KeyId,
    string EndsWith,
    string? Label,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    string? RevokedBy)
{
    public static ReviewMerchantKeyResponse From(MerchantApiKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new ReviewMerchantKeyResponse(key.KeyId, key.Hint, key.Label, key.CreatedAt, key.CreatedBy, key.LastUsedAt, key.RevokedAt, key.RevokedBy);
    }
}

public sealed record MerchantActionResponse(int Sequence, string Action, string Actor, string? Reason, string? Detail, DateTimeOffset OccurredAt)
{
    public static MerchantActionResponse From(MerchantAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return new MerchantActionResponse(action.Sequence, action.Kind.ToString(), action.Actor, action.Reason, action.Detail, action.OccurredAt);
    }
}

/// <summary>
/// A merchant as a reviewer sees it: its own terms (<c>OwnFees</c>, <c>OwnSchedule</c>), what its next payment is priced and paid out on
/// once the gateway's rules fill in the rest (<c>Pricing</c>, <c>SettlementSchedule</c>), the business it sent last (null when it has
/// sent none), since when it can sign in and the link it can set that up with (null when there is none), where its notifications go and
/// its customers return to (null when it has none), its API keys and everything done to it, oldest first. A merchant kept in the settings
/// has no business, no sign-in, no keys and no history here.
/// </summary>
public sealed record ReviewMerchantResponse(
    string ClientId,
    string Name,
    string KeptIn,
    string Status,
    string Tier,
    DateTimeOffset? OpenedAt,
    MerchantFeesResponse OwnFees,
    MerchantScheduleResponse OwnSchedule,
    PricingResponse Pricing,
    SettlementScheduleResponse SettlementSchedule,
    ReviewMerchantBusinessResponse? Business,
    DateTimeOffset? SignInSetAt,
    ReviewMerchantInvitationResponse? Invitation,
    ReviewMerchantWebhookResponse? Webhook,
    string? ReturnUrl,
    IReadOnlyList<ReviewMerchantKeyResponse> Keys,
    IReadOnlyList<MerchantActionResponse> History);
