using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// Registers where a merchant is paid in rupees: a bank account (<c>kind</c> "BankAccount", with <c>accountNumber</c> and
/// <c>ifsc</c>) or a UPI address (<c>kind</c> "UpiAddress", with <c>upiAddress</c>). The details go to the payout partner; only a
/// masked form comes back.
/// </summary>
public sealed record RegisterPayoutDestinationRequest(string? Kind, string? AccountNumber, string? Ifsc, string? UpiAddress, string? Label);

/// <summary>
/// A payout destination as its merchant sees it: a masked form and a neutral status (<c>UnderReview</c>, <c>CoolingOff</c>,
/// <c>Active</c>, <c>Replaced</c>, <c>NotAccepted</c> or <c>Disabled</c>). Never the account number, the name the bank holds, or
/// anything about screening.
/// </summary>
public sealed record PayoutDestinationResponse(
    Guid DestinationId,
    string Kind,
    string Display,
    string? Label,
    string Status,
    DateTimeOffset RegisteredAt,
    DateTimeOffset UsableFrom)
{
    public static PayoutDestinationResponse From(PayoutDestination destination, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return new PayoutDestinationResponse(
            destination.DestinationId,
            destination.Kind.ToString(),
            destination.Display,
            destination.Label,
            PayoutDestinationView.Status(destination, now),
            destination.RegisteredAt,
            destination.UsableFrom);
    }
}

public sealed record PayoutDestinationActionResponse(int Sequence, string Action, string Actor, string? Reason, DateTimeOffset OccurredAt);

/// <summary>
/// A payout destination as a reviewer sees it: the merchant's own name beside the name the bank holds on the account, how they
/// compare, the partner's screening of the holder, what the merchant sees, and the whole history. Never an account number: the
/// partner holds it, and the gateway does not.
/// </summary>
public sealed record ReviewPayoutDestinationResponse(
    Guid DestinationId,
    string Merchant,
    string MerchantName,
    string Kind,
    string Display,
    string? Label,
    string Status,
    string MerchantSees,
    string HolderName,
    string NameMatch,
    string Screening,
    string Provider,
    string Reference,
    DateTimeOffset RegisteredAt,
    DateTimeOffset UsableFrom,
    DateTimeOffset? RetiredAt,
    IReadOnlyList<PayoutDestinationActionResponse> History)
{
    public static ReviewPayoutDestinationResponse From(PayoutDestination destination, string merchantName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return new ReviewPayoutDestinationResponse(
            destination.DestinationId,
            destination.ClientId,
            merchantName,
            destination.Kind.ToString(),
            destination.Display,
            destination.Label,
            destination.Status.ToString(),
            PayoutDestinationView.Status(destination, now),
            destination.HolderName,
            destination.NameMatch.ToString(),
            destination.Risk.ToString(),
            destination.Provider,
            destination.Reference,
            destination.RegisteredAt,
            destination.UsableFrom,
            destination.RetiredAt,
            [.. destination.History.Select(action => new PayoutDestinationActionResponse(action.Sequence, action.Kind.ToString(), action.Actor, action.Reason, action.OccurredAt))]);
    }
}
