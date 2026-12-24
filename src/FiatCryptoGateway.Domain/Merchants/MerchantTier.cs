namespace FiatCryptoGateway.Domain.Merchants;

/// <summary>Which of the payment limits a merchant is on. The figures are settings (<c>Gateway:Risk</c>).</summary>
public enum MerchantTier
{
    /// <summary>The conservative limits every merchant starts on.</summary>
    Standard,

    /// <summary>The higher limits, only for a merchant whose business has been fully verified (KYB).</summary>
    Verified,
}
