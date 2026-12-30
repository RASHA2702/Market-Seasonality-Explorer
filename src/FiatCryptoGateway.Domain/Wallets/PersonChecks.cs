using System.Text.RegularExpressions;
using FiatCryptoGateway.Domain.Merchants;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>Days and months as they are in India, where a visa ends and limits are counted. India has one time zone and no summer time.</summary>
public static class DaysInIndia
{
    private static readonly TimeSpan AheadOfUtc = new(5, 30, 0);

    public static DateOnly Of(DateTimeOffset at) => DateOnly.FromDateTime(at.ToOffset(AheadOfUtc).DateTime);

    /// <summary>When the month began that this moment is in.</summary>
    public static DateTimeOffset StartOfMonth(DateTimeOffset at)
    {
        var day = Of(at);
        return new DateTimeOffset(day.Year, day.Month, 1, 0, 0, 0, AheadOfUtc).ToUniversalTime();
    }
}

/// <summary>
/// The number of a passport or a visa, as the person typed it. It is held in memory only, long enough to ask the verification company about
/// it. It is never stored and never written to a log. Its text form is <see cref="Masked"/>, which is also what is kept.
/// </summary>
public sealed partial class PapersNumber
{
    private PapersNumber(string value) => Value = value;

    /// <summary>The whole number, in capitals and without spaces or hyphens. For the verification company only.</summary>
    public string Value { get; }

    /// <summary>The last four characters behind a fixed mask, for example <c>XXXX0001</c>.</summary>
    public string Masked => "XXXX" + Value[^4..];

    /// <summary>Reads a passport number the way people type it: 6 to 20 letters and digits, with or without spaces and hyphens.</summary>
    public static PapersNumber ReadPassport(string? text) =>
        Read(text) ?? throw new GatewayRuleException("INVALID_PASSPORT_NUMBER", "Not a passport number: it has 6 to 20 letters and digits.");

    /// <summary>Reads a visa number the way people type it: 6 to 20 letters and digits, with or without spaces and hyphens.</summary>
    public static PapersNumber ReadVisa(string? text) =>
        Read(text) ?? throw new GatewayRuleException("INVALID_VISA_NUMBER", "Not a visa number: it has 6 to 20 letters and digits.");

    public override string ToString() => Masked;

    private static PapersNumber? Read(string? text)
    {
        var plain = (text ?? string.Empty)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
        return Shape().IsMatch(plain) ? new PapersNumber(plain) : null;
    }

