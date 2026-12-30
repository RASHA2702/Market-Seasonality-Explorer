using System.Globalization;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// The fee terms a merchant's payments are quoted with. <c>FixedFee</c> and <c>MinimumFee</c> are in <c>Currency</c> and apply to
/// payments priced in it. GST is charged on the whole service fee, on top of it.
/// </summary>
public sealed record PricingResponse(
    string Version,
    bool CustomTerms,
    string Currency,
    int ServiceFeeBasisPoints,
    string ServiceFeePercent,
    string FixedFee,
    string MinimumFee,
    int GstBasisPoints,
    string GstPercent,
    int SpreadBasisPoints)
{
    public static PricingResponse From(PricingPolicy policy, bool customTerms)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return new PricingResponse(
            policy.Version,
            customTerms,
            PricingPolicy.FeeTermsCurrency,
            policy.ServiceFeeBasisPoints,
            Percent(policy.ServiceFeeBasisPoints),
            Rupees(policy.FixedServiceFee),
            Rupees(policy.MinimumServiceFee),
            policy.GstBasisPoints,
            Percent(policy.GstBasisPoints),
            policy.SpreadBasisPoints);
    }

    internal static string Percent(int basisPoints) => (basisPoints / 100m).ToString("F2", CultureInfo.InvariantCulture);

    private static string Rupees(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
}
