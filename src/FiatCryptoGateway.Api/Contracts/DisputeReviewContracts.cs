using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>One step in a card dispute's history: what it moved from and to, why (<c>Cause</c>) and when the gateway recorded it.</summary>
public sealed record ReviewDisputeEventResponse(int Sequence, string? From, string To, string Cause, DateTimeOffset OccurredAt);

/// <summary>
/// A card dispute as a reviewer sees it, whichever merchant's it is: everything the merchant sees, the merchant's name, how long
/// the merchant has left to answer (<c>HoursToRespond</c>, only while the dispute is <c>Open</c>; negative once the network's
/// deadline has passed and the gateway has not yet closed it) and the whole history. Reviewers only watch: the merchant answers
/// and the card network rules.
/// </summary>
public sealed record ReviewDisputeResponse(
    Guid DisputeId,
    Guid OrderId,
    string Merchant,
    string MerchantName,
    string Status,
    string Amount,
    string Currency,
    string Reason,
    string NetworkCaseId,
    DateTimeOffset OpenedAt,
    DateTimeOffset RespondBy,
    double? HoursToRespond,
    DateTimeOffset UpdatedAt,
    DisputeEvidenceResponse? Evidence,
    DateTimeOffset? DecidedAt,
    IReadOnlyList<ReviewDisputeEventResponse> Events)
{
    public static ReviewDisputeResponse From(CardDispute dispute, string merchantName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        return new ReviewDisputeResponse(
            dispute.DisputeId,
            dispute.OrderId,
            dispute.ClientId,
            merchantName,
            dispute.Status.ToString(),
            dispute.Amount.ToFixedString(),
            dispute.Amount.Asset.Id.ToString(),
            dispute.Reason.ToString(),
            dispute.NetworkCaseId,
            dispute.OpenedAt,
            dispute.RespondBy,
            dispute.Status == CardDisputeStatus.Open ? Math.Round((dispute.RespondBy - now).TotalHours, 1) : null,
            dispute.UpdatedAt,
            DisputeEvidenceResponse.From(dispute.Evidence),
            dispute.DecidedAt,
            [.. dispute.Events.Select(entry => new ReviewDisputeEventResponse(entry.Sequence, entry.From?.ToString(), entry.To.ToString(), entry.Reason, entry.OccurredAt))]);
    }
}

/// <summary>
/// A merchant's refund the payment network has not yet confirmed, as a reviewer sees it: who asked, for how much, since when and
/// for how many minutes it has waited. The gateway sends it again by itself; this is only to see that it does.
/// </summary>
public sealed record ReviewPendingRefundResponse(
    Guid RefundId,
    Guid OrderId,
    string Merchant,
    string MerchantName,
    string Amount,
    string Currency,
    DateTimeOffset RequestedAt,
    int WaitingMinutes)
{
    public static ReviewPendingRefundResponse From(MerchantRefund refund, string merchantName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(refund);
        return new ReviewPendingRefundResponse(
            refund.RefundId,
            refund.OrderId,
            refund.ClientId,
            merchantName,
            refund.Amount.ToFixedString(),
            refund.Amount.Asset.Id.ToString(),
            refund.CreatedAt,
            Math.Max(0, (int)(now - refund.CreatedAt).TotalMinutes));
    }
}
