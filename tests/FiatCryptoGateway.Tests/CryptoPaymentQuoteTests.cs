using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Tests;

public sealed class CryptoPaymentQuoteTests
{
    [Fact]
    public void Quote_PricesInTheStablecoin_AndTakesFeeGstAndNetworkFeeFromIt()
    {
        var quote = CryptoFixtures.Quote(10_000m);
        var terms = Assert.IsType<StablecoinTerms>(quote.Settlement);

        Assert.Equal("10000.00", quote.Price.ToFixedString());
        Assert.Equal("118.000000", quote.PayAmount.ToFixedString());      // 10,000 INR x 0.0118, no spread on a pay-in
        Assert.Equal(0.0118m, quote.MarketRate);
        Assert.Equal("1.770000", terms.ServiceFee.ToFixedString());       // 1.5% of 118
        Assert.Equal("0.318600", terms.Gst.ToFixedString());              // 18% of the 1.77
        Assert.Equal("1.500000", terms.NetworkFee.ToFixedString());
        Assert.Equal("114.411400", terms.Amount.ToFixedString());         // what the merchant receives
        Assert.Equal("118.00", quote.PivotAmount.ToFixedString());        // limits follow what the customer sends
        Assert.Equal(Fixtures.Start.Add(CryptoFixtures.PaymentWindow), quote.PayBy);
        Assert.Equal("test-1", quote.PricingPolicyVersion);
        Assert.Equal(Fixtures.ClientId, quote.ClientId);
    }

    [Fact]
    public void Quote_FiguresAlwaysAddUp_WithAndWithoutGst_AndWithoutANetworkFee()
    {
        foreach (var gstBasisPoints in new[] { 0, 1_800 })
        {
            foreach (var networkFee in new[] { 0m, 1.5m })
            {
                foreach (var amount in new[] { 1_234.57m, 5_000m, 99_999.99m, 847_457.62m })
                {
                    var inputs = CryptoFixtures.Inputs(amount, networkFee) with { Policy = CryptoFixtures.Policy with { GstBasisPoints = gstBasisPoints } };

                    var quote = CryptoPaymentQuoteCalculator.Calculate(inputs);

                    var terms = Assert.IsType<StablecoinTerms>(quote.Settlement);
                    Assert.Equal(quote.PayAmount, terms.ServiceFee.Add(terms.Gst).Add(terms.NetworkFee).Add(terms.Amount));
                }
            }
        }
    }

