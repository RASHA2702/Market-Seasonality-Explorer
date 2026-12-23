using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>The simulated verification company: it knows the published test businesses and nothing else.</summary>
public sealed class SandboxBusinessVerifierTests
{
    private const string Merchant = "Acme Books";
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly SandboxBusinessVerifier _verifier = new();

    [Theory]
    [InlineData(SandboxBusinesses.Clean, "Acme Books", NameMatch.Matched, null)]
    [InlineData(SandboxBusinesses.SimilarName, "Acme Books Enterprises", NameMatch.Similar, null)]
    [InlineData(SandboxBusinesses.DifferentName, "Unrelated Test Traders", NameMatch.Different, null)]
    [InlineData(SandboxBusinesses.OwnerInPublicOffice, "Acme Books", NameMatch.Matched, BusinessFinding.OwnerInPublicOffice)]
    [InlineData(SandboxBusinesses.AddressNotConfirmed, "Acme Books", NameMatch.Matched, BusinessFinding.AddressNotConfirmed)]
    [InlineData(SandboxBusinesses.OnSanctionsList, "Acme Books", NameMatch.Matched, BusinessFinding.OnSanctionsList)]
    public async Task EachTestBusiness_StandsForOneOutcome(string number, string registeredName, NameMatch match, BusinessFinding? finding)
    {
        var report = (await AskAsync(number))!;

        Assert.Equal((SandboxBusinesses.Provider, registeredName, match), (report.Provider, report.RegisteredName, NameMatcher.Compare(Merchant, report.RegisteredName)));
        Assert.Equal(finding is null ? [] : [finding.Value], report.Findings);
    }

    [Fact]
    public async Task OneIsNotFound_AndForOneTheCompanyDoesNotAnswer()
    {
        Assert.Null(await AskAsync(SandboxBusinesses.NotFound));
        await Assert.ThrowsAsync<TimeoutException>(() => AskAsync(SandboxBusinesses.NoAnswer));
    }

    [Fact]
    public async Task TheListEverybodyCanSee_HasEveryTestBusiness_AndEachIsKnown()
    {
        Assert.Equal(
            [
                SandboxBusinesses.Clean, SandboxBusinesses.SimilarName, SandboxBusinesses.DifferentName, SandboxBusinesses.OwnerInPublicOffice,
                SandboxBusinesses.AddressNotConfirmed, SandboxBusinesses.OnSanctionsList, SandboxBusinesses.NotFound, SandboxBusinesses.NoAnswer,
            ],
            SandboxBusinesses.All.Select(business => business.Number));
        Assert.Equal(SandboxBusinesses.All.Count, SandboxBusinesses.All.Select(business => business.Meaning).Distinct().Count());
        foreach (var business in SandboxBusinesses.All.Where(business => business.Number != SandboxBusinesses.NoAnswer))
        {
            await AskAsync(business.Number); // not refused
        }
    }

    [Theory]
    [InlineData("TESTBIZ0009")]
    [InlineData("TESTBIZ00010")]
    [InlineData("ABCDE1234F")]
    [InlineData("U12345AB2020ABC123456")]
    public async Task AnyOtherNumber_IsRefused_WithoutRepeatingIt(string number)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => AskAsync(number));

        Assert.Equal("TEST_BUSINESSES_ONLY", refusal.Code);
        Assert.DoesNotContain(number, refusal.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryCheck_HasAReferenceOfItsOwn_ThatDoesNotGiveTheNumberAway()
    {
        var first = (await AskAsync(SandboxBusinesses.Clean))!.Reference;
        var second = (await AskAsync(SandboxBusinesses.Clean))!.Reference;

        Assert.Matches("^chk_[0-9a-f]{32}$", first);
        Assert.NotEqual(first, second);
    }

    private Task<BusinessReport?> AskAsync(string number) => ((IBusinessVerifier)_verifier).CheckAsync(BusinessNumber.Read(number), Merchant, None);
}