    [GeneratedRegex(@"^[0-9A-Z]{6,20}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}

/// <summary>Something about a person that staff have to look at.</summary>
public enum PersonFinding
{
    /// <summary>They hold a public office, or did. No fault in itself, but the risk is higher.</summary>
    HoldsPublicOffice,

    /// <summary>The passport was reported lost or stolen. Whoever has it now can never be approved with it.</summary>
    PassportReportedLost,

    /// <summary>They are on a sanctions list. Such a person can never be approved.</summary>
    OnSanctionsList,
}

/// <summary>What the verification company says about a person. It keeps the papers and the details; the gateway keeps less than this.</summary>
/// <param name="Provider">The verification company.</param>
/// <param name="Reference">Its own number for this check, to ask it for more.</param>
/// <param name="PersonReference">What it calls the person: always the same for the same person, whatever papers they send.</param>
/// <param name="Name">As it stands in the passport.</param>
/// <param name="Nationality">The country that issued the passport, in three letters.</param>
/// <param name="VisaUntil">The last day they may be in India.</param>
/// <param name="IsAdult">Whether they are 18 or older. How old exactly, or when they were born, the gateway does not need to know.</param>
/// <param name="Findings">What staff have to look at. Empty when there is nothing.</param>
public sealed record PersonReport(
    string Provider,
    string Reference,
    string PersonReference,
    string Name,
    string Nationality,
    DateOnly VisaUntil,
    bool IsAdult,
    IReadOnlyCollection<PersonFinding> Findings)
{
    /// <summary>Why papers with this report are refused at once, with nothing kept; null when they are for staff to decide about.</summary>
    public GatewayRuleException? WhyRefused(DateTimeOffset now) =>
        !IsAdult ? new GatewayRuleException("UNDER_AGE", "A wallet is only for people who are 18 or older.")
        : DaysInIndia.Of(now) > VisaUntil ? new GatewayRuleException("VISA_OVER", "This visa has ended. Enter the one you are travelling with.")
        : null;
}

public enum PersonCheckStatus
{
    /// <summary>Staff have not decided yet: they have to see the passport and the visa.</summary>
    UnderReview,

    /// <summary>Staff have seen both and they are this person's. Money moves until the visa ends.</summary>
    Approved,

    /// <summary>Staff refused them. Final: the person can send papers again.</summary>
    Rejected,

    /// <summary>Staff took the approval back. Final: the person can send papers again.</summary>
    Revoked,

    /// <summary>Approved until the visa ended; the person has sent newer papers since. Final.</summary>
    Replaced,
}

/// <summary>
/// The passport and visa a person sent, what was found about them, and what became of it. Only its status ever changes. Of the two numbers
/// the last four characters are kept, so that staff can compare them with what they are shown.
/// </summary>
/// <param name="CheckId">Tells these papers apart from the ones the person sent before, so that a decision is about those it was made on.</param>
/// <param name="Status">Where they stand.</param>
/// <param name="Passport">The passport's number, masked (<see cref="PapersNumber.Masked"/>).</param>
/// <param name="Visa">The visa's number, masked.</param>
/// <param name="Provider">The verification company, which knows the rest.</param>
/// <param name="Reference">The company's own number for this check.</param>
/// <param name="PersonReference">What the company calls the person.</param>
/// <param name="Name">As it stands in the passport.</param>
/// <param name="Nationality">The country that issued the passport, in three letters.</param>
/// <param name="VisaUntil">The last day the person may be in India.</param>
/// <param name="Findings">What staff have to look at, each once. For staff, never for the person.</param>
/// <param name="SentAt">When the person sent them.</param>
/// <param name="Since">When they came to stand where they do.</param>
public sealed partial record PersonCheck(
    Guid CheckId,
    PersonCheckStatus Status,
    string Passport,
    string Visa,
    string Provider,
    string Reference,
    string PersonReference,
    string Name,
    string Nationality,
    DateOnly VisaUntil,
    IReadOnlyList<PersonFinding> Findings,
    DateTimeOffset SentAt,
    DateTimeOffset Since)
{
    public const int MaxNameLength = 200;

    /// <summary>Whether staff may approve them at all.</summary>
    public bool CanBeApproved => !Findings.Contains(PersonFinding.PassportReportedLost) && !Findings.Contains(PersonFinding.OnSanctionsList);

    /// <summary>Whether staff ever approved them, whatever happened later.</summary>
    public bool WasApproved => Status is PersonCheckStatus.Approved or PersonCheckStatus.Revoked or PersonCheckStatus.Replaced;

    /// <summary>Whether the visa has ended by then.</summary>
    public bool IsOverAt(DateTimeOffset now) => DaysInIndia.Of(now) > VisaUntil;

    public bool IsOfTheSamePersonAs(PersonCheck other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return (Provider, PersonReference) == (other.Provider, other.PersonReference);
    }

    /// <summary>What the gateway keeps of papers that are for staff to decide about.</summary>
    internal static PersonCheck Of(Guid checkId, PapersNumber passport, PapersNumber visa, PersonReport report, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(passport);
        ArgumentNullException.ThrowIfNull(visa);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.Reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.PersonReference);
        if (!MerchantIds.IsReadable(report.Name, MaxNameLength) || !Country().IsMatch(report.Nationality))
        {
            throw new ArgumentException($"A name has 1 to {MaxNameLength} visible characters, and a country three letters.", nameof(report));
        }

        return new PersonCheck(
            checkId,
            PersonCheckStatus.UnderReview,
            passport.Masked,
            visa.Masked,
            report.Provider,
            report.Reference,
            report.PersonReference,
            report.Name,
            report.Nationality,
            report.VisaUntil,
            report.Findings.Distinct().Order().ToList().AsReadOnly(),
            now,
            now);
    }

    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Country();
}
