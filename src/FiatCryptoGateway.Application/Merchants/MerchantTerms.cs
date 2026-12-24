using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>One merchant's commercial terms. A merchant that has none of its own gets the gateway's standard rules.</summary>
public sealed record MerchantTerms(MerchantFeeTerms Fees, MerchantScheduleTerms Schedule)
{
    /// <summary>Terms with fees of the merchant's own and the gateway's payout schedule.</summary>
    public MerchantTerms(MerchantFeeTerms fees)
        : this(fees, MerchantScheduleTerms.None)
    {
    }

    /// <summary>The gateway's standard rules, for a merchant with no terms of its own.</summary>
    public static MerchantTerms Standard { get; } = new(MerchantFeeTerms.None, MerchantScheduleTerms.None);
}
