using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.CryptoPayments;
using Microsoft.Extensions.Configuration;

namespace FiatCryptoGateway.Tests;

/// <summary>The settings for paying merchants in rupees: the spread, the payout networks in order, and the retries.</summary>
public sealed class RupeeSettlementOptionsTests
{
    public static TheoryData<string> NotNetworks => new()
    {
        "Upi",
        "Upi:1-2",
        "Upi:1:2:3",
        "Cash:1-2:0",
        "5:1-2:0",
        "Upi:a-b:0",
        "Upi:1-2:x",
        "Upi:1-:0",
        "Upi::0",
        ":1-2:0",
        "0:1-2:0",                      // a number is not a name, even the number of a network (Upi is 0, Imps is 1, Rtgs is 3)
        "1:1-2:0",
        "3:1-2:0",
        "Upi:1-2:0:9",                  // one part too many
        "Upi:1-2-3:0",
        "Upi:1-1e5:0",                  // only plain numbers: no exponent, no sign
        "Upi:1e1-5:0",
        "Upi:1-5:1e0",
        "Upi:+1-5:0",
        "Upi:1-+5:0",
        "Upi:1-5:+1",
        "Upi:1-5:0x1",
    };

    [Fact]
    public void TheDefaults_AreTheWorkingAssumptions()
    {
        var options = new RupeeSettlementOptions();

        var policy = options.ToPolicy();

        Assert.Equal(("INR", 50), (policy.Currency, policy.SpreadBasisPoints));
        Assert.Equal(
            [
                new PayoutRailRule(PayoutRail.Upi, 1m, 100_000m, 0m),
                new PayoutRailRule(PayoutRail.Imps, 1m, 500_000m, 5m),
                new PayoutRailRule(PayoutRail.Rtgs, 200_000m, 100_000_000m, 25m),
                new PayoutRailRule(PayoutRail.Neft, 1m, 100_000_000m, 2m),
            ],
            policy.Rails);
        Assert.Equal((15, 5, TimeSpan.FromMinutes(15)), (options.PayoutRetryMinutes, options.MaximumPayoutAttempts, options.PayoutRetryAfter));
        Assert.True(new RupeeSettlementOptionsValidator(Fixtures.Catalog).Validate(null, options).Succeeded);
    }

    [Fact]
    public void TheNetworks_AreReadInTheOrderGiven_WhateverTheCaseOrSpacing()
    {
        var options = new RupeeSettlementOptions { SpreadBasisPoints = 0, Rails = "neft : 10 - 1000.50 : 1.5 ,UPI:1-5000:0" };

        var policy = options.ToPolicy();

        Assert.Equal(0, policy.SpreadBasisPoints);
        Assert.Equal([new PayoutRailRule(PayoutRail.Neft, 10m, 1_000.50m, 1.5m), new PayoutRailRule(PayoutRail.Upi, 1m, 5_000m, 0m)], policy.Rails);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoSetting_OrABlankOne_MeansTheDefaultNetworks(string? text)
    {
        var defaults = new RupeeSettlementOptions().ToPolicy().Rails;

        var policy = new RupeeSettlementOptions { Rails = text }.ToPolicy();

        Assert.Equal(4, policy.Rails.Count);
        Assert.Equal(defaults, policy.Rails);
        Assert.Equal([PayoutRail.Upi, PayoutRail.Imps, PayoutRail.Rtgs, PayoutRail.Neft], policy.Rails.Select(rule => rule.Rail));
    }

    [Theory]
    [InlineData("Upi:1-5000:0,")]
    [InlineData(",Upi:1-5000:0")]
    [InlineData("Upi:1-5000:0,,")]
    [InlineData(" , Upi:1-5000:0 , ")]
    public void StrayCommasAndSpaces_AreIgnored(string text)
    {
        var policy = new RupeeSettlementOptions { Rails = text }.ToPolicy();

        Assert.Equal([new PayoutRailRule(PayoutRail.Upi, 1m, 5_000m, 0m)], policy.Rails);
    }

    [Theory]
    [InlineData("Upi : 1 - 5000 : 0", 1, 5_000, 0)]
    [InlineData("Upi:1-5000:0", 1, 5_000, 0)]
    [InlineData("Upi:0.50-5000.25:0.05", 0.50, 5_000.25, 0.05)]
    [InlineData("Upi:.5-5000.:0", 0.5, 5_000, 0)]
    public void Amounts_AreReadAsPlainNumbers_WithOrWithoutSpacesAndDecimals(string text, double minimum, double maximum, double charge)
    {
        var policy = new RupeeSettlementOptions { Rails = text }.ToPolicy();

        Assert.Equal([new PayoutRailRule(PayoutRail.Upi, (decimal)minimum, (decimal)maximum, (decimal)charge)], policy.Rails);
    }

    [Theory]
    [MemberData(nameof(NotNetworks))]
    public void ASettingThatIsNotANetwork_IsRefused_AndSaysHowToWriteOne(string text)
    {
        var options = new RupeeSettlementOptions { Rails = text };

        var refusal = Assert.Throws<GatewayRuleException>(() => options.ToPolicy());

        Assert.Equal("INVALID_SETTING", refusal.Code);
        Assert.Contains("Rail:minimum-maximum:charge", refusal.Message, StringComparison.Ordinal);
        Assert.True(new RupeeSettlementOptionsValidator(Fixtures.Catalog).Validate(null, options).Failed);
    }

    [Theory]
    [InlineData("Upi:1-100:0, Upi:1-200:0")]            // a network twice
    [InlineData("Upi:200-100:0")]                       // limits that do not make sense
    [InlineData("Upi:1-100:-1")]                        // a negative charge
    [InlineData("Upi:-5-100:0")]                        // a negative minimum reads as an extra dash
    public void Networks_ThatMakeNoSense_AreRefused(string text)
    {
        var options = new RupeeSettlementOptions { Rails = text };

        Assert.ThrowsAny<Exception>(() => options.ToPolicy());
        Assert.True(new RupeeSettlementOptionsValidator(Fixtures.Catalog).Validate(null, options).Failed);
    }

    [Theory]
    [InlineData(-1, 15, 5, null, false)]
    [InlineData(0, 15, 5, null, true)]
    [InlineData(2_000, 15, 5, null, true)]
    [InlineData(2_001, 15, 5, null, false)]
    [InlineData(50, 0, 5, null, false)]
    [InlineData(50, 1, 5, null, true)]
    [InlineData(50, 1_440, 5, null, true)]
    [InlineData(50, 1_441, 5, null, false)]
    [InlineData(50, 15, 0, null, false)]
    [InlineData(50, 15, 1, null, true)]
    [InlineData(50, 15, 20, null, true)]
    [InlineData(50, 15, 21, null, false)]
    [InlineData(50, 15, 5, "Upi:1-100.5:0", true)]
    [InlineData(50, 15, 5, "Upi:1-100.555:0", false)]          // a paisa is the smallest unit
    [InlineData(50, 15, 5, "Upi:0.001-100:0", false)]
    [InlineData(50, 15, 5, "Upi:1-100:0.005", false)]
    [InlineData(50, 15, 5, "Rtgs:1-1000000000000:0", true)]
    [InlineData(50, 15, 5, "Rtgs:1-1000000000001:0", false)]    // more than any network takes: probably a slip of the finger
    public void TheLimits_OfEachSetting_AreChecked(int spread, int retryMinutes, int attempts, string? rails, bool valid)
    {
        var options = new RupeeSettlementOptions { SpreadBasisPoints = spread, PayoutRetryMinutes = retryMinutes, MaximumPayoutAttempts = attempts, Rails = rails };

        Assert.Equal(valid, new RupeeSettlementOptionsValidator(Fixtures.Catalog).Validate(null, options).Succeeded);
    }

    [Fact]
    public void TheSettings_AreReadFromConfiguration()
    {
        var options = new RupeeSettlementOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SpreadBasisPoints"] = "75",
                ["Rails"] = "Imps:1-200000:4",
                ["PayoutRetryMinutes"] = "30",
                ["MaximumPayoutAttempts"] = "3",
            })
            .Build()
            .Bind(options);

