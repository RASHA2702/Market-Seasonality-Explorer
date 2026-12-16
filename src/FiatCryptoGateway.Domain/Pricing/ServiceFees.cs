using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Domain.Pricing;

/// <summary>
/// The service fee on an amount: the percentage, rounded up, plus the fixed fee, and never less than the minimum fee. The
/// fixed and the minimum fee are set in rupees, so a caller whose fee is in another asset says how much of that asset one
/// rupee buys; with no rate they do not apply, and the fee is the percentage alone.
/// </summary>
internal static class ServiceFees
{
    private const decimal BasisPointsPerUnit = 10_000m;

    public static Money Compute(Money feeBase, PricingPolicy policy, decimal? feeAssetPerRupee)
    {
        var percentage = Money.RoundUp(feeBase.Amount * policy.ServiceFeeBasisPoints / BasisPointsPerUnit, feeBase.Asset);
        if (feeAssetPerRupee is not { } perRupee || (policy.FixedServiceFee == 0m && policy.MinimumServiceFee == 0m))
        {
            return percentage;
        }

        var withFixedFee = percentage.Add(Money.RoundUp(policy.FixedServiceFee * perRupee, feeBase.Asset));
        var minimum = Money.RoundUp(policy.MinimumServiceFee * perRupee, feeBase.Asset);
        return withFixedFee.Amount >= minimum.Amount ? withFixedFee : minimum;
    }

    /// <summary>
    /// How much of the fee's asset one rupee buys, for a payment whose price is in <paramref name="priceAsset"/>: when the price is in
    /// rupees, <paramref name="feeAssetPerPriceUnit"/> (one when the fee is in the price's own asset); none when it is in any other
    /// currency, because a rupee fee cannot be turned into it without guessing a rate.
    /// </summary>
    public static decimal? RupeeRate(Asset priceAsset, decimal feeAssetPerPriceUnit = 1m) =>
        priceAsset.Id == AssetId.Fiat(PricingPolicy.FeeTermsCurrency) ? feeAssetPerPriceUnit : null;
}
