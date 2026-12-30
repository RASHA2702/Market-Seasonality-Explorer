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

    /// <summary>
    /// Where a merchant's debt meets the crypto kept back from its settlement to pay it (M4, fourth part). It is the gateway's own
    /// account, in two assets: what the merchant owed in the currency it was owed in, and the crypto taken for it. Each asset
    /// balances on its own; together they are the gateway's position from turning a debt in rupees into crypto it keeps.
    /// </summary>
    public const string SetOffClearing = "assets:merchant_set_off_clearing";

    /// <summary>What people have in their wallets, which only a movement of a wallet changes (it belongs to no merchant).</summary>
    public const string WalletBalances = "liabilities:wallet_balances";

    /// <summary>
    /// What was taken from people's cards and is neither in a wallet nor back on the card, in the currency of the card. It is theirs. Usually it
    /// is there for a moment only.
    /// </summary>
    public const string WalletCardMoney = "liabilities:wallet_card_money";

    /// <summary>
    /// The GST on what people pay for their wallet. It is kept apart from <see cref="GstPayable"/>, whose lines all belong to a merchant's
    /// payment (<see cref="MerchantBooks"/>).
    /// </summary>
    public const string WalletGstPayable = "liabilities:wallet_gst_payable";
}
