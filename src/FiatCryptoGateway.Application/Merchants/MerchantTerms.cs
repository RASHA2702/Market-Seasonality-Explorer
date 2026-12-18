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

/// <summary>
/// Where each merchant's terms come from. Today that is the merchant's API client settings; M6 moves them into the product.
/// </summary>
public interface IMerchantTerms
{
    /// <summary>The merchant's terms; the standard rules for a merchant that is not known.</summary>
    MerchantTerms Find(string clientId);
}

/// <summary>Every merchant on the gateway's standard rules. Used when nothing supplies terms of its own.</summary>
public sealed class StandardMerchantTerms : IMerchantTerms
{
    public MerchantTerms Find(string clientId) => MerchantTerms.Standard;
}