        Assert.Equal((75, 30, 3), (options.SpreadBasisPoints, options.PayoutRetryMinutes, options.MaximumPayoutAttempts));
        Assert.Equal([new PayoutRailRule(PayoutRail.Imps, 1m, 200_000m, 4m)], options.ToPolicy().Rails);
        Assert.Equal("Gateway:RupeeSettlement", RupeeSettlementOptions.SectionName);
        Assert.Equal("INR", RupeeSettlementOptions.Currency);
    }

    [Fact]
    public void AValidatorNeedsTheCatalog_AndOptions()
    {
        Assert.Throws<ArgumentNullException>(() => new RupeeSettlementOptionsValidator(Fixtures.Catalog).Validate(null, null!));
    }

    [Theory]
    [InlineData("BENEFICIARY_RETURNED", "PAYOUT_DESTINATION_REJECTED")]
    [InlineData("ACCOUNT_CLOSED", "PAYOUT_DESTINATION_REJECTED")]
    [InlineData("INVALID_BENEFICIARY", "PAYOUT_DESTINATION_REJECTED")]
    [InlineData("NETWORK_TIMEOUT", "PAYOUT_NETWORK_UNAVAILABLE")]
    [InlineData("NETWORK_UNAVAILABLE", "PAYOUT_NETWORK_UNAVAILABLE")]
    [InlineData("LIMIT_EXCEEDED", "PAYOUT_LIMIT_EXCEEDED")]
    [InlineData("SOMETHING_NEW_AT_THE_BANK", "PAYOUT_FAILED")]
    [InlineData("", "PAYOUT_FAILED")]
    [InlineData(null, "PAYOUT_FAILED")]
    public void ANetworksOwnCode_BecomesOneOfAFewReasonsAMerchantMaySee(string? networkCode, string reason)
    {
        Assert.Equal(reason, PayoutFailureReasons.For(networkCode));
    }

    [Theory]
    [InlineData("PAYOUT_NETWORK_UNAVAILABLE", true)]
    [InlineData("PAYOUT_FAILED", true)]
    [InlineData("PAYOUT_DESTINATION_REJECTED", false)]      // the account sent it back: waiting will not change that
    [InlineData("PAYOUT_LIMIT_EXCEEDED", false)]
    [InlineData("NETWORK_TIMEOUT", false)]                  // a network's own code is not a reason; only the four are
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAFailureThatCanPass_IsTriedAgainWithoutAPerson(string? reason, bool worthRetrying)
    {
        Assert.Equal(worthRetrying, PayoutFailureReasons.IsWorthRetrying(reason));
    }
}
