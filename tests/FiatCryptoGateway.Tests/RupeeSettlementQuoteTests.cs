using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Tests;

/// <summary>Quotes for a merchant who is paid in rupees: what is taken from the price, and which payout network is chosen.</summary>
public sealed class RupeeSettlementQuoteTests
{
    public static TheoryData<decimal, PayoutRail, string, string> NetworkByAmount => new()
    {
        { 10_000m, PayoutRail.Upi, "0.00", "9773.00" },           // under the UPI limit, and UPI is free
        { 120_000m, PayoutRail.Imps, "5.00", "117271.00" },       // past the UPI limit: 120,000 - 600 - 1,800 - 324 = 117,276, less 5
        { 600_000m, PayoutRail.Rtgs, "25.00", "586355.00" },      // past the IMPS limit: 600,000 - 3,000 - 9,000 - 1,620 = 586,380, less 25
    };

    [Fact]
    public void ForAMerchantPaidInRupees_TheSpreadFeeGstAndPayoutChargeComeOutOfThePrice()
    {
        var quote = CryptoFixtures.RupeeQuote(10_000m);
        var terms = Assert.IsType<RupeeTerms>(quote.Settlement);

        Assert.Equal("10000.00", quote.Price.ToFixedString());
        Assert.Equal("118.000000", quote.PayAmount.ToFixedString());      // what the customer sends is priced as it always was
        Assert.Equal("50.00", terms.Spread.ToFixedString());              // 0.5% of 10,000
        Assert.Equal("150.00", terms.ServiceFee.ToFixedString());         // 1.5%
        Assert.Equal("27.00", terms.Gst.ToFixedString());                 // 18% of the fee
        Assert.Equal("0.00", terms.PayoutFee.ToFixedString());            // UPI is free
        Assert.Equal("9773.00", terms.Amount.ToFixedString());            // what reaches the merchant's bank
        Assert.Equal(PayoutRail.Upi, terms.Rail);
        Assert.Equal("118.00", quote.PivotAmount.ToFixedString());
        Assert.Equal(Fixtures.Start.Add(CryptoFixtures.PaymentWindow), quote.PayBy);
    }

