using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>The simulated company that knows whose papers they are: only test papers, and what each kind of them stands for.</summary>
public sealed class SandboxPersonVerifierTests
{
    private readonly ManualTimeProvider _time = new(TestPeople.At);
    private readonly SandboxPersonVerifier _company;

    public SandboxPersonVerifierTests() => _company = new SandboxPersonVerifier(_time);

    [Theory]
    [InlineData('1')]
    [InlineData('2')]
    [InlineData('3')]
    [InlineData('4')]
    [InlineData('5')]
    [InlineData('6', PersonFinding.HoldsPublicOffice)]
    [InlineData('7', PersonFinding.PassportReportedLost)]
    [InlineData('8', PersonFinding.OnSanctionsList)]
    public async Task TheLastDigitOfThePassport_SaysWhatIsFound(char last, params PersonFinding[] findings)
    {
        var report = (await AskAsync("TEST3000" + last, "VISA00030"))!;

        Assert.Equal(findings, report.Findings);
        Assert.Equal(last != '5', report.IsAdult);
        Assert.Equal(("sandbox-verification-company", "Omar Testperson", "UTO"), (report.Provider, report.Name, report.Nationality));
        Assert.Matches("^chk_[0-9a-f]{32}$", report.Reference);
        Assert.Matches("^person_[0-9a-f]{24}$", report.PersonReference);
    }

    [Fact]
    public async Task APassportThatDoesNotExist_AndACompanyThatDoesNotAnswer()
    {
        Assert.Null(await AskAsync("TEST12340", "VISA00030"));
        await Assert.ThrowsAsync<TimeoutException>(() => AskAsync("TEST12349", "VISA00030"));
    }

    [Theory]
    [InlineData("VISA00000", 0)]
    [InlineData("VISA99901", 1)]
    [InlineData("VISA00098", 98)]
    [InlineData("VISA00099", -1)]
    public async Task TheEndOfTheVisa_SaysForHowManyDaysItRuns(string visa, int days)
    {
        Assert.Equal(TestPeople.Today.AddDays(days), (await AskAsync("TEST12341", visa))!.VisaUntil);

        _time.Advance(TimeSpan.FromHours(12)); // it is still the same day in Greenwich, and the next one in India
        Assert.Equal(TestPeople.Today.AddDays(days + 1), (await AskAsync("TEST12341", visa))!.VisaUntil);
    }

    [Fact]
    public async Task ThePassport_IsThePerson_WhateverTheVisa()
    {
        var first = (await AskAsync("TEST12341", "VISA00030"))!;
        var again = (await AskAsync("test-12341", "VISA00077"))!;
        var other = (await AskAsync("TEST12342", "VISA00030"))!;

        Assert.Equal((first.PersonReference, first.Name), (again.PersonReference, again.Name));
        Assert.NotEqual(first.Reference, again.Reference);
        Assert.NotEqual(first.PersonReference, other.PersonReference);
        Assert.DoesNotContain("12341", first.PersonReference, StringComparison.Ordinal);
        Assert.Equal(10, new HashSet<string>(await Task.WhenAll(Enumerable.Range(0, 10).Select(async digit => (await AskAsync($"TEST{digit}0001", "VISA00030"))!.Name))).Count);
    }

    [Theory]
    [InlineData("Z1234567", "VISA00030")]
    [InlineData("TEST12341", "V1234567")]
    [InlineData("TEST1234", "VISA00030")]
    [InlineData("TEST123411", "VISA00030")]
    [InlineData("XTEST12341", "VISA00030")]
    [InlineData("TEST1234X", "VISA00030")]
    [InlineData("TEST12341", "VISA0030")]
    [InlineData("TEST12341", "VISA000300")]
    [InlineData("TEST12341", "XVISA00030")]
    [InlineData("VISA00030", "TEST12341")]
    public async Task PapersThatMayBeReal_AreRefused(string passport, string visa)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => AskAsync(passport, visa));

        Assert.Equal("TEST_PEOPLE_ONLY", refusal.Code);
        Assert.EndsWith("What you entered was not kept or sent anywhere.", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(passport[^4..], refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheListOfTestPapers_CoversEveryEnd()
    {
        Assert.Equal(["1 to 4", "5", "6", "7", "8", "9", "0"], SandboxPeople.Passports.Select(rule => rule.Ends));
        Assert.Equal(["00", "01 to 98", "99"], SandboxPeople.Visas.Select(rule => rule.Ends));
    }

    private Task<PersonReport?> AskAsync(string passport, string visa) =>
        _company.CheckAsync(PapersNumber.ReadPassport(passport), PapersNumber.ReadVisa(visa), CancellationToken.None);
}