    [Fact]
    public void WithoutGst_NoGstIsTaken()
    {
        var inputs = CryptoFixtures.Inputs() with { Policy = CryptoFixtures.Policy with { GstBasisPoints = 0 } };

        var terms = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(inputs).Settlement;

        Assert.Equal(("1.770000", "0.000000", "114.730000"), (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void WithoutANetworkFee_TheMerchantKeepsIt()
    {
        var terms = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs(networkFee: 0m)).Settlement;

        Assert.Equal(("0.000000", "115.911400"), (terms.NetworkFee.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void TheAmountToSend_IsRoundedUp_SoTheMerchantIsNeverShort()
    {
        // 1,000.01 INR x 0.011833 = 11.83311833 USDC: a fraction of a micro-USDC cannot be sent, so the customer sends one more.
        var path = new List<PriceObservation>
        {
            new(Fixtures.Inr.Id, Fixtures.Usd.Id, 0.011833m, Fixtures.Start, Fixtures.Start, "test"),
            new(Fixtures.Usd.Id, Fixtures.Usdc.Id, 1m, Fixtures.Start, Fixtures.Start, "test"),
        };

        var quote = CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs(1_000.01m) with { PricePath = path });

        var terms = (StablecoinTerms)quote.Settlement;
        Assert.Equal("11.833119", quote.PayAmount.ToFixedString());
        Assert.Equal("11.83", quote.PivotAmount.ToFixedString());             // the value for limits is rounded down
        Assert.Equal(("0.177497", "0.031950", "10.123672"), (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void Limits_AreMeasuredInThePivotCurrency_AtBothEnds()
    {
        Assert.Equal("10.00", CryptoFixtures.Quote(847.46m).PivotAmount.ToFixedString());
        Assert.Equal("10000.00", CryptoFixtures.Quote(847_457.63m).PivotAmount.ToFixedString());

        Assert.Equal("BELOW_MINIMUM_AMOUNT", Refusal(CryptoFixtures.Inputs(847.45m)));
        Assert.Equal("BELOW_MINIMUM_AMOUNT", Refusal(CryptoFixtures.Inputs(800m)));
        Assert.Equal("ABOVE_MAXIMUM_AMOUNT", Refusal(CryptoFixtures.Inputs(847_500m)));
        Assert.Equal("ABOVE_MAXIMUM_AMOUNT", Refusal(CryptoFixtures.Inputs(900_000m)));
    }

    [Fact]
    public void AnAmountThatCannotCoverTheFeesAndTheNetworkFee_IsRefused()
    {
        // 100 INR is 1.18 USDC: less than the 1.5 USDC network fee on its own.
        var inputs = CryptoFixtures.Inputs(100m) with { Policy = CryptoFixtures.Policy with { MinimumPivotAmount = 0.01m } };

        Assert.Equal("AMOUNT_TOO_SMALL", Refusal(inputs));
    }

    [Fact]
    public void TheMerchantMustBeLeftWithSomething_ZeroIsNotEnough()
    {
        // 118 USDC less the 1.77 fee and 0.3186 GST is 115.9114: a network fee of exactly that leaves the merchant nothing.
        Assert.Equal("AMOUNT_TOO_SMALL", Refusal(CryptoFixtures.Inputs(networkFee: 115.9114m)));

        // One micro-USDC less and the merchant is left with one micro-USDC.
        var terms = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs(networkFee: 115.911399m)).Settlement;
        Assert.Equal("0.000001", terms.Amount.ToFixedString());
    }

    [Fact]
    public void APriceThatIsStale_NotYetAvailable_OrMissing_IsRefused()
    {
        var stale = Fixtures.InrToUsdc(Fixtures.Start.AddSeconds(-31));
        var premature = Fixtures.InrToUsdc(Fixtures.Start, availableAt: Fixtures.Start.AddSeconds(1));

        Assert.Equal("PRICE_STALE", Refusal(CryptoFixtures.Inputs() with { PricePath = stale }));
        Assert.Equal("PRICE_STALE", Refusal(CryptoFixtures.Inputs() with { PivotRoute = CryptoFixtures.UsdcToUsd(Fixtures.Start.AddSeconds(-31)) }));
        Assert.Equal("PRICE_NOT_YET_AVAILABLE", Refusal(CryptoFixtures.Inputs() with { PricePath = premature }));
        Assert.Equal("NO_PRICE_ROUTE", Refusal(CryptoFixtures.Inputs() with { PricePath = [] }));
        Assert.Equal("NO_PRICE_ROUTE", Refusal(CryptoFixtures.Inputs() with { PivotRoute = [] }));
    }

    [Fact]
    public void APriceRoute_ThatDoesNotJoinUpOrEndInTheRightAsset_IsRefused()
    {
        var wrongEnd = new List<PriceObservation> { new(Fixtures.Inr.Id, Fixtures.Usd.Id, 0.0118m, Fixtures.Start, Fixtures.Start, "test") };
        var wrongPivot = new List<PriceObservation> { new(Fixtures.Usd.Id, Fixtures.Usd.Id, 1m, Fixtures.Start, Fixtures.Start, "test") };

        Assert.Equal("PRICE_ROUTE_BROKEN", Refusal(CryptoFixtures.Inputs() with { PricePath = wrongEnd }));
        Assert.Equal("PRICE_ROUTE_BROKEN", Refusal(CryptoFixtures.Inputs() with { PivotRoute = wrongPivot }));
    }

    [Fact]
    public void ThePrice_MustBeAPositiveRealisticFiatAmount_AndThePayAssetMustBeCrypto()
    {
        Assert.Equal("INVALID_AMOUNT", Refusal(CryptoFixtures.Inputs() with { Price = new Money(0m, Fixtures.Inr) }));
        Assert.Equal("INVALID_AMOUNT", Refusal(CryptoFixtures.Inputs() with { Price = new Money(-5m, Fixtures.Inr) }));
        Assert.Equal("INVALID_AMOUNT", Refusal(CryptoFixtures.Inputs() with { Price = new Money(1_000_000_000_000.01m, Fixtures.Inr) }));
        Assert.Equal("ABOVE_MAXIMUM_AMOUNT", Refusal(CryptoFixtures.Inputs() with { Price = new Money(1_000_000_000_000m, Fixtures.Inr) }));   // realistic, but over the limit
        Assert.Equal("PRICE_MUST_BE_FIAT", Refusal(CryptoFixtures.Inputs() with { Price = new Money(10m, Fixtures.Usdc) }));
        Assert.Equal("PAY_ASSET_MUST_BE_CRYPTO", Refusal(CryptoFixtures.Inputs() with { PayAsset = Fixtures.Usd }));
    }

    [Fact]
    public void TheNetworkFee_MustBeNonNegative_AndInTheAssetTheCustomerPaysIn()
    {
        Assert.Throws<ArgumentException>(() =>
            CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs() with { NetworkFee = new Money(1.5m, CryptoFixtures.Usdt) }));
        Assert.Throws<ArgumentException>(() =>
            CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs() with { NetworkFee = new Money(-0.5m, Fixtures.Usdc) }));
    }

    [Fact]
    public void ThePaymentWindow_MustBePositive_AndTheQuoteExpiresWhenItEnds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CryptoPaymentQuoteCalculator.Calculate(CryptoFixtures.Inputs() with { PaymentWindow = TimeSpan.Zero }));

        var quote = CryptoFixtures.Quote();

        Assert.False(quote.IsExpiredAt(quote.PayBy - TimeSpan.FromMilliseconds(1)));
        Assert.True(quote.IsExpiredAt(quote.PayBy));
    }

    [Fact]
    public void TheQuote_KeepsThePriceRouteItWasMadeFrom_ForTheAuditTrail()
    {
        var quote = CryptoFixtures.Quote();

        Assert.Equal(["INR>USD", "USD>USDC@ethereum"], quote.PricePath.Select(step => $"{step.BaseAsset}>{step.QuoteAsset}"));
    }

    [Fact]
    public void AFixedFee_ForAStablecoinPayment_IsConvertedAtTheMarketRate_AndAddedToThePercentage()
    {
        var inputs = CryptoFixtures.Inputs() with { Policy = CryptoFixtures.Policy with { FixedServiceFee = 2m } };

        var terms = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(inputs).Settlement;

        // 1.77 (1.5% of 118) plus 2 rupees at 0.0118 = 0.0236; GST on the whole 1.7936 is 0.322848.
        Assert.Equal(("1.793600", "0.322848", "114.383552"), (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void AMinimumFee_ForAStablecoinPayment_RaisesTheFee_AndTheFiguresStillAddUp()
    {
        var inputs = CryptoFixtures.Inputs() with { Policy = CryptoFixtures.Policy with { MinimumServiceFee = 300m } };

        var quote = CryptoPaymentQuoteCalculator.Calculate(inputs);

        var terms = (StablecoinTerms)quote.Settlement;
        Assert.Equal(("3.540000", "0.637200", "112.322800"), (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString())); // 300 rupees = 3.54 USDC
        Assert.Equal(quote.PayAmount, terms.ServiceFee.Add(terms.Gst).Add(terms.NetworkFee).Add(terms.Amount));
    }

    [Fact]
    public void AFixedAndAMinimumFee_ConvertedToTheStablecoin_AreRoundedUpToTheSmallestUnit()
    {
        // 0.011833 dollars a rupee: 1.01 rupees are 0.01195133 USDC and 300.01 rupees are 3.55001833 USDC, each a fraction too long to send.
        IReadOnlyList<PriceObservation> path =
        [
            new(Fixtures.Inr.Id, Fixtures.Usd.Id, 0.011833m, Fixtures.Start, Fixtures.Start, "test"),
            new(Fixtures.Usd.Id, Fixtures.Usdc.Id, 1m, Fixtures.Start, Fixtures.Start, "test"),
        ];
        var withFixedFee = CryptoFixtures.Inputs() with { PricePath = path, Policy = CryptoFixtures.Policy with { FixedServiceFee = 1.01m } };
        var withMinimumFee = CryptoFixtures.Inputs() with { PricePath = path, Policy = CryptoFixtures.Policy with { MinimumServiceFee = 300.01m } };

        var fixedFee = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(withFixedFee).Settlement;
        var minimumFee = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(withMinimumFee).Settlement;

        // 1.77495 (1.5% of 118.33) plus 0.011952; and the minimum, which is higher than the percentage, at 3.550019.
        Assert.Equal(("1.786902", "0.321643", "114.721455"), (fixedFee.ServiceFee.ToFixedString(), fixedFee.Gst.ToFixedString(), fixedFee.Amount.ToFixedString()));
        Assert.Equal(("3.550019", "0.639004", "112.640977"), (minimumFee.ServiceFee.ToFixedString(), minimumFee.Gst.ToFixedString(), minimumFee.Amount.ToFixedString()));
    }

    [Fact]
    public void AFixedOrMinimumFee_DoesNotApplyToAStablecoinPaymentPricedInDollars_OnlyThePercentageDoes()
    {
        var inputs = CryptoFixtures.Inputs() with
        {
            Price = new Money(100m, Fixtures.Usd),
            PricePath = [new(Fixtures.Usd.Id, Fixtures.Usdc.Id, 1m, Fixtures.Start, Fixtures.Start, "test")],
            Policy = CryptoFixtures.Policy with { FixedServiceFee = 2m, MinimumServiceFee = 300m },
        };

        var terms = (StablecoinTerms)CryptoPaymentQuoteCalculator.Calculate(inputs).Settlement;

        Assert.Equal("1.500000", terms.ServiceFee.ToFixedString());   // 1.5% of 100 USDC
    }

    [Fact]
    public void AFixedFee_ForAPaymentPaidOutInRupees_IsAddedToThePercentage()
    {
        var inputs = CryptoFixtures.Inputs() with
        {
            RupeeSettlement = CryptoFixtures.RupeePolicy,
            Policy = CryptoFixtures.Policy with { FixedServiceFee = 2m },
        };

        var terms = (RupeeTerms)CryptoPaymentQuoteCalculator.Calculate(inputs).Settlement;

        // 10,000 less the 50 spread, the 152 fee (150 and the 2), the 27.36 GST on it, and nothing for UPI.
        Assert.Equal(("152.00", "27.36", "9770.64"), (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    [Fact]
    public void AMinimumFee_ForAPaymentPaidOutInRupees_RaisesTheFee()
    {
        var inputs = CryptoFixtures.Inputs() with
        {
            RupeeSettlement = CryptoFixtures.RupeePolicy,
            Policy = CryptoFixtures.Policy with { MinimumServiceFee = 300m },
        };

        var terms = (RupeeTerms)CryptoPaymentQuoteCalculator.Calculate(inputs).Settlement;

        Assert.Equal(("300.00", "54.00", "9596.00"), (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.Amount.ToFixedString()));
    }

    private static string Refusal(CryptoPaymentQuoteInputs inputs) =>
        Assert.Throws<GatewayRuleException>(() => CryptoPaymentQuoteCalculator.Calculate(inputs)).Code;
}