    [Theory]
    [MemberData(nameof(NetworkByAmount))]
    public void TheNetwork_IsTheFirstOneWhoseLimitsHoldWhatTheMerchantIsLeftWith(decimal inr, PayoutRail rail, string payoutFee, string amount)
    {
        var terms = (RupeeTerms)CryptoFixtures.RupeeQuote(inr).Settlement;

        Assert.Equal((rail, payoutFee, amount), (terms.Rail, terms.PayoutFee.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void TheNetworksAreTriedInTheOrderGiven_NotInTheOrderOfTheirLimits()
    {
        // The same amount, with NEFT preferred: it is used because it is first and it fits, though UPI would also have taken it.
        var neftFirst = CryptoFixtures.RupeePolicy with { Rails = [.. CryptoFixtures.RupeePolicy.Rails.Reverse()] };

        var terms = (RupeeTerms)Calculate(10_000m, neftFirst).Settlement;

        Assert.Equal((PayoutRail.Neft, "2.00", "9771.00"), (terms.Rail, terms.PayoutFee.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void TheLimit_IsMeasuredAfterTheNetworksOwnCharge()
    {
        var policy = CryptoFixtures.RupeePolicy with
        {
            SpreadBasisPoints = 0,
            Rails =
            [
                new PayoutRailRule(PayoutRail.Upi, 1m, 100_000m, 2m),
                new PayoutRailRule(PayoutRail.Imps, 1m, 500_000m, 5m),
            ],
        };
        var noFees = CryptoFixtures.Policy with { ServiceFeeBasisPoints = 0, GstBasisPoints = 0 };

        var atTheLimit = (RupeeTerms)Calculate(100_002m, policy, noFees).Settlement;        // 100,002 less UPI's 2 is exactly 100,000
        var aPaisaOver = (RupeeTerms)Calculate(100_002.01m, policy, noFees).Settlement;      // 100,000.01 does not fit UPI

        Assert.Equal((PayoutRail.Upi, "100000.00"), (atTheLimit.Rail, atTheLimit.Amount.ToFixedString()));
        Assert.Equal((PayoutRail.Imps, "99997.01"), (aPaisaOver.Rail, aPaisaOver.Amount.ToFixedString()));
    }

    [Fact]
    public void TheMinimum_IsMeasuredAfterTheNetworksOwnCharge_TooAndIsIncluded()
    {
        var policy = CryptoFixtures.RupeePolicy with { SpreadBasisPoints = 0, Rails = [new PayoutRailRule(PayoutRail.Imps, 1_000m, 500_000m, 5m)] };
        var noFees = CryptoFixtures.Policy with { ServiceFeeBasisPoints = 0, GstBasisPoints = 0 };

        var refusal = Assert.Throws<GatewayRuleException>(() => Calculate(1_004m, policy, noFees));       // 1,004 less 5 is 999: below the minimum
        var exactly = (RupeeTerms)Calculate(1_005m, policy, noFees).Settlement;                            // 1,005 less 5 is exactly the minimum

        Assert.Equal("PAYOUT_AMOUNT_NOT_SUPPORTED", refusal.Code);
        Assert.Equal("1000.00", exactly.Amount.ToFixedString());
    }

    [Fact]
    public void TheFiguresAlwaysAddUpToThePrice_ToTheLastPaisa()
    {
        foreach (var gstBasisPoints in new[] { 0, 1_800 })
        {
            foreach (var amount in new[] { 1_234.57m, 5_000.01m, 99_999.99m, 147_461.33m, 600_000m, 847_457.62m })
            {
                var policy = CryptoFixtures.Policy with { GstBasisPoints = gstBasisPoints };

                var quote = Calculate(amount, CryptoFixtures.RupeePolicy, policy);

                var terms = Assert.IsType<RupeeTerms>(quote.Settlement);
                Assert.Equal(quote.Price, terms.Spread.Add(terms.ServiceFee).Add(terms.Gst).Add(terms.PayoutFee).Add(terms.Amount));
                Assert.True(terms.Amount.IsPositive);
            }
        }
    }

    [Fact]
    public void WithoutGst_NoGstIsTaken_AndWithoutASpread_NoSpreadIs()
    {
        var policy = CryptoFixtures.RupeePolicy with { SpreadBasisPoints = 0 };
        var noGst = CryptoFixtures.Policy with { GstBasisPoints = 0 };

        var terms = (RupeeTerms)Calculate(10_000m, policy, noGst).Settlement;

        Assert.Equal(("0.00", "150.00", "0.00", "9850.00"), (terms.Spread.ToFixedString(), terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void TheGatewaysShare_IsRoundedUp_SoItIsNeverShortAPaisa()
    {
        // 1,234.57: 0.5% is 6.17285 (6.18), 1.5% is 18.51855 (18.52), and 18% of 18.52 is 3.3336 (3.34).
        var terms = (RupeeTerms)CryptoFixtures.RupeeQuote(1_234.57m).Settlement;

        Assert.Equal(("6.18", "18.52", "3.34", "1206.53"), (terms.Spread.ToFixedString(), terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void TheSettlementPolicy_DoesNotChangeWhatTheCustomerSends()
    {
        var inStablecoin = CryptoFixtures.Quote(10_000m);
        var inRupees = CryptoFixtures.RupeeQuote(10_000m);

        Assert.Equal((inStablecoin.PayAmount, inStablecoin.MarketRate, inStablecoin.PivotAmount), (inRupees.PayAmount, inRupees.MarketRate, inRupees.PivotAmount));
        Assert.IsType<StablecoinTerms>(inStablecoin.Settlement);
    }

    [Fact]
    public void AnAmountNoNetworkCanTake_IsRefused()
    {
        var upiOnly = CryptoFixtures.RupeePolicy with { Rails = [new PayoutRailRule(PayoutRail.Upi, 1m, 100_000m, 0m)] };

        var refusal = Assert.Throws<GatewayRuleException>(() => Calculate(150_000m, upiOnly));

        Assert.Equal("PAYOUT_AMOUNT_NOT_SUPPORTED", refusal.Code);
    }

    [Fact]
    public void ANetworkChargeThatEatsTheWholeAmount_CannotBeUsed()
    {
        var dear = CryptoFixtures.RupeePolicy with { Rails = [new PayoutRailRule(PayoutRail.Imps, 1m, 500_000m, 1_000m)] };

        var refusal = Assert.Throws<GatewayRuleException>(() => Calculate(1_000m, dear));

        Assert.Equal("PAYOUT_AMOUNT_NOT_SUPPORTED", refusal.Code);
    }

    [Fact]
    public void ANetworkChargeThatLeavesTheMerchantNothing_CannotBeUsedEither()
    {
        // 1,000 less 5.00 spread, 15.00 fee and 2.70 GST leaves 977.30: a network that charges exactly that leaves nothing.
        var exact = CryptoFixtures.RupeePolicy with { Rails = [new PayoutRailRule(PayoutRail.Imps, 0m, 500_000m, 977.30m)] };

        var refusal = Assert.Throws<GatewayRuleException>(() => Calculate(1_000m, exact));

        Assert.Equal("PAYOUT_AMOUNT_NOT_SUPPORTED", refusal.Code);
    }

    [Theory]
    [InlineData(9_000, "AMOUNT_TOO_SMALL")]       // the spread (20%) and a 90% fee take more than the whole price
    [InlineData(8_000, "AMOUNT_TOO_SMALL")]       // ... and exactly all of it: the merchant would be left with nothing
    public void AnAmountThatDoesNotCoverTheSpreadTheFeeAndTheGst_IsRefused(int feeBasisPoints, string code)
    {
        var steep = CryptoFixtures.Policy with { ServiceFeeBasisPoints = feeBasisPoints, GstBasisPoints = 0 };
        var policy = CryptoFixtures.RupeePolicy with { SpreadBasisPoints = 2_000 };

        var refusal = Assert.Throws<GatewayRuleException>(() => Calculate(10_000m, policy, steep));

        Assert.Equal(code, refusal.Code);
    }

    [Fact]
    public void ThePrice_MustBeInTheCurrencyTheMerchantIsPaidIn()
    {
        var inDollars = CryptoFixtures.Inputs() with
        {
            Price = new Money(100m, Fixtures.Usd),
            PricePath = [new PriceObservation(Fixtures.Usd.Id, Fixtures.Usdc.Id, 1m, Fixtures.Start, Fixtures.Start, "test")],
            RupeeSettlement = CryptoFixtures.RupeePolicy,
        };

        var refusal = Assert.Throws<GatewayRuleException>(() => CryptoPaymentQuoteCalculator.Calculate(inDollars));

        Assert.Equal("PRICE_MUST_BE_IN_SETTLEMENT_CURRENCY", refusal.Code);
    }

    [Fact]
    public void APolicyThatMakesNoSense_IsRefused()
    {
        var upi = new PayoutRailRule(PayoutRail.Upi, 1m, 100_000m, 0m);
        var policies = new[]
        {
            CryptoFixtures.RupeePolicy with { SpreadBasisPoints = -1 },
            CryptoFixtures.RupeePolicy with { SpreadBasisPoints = 2_001 },
            CryptoFixtures.RupeePolicy with { Rails = [] },
            CryptoFixtures.RupeePolicy with { Rails = [upi, upi] },
            CryptoFixtures.RupeePolicy with { Rails = [upi with { MinimumAmount = -1m }] },
            CryptoFixtures.RupeePolicy with { Rails = [upi with { MaximumAmount = 0.5m }] },
            CryptoFixtures.RupeePolicy with { Rails = [upi with { Fee = -1m }] },
        };

        foreach (var policy in policies)
        {
            Assert.Equal("INVALID_POLICY", Assert.Throws<GatewayRuleException>(() => Calculate(10_000m, policy)).Code);
        }
    }

    [Fact]
    public void TheEdgesOfASensiblePolicy_AreAccepted()
    {
        var widest = CryptoFixtures.RupeePolicy with { SpreadBasisPoints = 2_000 };
        var none = CryptoFixtures.RupeePolicy with { SpreadBasisPoints = 0 };
        var exactLimits = CryptoFixtures.RupeePolicy with { Rails = [new PayoutRailRule(PayoutRail.Upi, 9_773m, 9_773m, 0m)] };

        Assert.Equal("2000.00", ((RupeeTerms)Calculate(10_000m, widest).Settlement).Spread.ToFixedString());
        Assert.Equal("0.00", ((RupeeTerms)Calculate(10_000m, none).Settlement).Spread.ToFixedString());
        Assert.Equal(PayoutRail.Upi, ((RupeeTerms)Calculate(10_000m, exactLimits).Settlement).Rail);      // minimum and maximum are both inclusive
    }

    private static CryptoPaymentQuote Calculate(decimal inr, RupeeSettlementPolicy rupees, PricingPolicy? policy = null) =>
        CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs(inr) with { Policy = policy ?? CryptoFixtures.Policy, RupeeSettlement = rupees });

    private static CryptoPaymentQuote Calculate(decimal inr, PayoutRailRule[] rules) => Calculate(inr, CryptoFixtures.RupeePolicy with { Rails = rules });
}
