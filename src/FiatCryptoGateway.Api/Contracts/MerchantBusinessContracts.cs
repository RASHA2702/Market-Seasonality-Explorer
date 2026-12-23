using System.Text.Json.Serialization;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Merchants;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>The number the merchant's business is registered under. It goes to the verification company; only a masked form comes back.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SendBusinessRequest(string? RegistrationNumber);

/// <summary>
/// The business a merchant sent last, as the merchant sees it: the masked number, and where it stands (<c>UnderReview</c>,
/// <c>Verified</c> or <c>NotAccepted</c>) and since when. Never the name it is registered under, what was found, or why staff decided
/// what they did.
/// </summary>
public sealed record MerchantBusinessResponse(string RegistrationNumber, string Status, DateTimeOffset SentAt, DateTimeOffset Since)
{
    public static MerchantBusinessResponse? From(BusinessCheck? business) =>
        business is null ? null : new MerchantBusinessResponse(business.Registration, BusinessCheckView.Status(business), business.SentAt, business.Since);
}

/// <summary>
/// The business a merchant sent last, as a reviewer sees it: where it stands and what the merchant is told, the name it is registered
/// under and how that compares with the merchant's, what the verification company found, whether it can be approved at all, and the
/// company's own number for the check. A decision names the <c>CheckId</c>, so that it is about the business the reviewer looked at.
/// </summary>
public sealed record ReviewMerchantBusinessResponse(
    Guid CheckId,
    string Status,
    string MerchantSees,
    string RegistrationNumber,
    string RegisteredName,
    string NameMatch,
    IReadOnlyList<string> Findings,
    bool CanBeApproved,
    string Provider,
    string Reference,
    DateTimeOffset SentAt,
    DateTimeOffset Since)
{
    public static ReviewMerchantBusinessResponse? From(BusinessCheck? business) =>
        business is null
            ? null
            : new ReviewMerchantBusinessResponse(
                business.CheckId,
                business.Status.ToString(),
                BusinessCheckView.Status(business),
                business.Registration,
                business.RegisteredName,
                business.NameMatch.ToString(),
                [.. business.Findings.Select(finding => finding.ToString())],
                business.CanBeApproved,
                business.Provider,
                business.Reference,
                business.SentAt,
                business.Since);
}
