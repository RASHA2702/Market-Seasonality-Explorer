namespace FiatCryptoGateway.Domain.Ledger;

/// <summary>
/// The codes of the ledger accounts that belong to a merchant's payments, so the code that reads a merchant's books and the
/// accounts the postings use cannot drift apart. The other accounts (the processor's, the custodian's, the exchange's, the
/// network's expenses) are the gateway's own and carry a provider name in their code.
/// </summary>
public static class AccountCodes
{
    public const string PayableToMerchants = "liabilities:payable_to_merchants";

    public const string ReceivableFromMerchants = "assets:receivable_from_merchants";

    public const string ServiceFees = "revenue:service_fees";

    public const string GstPayable = "liabilities:gst_payable";

    public const string NetworkFeeRecovery = "revenue:network_fee_recovery";

    public const string Spread = "revenue:spread";

    public const string FxGainLoss = "revenue:fx_gain_loss";
}
