using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Domain.Pricing;

/// <summary>
/// Commercial terms applied to a quote. Basis points: 100 bps = 1%. GST is charged on the whole service fee, on top of it.
/// Order limits are expressed in the pivot currency so they mean the same thing for every fiat currency.
/// The service fee is the percentage plus <paramref name="FixedServiceFee"/>, and never less than <paramref name="MinimumServiceFee"/>;
/// the fixed and the minimum fee are in rupees (<see cref="FeeTermsCurrency"/>) and apply to payments priced in rupees.
/// A merchant may have terms of its own (<see cref="MerchantFeeTerms"/>).
/// </summary>
public sealed record PricingPolicy(
    string Version,
    int ServiceFeeBasisPoints,
    int SpreadBasisPoints,
    TimeSpan QuoteTimeToLive,
    TimeSpan PaymentWindow,
    TimeSpan MaximumPriceAge,
    Asset PivotCurrency,
    decimal MinimumPivotAmount,
    decimal MaximumPivotAmount,
    int GstBasisPoints = 0,
    decimal FixedServiceFee = 0m,
    decimal MinimumServiceFee = 0m)
{
    /// <summary>The currency the fixed and the minimum service fee are set in.</summary>
    public const string FeeTermsCurrency = "INR";

    /// <summary>The most a fixed or a minimum service fee can be, in rupees.</summary>
    public const decimal MaximumFeeAmount = 10_000m;

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Version);
        ArgumentNullException.ThrowIfNull(PivotCurrency);

        if (ServiceFeeBasisPoints is < 0 or >= 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(ServiceFeeBasisPoints), "The service fee must be between 0 and 9,999 basis points.");
        }

        if (SpreadBasisPoints is < 0 or >= 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(SpreadBasisPoints), "The spread must be between 0 and 9,999 basis points.");
        }

        if (GstBasisPoints is < 0 or > 5_000)
        {
            throw new ArgumentOutOfRangeException(nameof(GstBasisPoints), "GST must be between 0 and 5,000 basis points.");
        }

        if (!IsValidFeeAmount(FixedServiceFee))
        {
            throw new ArgumentOutOfRangeException(nameof(FixedServiceFee), "The fixed service fee must be between 0 and 10,000 rupees, with at most two decimal places.");
        }

        if (!IsValidFeeAmount(MinimumServiceFee))
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumServiceFee), "The minimum service fee must be between 0 and 10,000 rupees, with at most two decimal places.");
        }

        if (QuoteTimeToLive <= TimeSpan.Zero || PaymentWindow <= TimeSpan.Zero || MaximumPriceAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(QuoteTimeToLive), "Quote, payment and price-age windows must be positive.");
        }

        if (PivotCurrency.Kind != AssetKind.Fiat)
        {
            throw new ArgumentException("The pivot currency must be fiat.", nameof(PivotCurrency));
        }

        if (MinimumPivotAmount <= 0 || MaximumPivotAmount < MinimumPivotAmount)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumPivotAmount), "Order limits must be positive, with the maximum at least the minimum.");
        }
    }

    /// <summary>Whether a fixed or minimum fee is in range with at most two decimal places (paise).</summary>
    public static bool IsValidFeeAmount(decimal amount) =>
        amount is >= 0m and <= MaximumFeeAmount && decimal.Round(amount, 2) == amount;
}
