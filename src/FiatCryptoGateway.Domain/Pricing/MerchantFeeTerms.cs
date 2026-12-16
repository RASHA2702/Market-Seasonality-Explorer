namespace FiatCryptoGateway.Domain.Pricing;

/// <summary>
/// One merchant's own fee terms. Each one is optional, and what is left out stays the gateway's rule, so a merchant can
/// change the percentage alone, or add a fixed fee alone. The fixed fee and the minimum fee are in rupees. GST does not
/// change: it stays the gateway's rate, charged on the whole fee.
/// </summary>
public sealed record MerchantFeeTerms(int? ServiceFeeBasisPoints = null, decimal? FixedFee = null, decimal? MinimumFee = null)
{
    /// <summary>A merchant with no terms of its own.</summary>
    public static MerchantFeeTerms None { get; } = new();

    /// <summary>Whether the merchant has any term of its own.</summary>
    public bool IsCustom => ServiceFeeBasisPoints is not null || FixedFee is not null || MinimumFee is not null;

    /// <summary>What is wrong with these terms, in words a person setting them up can act on; empty when they are fine.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (ServiceFeeBasisPoints is { } basisPoints and (< 0 or >= 10_000))
        {
            problems.Add($"ServiceFeeBasisPoints must be between 0 and 9,999, not {basisPoints}.");
        }

        if (FixedFee is { } fixedFee && !PricingPolicy.IsValidFeeAmount(fixedFee))
        {
            problems.Add($"FixedFee must be between 0 and {PricingPolicy.MaximumFeeAmount:N0} rupees, with at most two decimal places.");
        }

        if (MinimumFee is { } minimumFee && !PricingPolicy.IsValidFeeAmount(minimumFee))
        {
            problems.Add($"MinimumFee must be between 0 and {PricingPolicy.MaximumFeeAmount:N0} rupees, with at most two decimal places.");
        }

        return problems;
    }

    /// <summary>
    /// The gateway's policy with this merchant's terms laid over it. A merchant with terms of its own gets the merchant's name
    /// added to the policy's version, so a quote shows that its fee did not come from the gateway's standard rules alone.
    /// </summary>
    public PricingPolicy ApplyTo(PricingPolicy gateway, string clientId)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (!IsCustom)
        {
            return gateway;
        }

        var policy = gateway with
        {
            Version = $"{gateway.Version}/{clientId}",
            ServiceFeeBasisPoints = ServiceFeeBasisPoints ?? gateway.ServiceFeeBasisPoints,
            FixedServiceFee = FixedFee ?? gateway.FixedServiceFee,
            MinimumServiceFee = MinimumFee ?? gateway.MinimumServiceFee,
        };
        policy.Validate();
        return policy;
    }
}
