using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>One digit or two of a test passport or a test visa, and what they stand for.</summary>
public sealed record TestPapersRule(string Ends, string Meaning);

/// <summary>
/// The test people, like the published test cards. A test passport is <c>TEST</c> with five digits, and its last digit says what comes of
/// checking it. A test visa is <c>VISA</c> with five digits, and its last two say for how many days it still runs. Everybody can make up one
/// of their own that way. Any other number, even a real one, is refused before it goes anywhere.
/// </summary>
public static partial class SandboxPeople
{
    public const string Provider = "sandbox-verification-company";

    /// <summary>The country that specimen passports are from. No real one has these letters.</summary>
    public const string Nationality = "UTO";

    /// <summary>A visa that ended yesterday. All others run for as many days as they say.</summary>
    public const string EndedYesterday = "99";

    public static IReadOnlyList<TestPapersRule> Passports { get; } =
    [
        new("1 to 4", "Nothing found"),
        new("5", "The person is under 18"),
        new("6", "The person holds a public office: staff decide"),
        new("7", "The passport was reported lost: staff can only refuse it"),
        new("8", "The person is on a sanctions list: staff can only refuse them"),
        new("9", "The verification company does not answer"),
        new("0", "There is no such passport"),
    ];

    public static IReadOnlyList<TestPapersRule> Visas { get; } =
    [
        new("00", "Ends today"),
        new("01 to 98", "Ends in as many days"),
        new(EndedYesterday, "Ended yesterday"),
    ];

    private static readonly string[] GivenNames = ["Anna", "Daniel", "Mei", "Omar", "Sofia", "Kofi", "Lena", "Hiro", "Nina", "Tomas"];

    /// <summary>What the first digit of the number makes the person's name. The family name says that nobody is meant.</summary>
    internal static string NameOf(PapersNumber passport) => GivenNames[passport.Value[^5] - '0'] + " Testperson";

    [GeneratedRegex(@"^TEST[0-9]{5}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex Passport();

    [GeneratedRegex(@"^VISA[0-9]{5}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex Visa();
}

/// <summary>
/// The simulated verification company. It knows only test papers (see <see cref="SandboxPeople"/>), keeps nothing, and works out from the
/// number who the person is, so that the same passport is always the same person.
/// </summary>
public sealed class SandboxPersonVerifier(TimeProvider time) : IPersonVerifier
{
    public Task<PersonReport?> CheckAsync(PapersNumber passport, PapersNumber visa, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(passport);
        ArgumentNullException.ThrowIfNull(visa);
        if (!SandboxPeople.Passport().IsMatch(passport.Value) || !SandboxPeople.Visa().IsMatch(visa.Value))
        {
            throw new GatewayRuleException(
                "TEST_PEOPLE_ONLY",
                "This is a sandbox: only test passports (TEST and 5 digits) and test visas (VISA and 5 digits) can be checked. " +
                "What you entered was not kept or sent anywhere.");
        }

        return Task.FromResult(passport.Value[^1] switch
        {
            '0' => null,
            '5' => Report(passport, visa, isAdult: false),
            '6' => Report(passport, visa, isAdult: true, PersonFinding.HoldsPublicOffice),
            '7' => Report(passport, visa, isAdult: true, PersonFinding.PassportReportedLost),
            '8' => Report(passport, visa, isAdult: true, PersonFinding.OnSanctionsList),
            '9' => throw new TimeoutException("The sandbox verification company did not respond."),
            _ => Report(passport, visa, isAdult: true),
        });
    }

    /// <summary>Each check gets a number of its own, as a real company's would, and each person one that stays theirs.</summary>
    private PersonReport Report(PapersNumber passport, PapersNumber visa, bool isAdult, params PersonFinding[] findings)
    {
        var days = visa.Value[^2..] is SandboxPeople.EndedYesterday ? -1 : int.Parse(visa.Value[^2..], CultureInfo.InvariantCulture);
        return new PersonReport(
            SandboxPeople.Provider,
            $"chk_{Guid.NewGuid():N}",
            "person_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("sandbox person\n" + passport.Value)).AsSpan(0, 12)),
            SandboxPeople.NameOf(passport),
            SandboxPeople.Nationality,
            DaysInIndia.Of(time.GetUtcNow()).AddDays(days),
            isAdult,
            findings);
    }
}
