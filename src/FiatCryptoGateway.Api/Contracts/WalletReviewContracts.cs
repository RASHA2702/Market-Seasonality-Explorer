using System.Text.Json.Serialization;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>Whom to look for: the address a person signs in to their wallet with.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FindWalletPersonRequest(string? Email);

/// <summary>
/// The people with a wallet that staff see first: everybody whose papers are waiting for a decision, whoever has waited longest first, and the
/// last who signed up, the latest first.
/// </summary>
public sealed record WalletPeopleResponse(IReadOnlyList<WalletPersonSummaryResponse> Waiting, IReadOnlyList<WalletPersonSummaryResponse> Latest)
{
    public static WalletPeopleResponse From(WalletPeopleList people, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(people);
        return new WalletPeopleResponse(
            [.. people.Waiting.Select(person => WalletPersonSummaryResponse.From(person, now))],
            [.. people.Latest.Select(person => WalletPersonSummaryResponse.From(person, now))]);
    }
}

/// <summary>Somebody with a wallet, in a list. <c>Papers</c> are the ones they sent last; null when they have sent none.</summary>
public sealed record WalletPersonSummaryResponse(
    Guid WalletId,
    string Email,
    DateTimeOffset SignedUpAt,
    string PersonSees,
    DateTimeOffset? FrozenByPersonAt,
    DateTimeOffset? FrozenByStaffAt,
    ReviewWalletPapersResponse? Papers)
{
    public static WalletPersonSummaryResponse From(WalletHolderOverview person, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(person);
        return new WalletPersonSummaryResponse(
            person.WalletId,
            person.Address,
            person.SignedUpAt,
            WalletPersonResponse.StatusOf(person.Papers, now),
            person.Standing.FrozenByHolderAt,
            person.Standing.FrozenByStaffAt,
            person.Papers is null ? null : ReviewWalletPapersResponse.From(person.Papers, now));
    }
}

/// <summary>
/// A passport and a visa as staff see them: where they stand (<c>UnderReview</c>, <c>Approved</c>, <c>Rejected</c>, <c>Revoked</c>, or
/// <c>Replaced</c> by newer ones), the last characters of both numbers, and what the verification company said: whose they are, the last day of
/// the visa, what it found, and its own number for the check. <c>CanBeApproved</c> is false when nobody may approve them, or not any more. A
/// decision names the <c>CheckId</c>, so that it is about the papers staff looked at.
/// </summary>
public sealed record ReviewWalletPapersResponse(
    Guid CheckId,
    string Status,
    string Passport,
    string Visa,
    string Name,
    string Nationality,
    DateOnly VisaUntil,
    bool VisaIsOver,
    IReadOnlyList<string> Findings,
    bool CanBeApproved,
    string Provider,
    string Reference,
    DateTimeOffset SentAt,
    DateTimeOffset Since)
{
    public static ReviewWalletPapersResponse From(PersonCheck papers, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(papers);
        return new ReviewWalletPapersResponse(
            papers.CheckId,
            papers.Status.ToString(),
            papers.Passport,
            papers.Visa,
            papers.Name,
            papers.Nationality,
            papers.VisaUntil,
            papers.IsOverAt(now),
            [.. papers.Findings.Select(finding => finding.ToString())],
            papers is { Status: PersonCheckStatus.UnderReview, CanBeApproved: true } && !papers.IsOverAt(now),
            papers.Provider,
            papers.Reference,
            papers.SentAt,
            papers.Since);
    }
}

/// <summary>
/// One line of a person's history. <c>Reviewer</c> is who of the staff did it, and <c>Reason</c> why; both are null for what the person did.
/// </summary>
public sealed record WalletPersonActionResponse(
    int Sequence, string Action, string? Reviewer, string? Reason, Guid? CheckId, DateTimeOffset OccurredAt)
{
    public static WalletPersonActionResponse From(WalletHolderAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return new WalletPersonActionResponse(
            action.Sequence, action.Kind.ToString(), action.Reviewer, action.Reason, action.CheckId, action.OccurredAt);
    }
}

/// <summary>
/// Somebody with a wallet, as staff see them: what they sign in with, what they are told about their papers (<c>PersonSees</c>), whether the
/// wallet is frozen and by whom, whether they have a PIN that works and how many phones open the wallet with it, what is in it, what they did with
/// cards lately, the last first, every paper they sent, and everything that was done, both oldest first.
/// </summary>
public sealed record ReviewWalletPersonResponse(
    Guid WalletId,
    string Email,
    DateTimeOffset SignedUpAt,
    string PersonSees,
    DateTimeOffset? FrozenByPersonAt,
    DateTimeOffset? FrozenByStaffAt,
    DateTimeOffset? PinChosenAt,
    DateTimeOffset? PinBlockedAt,
    int RememberedPhones,
    IReadOnlyList<AmountResponse> Balances,
    IReadOnlyList<ReviewCardMoneyResponse> CardMoney,
    IReadOnlyList<ReviewWalletPapersResponse> Papers,
    IReadOnlyList<WalletPersonActionResponse> History)
{
    public static ReviewWalletPersonResponse From(
        WalletHolder holder, IReadOnlyList<WalletBalance> balances, IReadOnlyList<ReviewCardMoneyResponse> cardMoney, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(balances);
        return new ReviewWalletPersonResponse(
            holder.WalletId,
            holder.SignIn.Address,
            holder.SignedUpAt,
            WalletPersonResponse.StatusOf(holder.LatestPapers, now),
            holder.FrozenByHolderAt,
            holder.FrozenByStaffAt,
            holder.Pin?.ChosenAt,
            holder.Pin?.BlockedAt,
            holder.Phones.Count,
            [.. balances.Select(balance => AmountResponse.From(balance.Amount))],
            cardMoney,
            [.. holder.Papers.Select(papers => ReviewWalletPapersResponse.From(papers, now))],
            [.. holder.History.Select(WalletPersonActionResponse.From)]);
    }
}
