using System.Text.RegularExpressions;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Domain.Merchants;

/// <summary>
/// The number a merchant's business is registered under, as the merchant gave it. It is held in memory only, long enough to ask the
/// verification company about it: someone who trades in their own name can be registered under a personal number. It is never stored and
/// never written to a log. Its text form is <see cref="Masked"/>, which is also what is kept.
/// </summary>
public sealed partial class BusinessNumber
{
    private BusinessNumber(string value) => Value = value;

    /// <summary>The whole number, in capitals and without spaces or hyphens. For the verification company only.</summary>
    public string Value { get; }

    /// <summary>The last four characters behind a fixed mask, for example <c>XXXX0001</c>.</summary>
    public string Masked => "XXXX" + Value[^4..];

    /// <summary>Reads a number the way people type it: 6 to 21 letters and digits, with or without spaces and hyphens.</summary>
    public static BusinessNumber Read(string? text)
    {
        var plain = (text ?? string.Empty)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
        return Shape().IsMatch(plain)
            ? new BusinessNumber(plain)
            : throw new GatewayRuleException("INVALID_BUSINESS_NUMBER", "Not a valid registration number: it has 6 to 21 letters and digits.");
    }

    public override string ToString() => Masked;

    [GeneratedRegex(@"^[0-9A-Z]{6,21}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}

/// <summary>Something about a business that a person has to look at.</summary>
public enum BusinessFinding
{
    /// <summary>One of its owners holds a public office. No fault in itself, but the risk is higher.</summary>
    OwnerInPublicOffice,

    /// <summary>It could not be confirmed that the business is at its address.</summary>
    AddressNotConfirmed,

    /// <summary>The business or one of its owners is on a sanctions list. Such a business can never be approved.</summary>
    OnSanctionsList,
}

/// <summary>What the verification company says about a business. It keeps the papers and the details; the gateway keeps only this.</summary>
/// <param name="Provider">The verification company.</param>
/// <param name="Reference">Its own number for this check, to ask it for more.</param>
/// <param name="RegisteredName">The name the business is registered under. For reviewers, never for merchants.</param>
/// <param name="Findings">What a person has to look at. Empty when there is nothing.</param>
public sealed record BusinessReport(string Provider, string Reference, string RegisteredName, IReadOnlyCollection<BusinessFinding> Findings);

public enum BusinessCheckStatus
{
    /// <summary>The name is not clearly the merchant's, or something was found: a reviewer decides.</summary>
    UnderReview,

    /// <summary>In the merchant's own name with nothing found, or approved by a reviewer.</summary>
    Approved,

    /// <summary>A reviewer refused it. Final: the merchant can send its business again.</summary>
    Rejected,

    /// <summary>A reviewer took the approval back. Final: the merchant can send its business again.</summary>
    Revoked,
}

/// <summary>A business a merchant sent, what was found about it, and what became of it. Only its status ever changes.</summary>
/// <param name="CheckId">Tells this check apart from the merchant's earlier ones, so that a decision is about the one it was made on.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Registration">The number it is registered under, masked (<see cref="BusinessNumber.Masked"/>).</param>
/// <param name="Provider">The verification company, which holds the papers.</param>
/// <param name="Reference">The company's own number for this check.</param>
/// <param name="RegisteredName">The name it is registered under. For reviewers, never for merchants.</param>
/// <param name="NameMatch">How that name compared with the merchant's when it was sent. For reviewers, never for merchants.</param>
/// <param name="Findings">What a person had to look at, each once. For reviewers, never for merchants.</param>
/// <param name="SentAt">When the merchant sent it.</param>
/// <param name="Since">When it came to stand where it does.</param>
public sealed record BusinessCheck(
    Guid CheckId,
    BusinessCheckStatus Status,
    string Registration,
    string Provider,
    string Reference,
    string RegisteredName,
    NameMatch NameMatch,
    IReadOnlyList<BusinessFinding> Findings,
    DateTimeOffset SentAt,
    DateTimeOffset Since)
{
    public const int MaxRegisteredNameLength = 200;

    /// <summary>Whether a reviewer may approve it at all.</summary>
    public bool CanBeApproved => !Findings.Contains(BusinessFinding.OnSanctionsList);

    /// <summary>
    /// What the gateway keeps of a report. A business in the merchant's own name about which nothing was found is approved at once; any
    /// other waits for a reviewer.
    /// </summary>
    internal static BusinessCheck Of(Guid checkId, BusinessNumber number, BusinessReport report, string merchantName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(number);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.Reference);
        if (!MerchantIds.IsReadable(report.RegisteredName, MaxRegisteredNameLength))
        {
            throw new ArgumentException($"A registered name has 1 to {MaxRegisteredNameLength} visible characters.", nameof(report));
        }

        var findings = report.Findings.Distinct().Order().ToList();
        var nameMatch = NameMatcher.Compare(merchantName, report.RegisteredName);
        return new BusinessCheck(
            checkId,
            findings.Count == 0 && nameMatch == NameMatch.Matched ? BusinessCheckStatus.Approved : BusinessCheckStatus.UnderReview,
            number.Masked,
            report.Provider,
            report.Reference,
            report.RegisteredName,
            nameMatch,
            findings.AsReadOnly(),
            now,
            now);
    }
}
