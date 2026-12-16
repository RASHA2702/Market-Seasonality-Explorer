using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Tests;

public sealed class MerchantFeeTermsTests
{
    [Fact]
    public void AMerchantWithNoTerms_GetsTheGatewaysPolicyUnchanged()
    {
        var gateway = Fixtures.Policy with { GstBasisPoints = 1_800, FixedServiceFee = 1m };

        Assert.False(MerchantFeeTerms.None.IsCustom);
        Assert.Same(gateway, MerchantFeeTerms.None.ApplyTo(gateway, "client-a"));
    }

    [Fact]
    public void ThePercentageAlone_ReplacesTheGatewaysPercentage_AndKeepsTheRest()
    {
        var gateway = Fixtures.Policy with { GstBasisPoints = 1_800, FixedServiceFee = 1m, MinimumServiceFee = 5m };

        var policy = new MerchantFeeTerms(ServiceFeeBasisPoints: 100).ApplyTo(gateway, "client-a");

        Assert.Equal((100, 1m, 5m, 1_800), (policy.ServiceFeeBasisPoints, policy.FixedServiceFee, policy.MinimumServiceFee, policy.GstBasisPoints));
    }

    [Fact]
    public void AFixedFeeAlone_AndAMinimumFeeAlone_EachReplaceOnlyThemselves()
    {
        var gateway = Fixtures.Policy with { FixedServiceFee = 1m, MinimumServiceFee = 5m };

        var fixedOnly = new MerchantFeeTerms(FixedFee: 3m).ApplyTo(gateway, "client-a");
        var minimumOnly = new MerchantFeeTerms(MinimumFee: 9m).ApplyTo(gateway, "client-a");

        Assert.Equal((150, 3m, 5m), (fixedOnly.ServiceFeeBasisPoints, fixedOnly.FixedServiceFee, fixedOnly.MinimumServiceFee));
        Assert.Equal((150, 1m, 9m), (minimumOnly.ServiceFeeBasisPoints, minimumOnly.FixedServiceFee, minimumOnly.MinimumServiceFee));
    }

    [Fact]
    public void ZeroIsATermToo_ItRemovesTheGatewaysFixedFee()
    {
        var gateway = Fixtures.Policy with { FixedServiceFee = 3m };

        var policy = new MerchantFeeTerms(FixedFee: 0m).ApplyTo(gateway, "client-a");

        Assert.Equal(0m, policy.FixedServiceFee);
    }

    [Fact]
    public void AMerchantsOwnTerms_AddItsNameToThePolicyVersion_SoAQuoteShowsTheyApplied()
    {
        var policy = new MerchantFeeTerms(ServiceFeeBasisPoints: 100).ApplyTo(Fixtures.Policy, "client-a");

        Assert.Equal("test-1/client-a", policy.Version);
        Assert.True(new MerchantFeeTerms(ServiceFeeBasisPoints: 100).IsCustom);
    }

    [Fact]
    public void ATermsPolicyThatFailsItsOwnChecks_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MerchantFeeTerms(FixedFee: -1m).ApplyTo(Fixtures.Policy, "client-a"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9_999)]
    public void APercentageInRange_HasNoProblems(int basisPoints)
    {
        Assert.Empty(new MerchantFeeTerms(ServiceFeeBasisPoints: basisPoints).Problems());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10_000)]
    public void APercentageOutOfRange_IsAProblem_AndTheMessageNamesTheSetting(int basisPoints)
    {
        var problem = Assert.Single(new MerchantFeeTerms(ServiceFeeBasisPoints: basisPoints).Problems());

        Assert.Contains("ServiceFeeBasisPoints", problem, StringComparison.Ordinal);
        Assert.Contains("0 and 9,999", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.01")]
    [InlineData("10000")]
    public void AFeeAmountInRange_HasNoProblems(string amount)
    {
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Empty(new MerchantFeeTerms(FixedFee: value, MinimumFee: value).Problems());
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("10000.01")]
    [InlineData("2.005")]
    public void AFeeAmountOutOfRange_IsAProblemForEachSettingItIsGivenTo(string amount)
    {
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

        var problems = new MerchantFeeTerms(FixedFee: value, MinimumFee: value).Problems();

        Assert.Equal(2, problems.Count);
        Assert.Contains("FixedFee", problems[0], StringComparison.Ordinal);
        Assert.Contains("MinimumFee", problems[1], StringComparison.Ordinal);
    }
}
