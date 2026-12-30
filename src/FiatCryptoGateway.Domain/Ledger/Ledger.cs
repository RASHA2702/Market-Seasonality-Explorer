using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Domain.Ledger;

public enum EntrySide
{
    Debit,
    Credit,
}

/// <summary>
/// An account in one asset. Asset accounts normally carry debit balances; liability, revenue and equity
/// accounts normally carry credit balances. Journal lines carry the order ID, so one account per asset is enough to
/// reconcile each order.
/// <para>
/// Customer money is kept apart from the company's own. What customers have paid and what merchants are owed are
/// liabilities (<see cref="FundsHeldForCustomers"/>, <see cref="PayableToMerchants"/>): they are never revenue and they
/// leave the books only when they are settled or refunded. The company's own money is the revenue accounts (the
/// service fee, the spread and the network-fee recovery), the expenses and the owner's funding. Customer money reaches a
/// revenue account only through a named fee line of a purchase entry.
/// </para>
/// </summary>
public sealed record LedgerAccount(string Code, AssetId Asset)
{
    public static LedgerAccount PspClearing(string provider, AssetId asset) => new($"assets:psp_clearing:{provider}", asset);

    public static LedgerAccount HotWallet(string custodian, AssetId asset) => new($"assets:hot_wallet:{custodian}", asset);

    /// <summary>
    /// Customer money received for an order and not yet settled or refunded, in the currency the customer paid: a liability
    /// (client funds), never revenue.
    /// </summary>
    public static LedgerAccount FundsHeldForCustomers(AssetId asset) => new("liabilities:funds_held_for_customers", asset);

    /// <summary>
    /// What is owed to merchants for payments that have been converted and not yet sent, in the asset the merchant is
    /// settled in: a liability, never revenue.
    /// </summary>
    public static LedgerAccount PayableToMerchants(AssetId asset) => new(AccountCodes.PayableToMerchants, asset);

    /// <summary>
    /// Money that reached the gateway's account at the bank for no payment it could be applied to, held until it is sent back to the
    /// sender: a liability, never revenue. Each line belongs to the bank credit, not to an order.
    /// </summary>
    public static LedgerAccount UnmatchedBankCredits(AssetId asset) => new("liabilities:unmatched_bank_credits", asset);

    public static LedgerAccount LiquidityPayable(string provider, AssetId asset) => new($"liabilities:liquidity_provider:{provider}", asset);

    public static LedgerAccount ServiceFees(AssetId asset) => new(AccountCodes.ServiceFees, asset);

    /// <summary>
    /// GST charged on the service fee and owed to the tax authority: a liability, not revenue, and not customer money either.
    /// </summary>
    public static LedgerAccount GstPayable(AssetId asset) => new(AccountCodes.GstPayable, asset);

    public static LedgerAccount Spread(AssetId asset) => new(AccountCodes.Spread, asset);

    public static LedgerAccount NetworkFeeRecovery(AssetId asset) => new(AccountCodes.NetworkFeeRecovery, asset);

    public static LedgerAccount NetworkFees(AssetId asset) => new("expenses:network_fees", asset);

    /// <summary>Rupees held for the gateway by the exchange that bought the stablecoin and the payout partner: an asset, until the merchant is paid out of it.</summary>
    public static LedgerAccount ExchangeClearing(string provider, AssetId asset) => new($"assets:exchange_clearing:{provider}", asset);

    /// <summary>What a payout network charged to send the merchant's rupees: an expense, in rupees.</summary>
    public static LedgerAccount PayoutNetworkFees(AssetId asset) => new("expenses:payout_network_fees", asset);

    /// <summary>
    /// The difference between what the exchange paid for the stablecoin and what the merchant's price said it was worth. The
    /// merchant's share is fixed in the quote, so this is the gateway's: a gain when the exchange paid more, a loss when less.
    /// </summary>
    public static LedgerAccount FxGainLoss(AssetId asset) => new(AccountCodes.FxGainLoss, asset);

    public static LedgerAccount OwnerFunding(AssetId asset) => new("equity:owner_funding", asset);

    /// <summary>
    /// What merchants owe the gateway: refunds the gateway paid their customers, and card disputes the network took back, after
    /// the merchant had been paid. An asset (a claim on the merchant) until the merchant pays it back. Each line carries its
    /// order, and so its merchant.
    /// </summary>
    public static LedgerAccount ReceivableFromMerchants(AssetId asset) => new(AccountCodes.ReceivableFromMerchants, asset);

    /// <summary>
    /// The gateway's clearing account for what merchants owe that is taken out of their settlements: in the crypto kept back, and in
    /// the currency of the debt it repays (see <see cref="AccountCodes.SetOffClearing"/>).
    /// </summary>
    public static LedgerAccount SetOffClearing(AssetId asset) => new(AccountCodes.SetOffClearing, asset);

    /// <summary>
    /// The money of people's wallets, held for them by the licensed company that issued the wallets: an asset only so that it can be
    /// seen next to what is owed, and never the gateway's to use.
    /// </summary>
    public static LedgerAccount WalletFunds(string issuer, AssetId asset) => new($"assets:wallet_funds:{issuer}", asset);

    /// <summary>What people have in their wallets: a liability, never revenue. Each line belongs to a movement of one wallet.</summary>
    public static LedgerAccount WalletBalances(AssetId asset) => new(AccountCodes.WalletBalances, asset);

    /// <summary>What was taken from people's cards and is on its way (see <see cref="AccountCodes.WalletCardMoney"/>).</summary>
    public static LedgerAccount WalletCardMoney(AssetId asset) => new(AccountCodes.WalletCardMoney, asset);

    /// <summary>
    /// What the licensed company that issued the wallets owes the gateway: the fee and the tax on it that people paid with the money they added,
    /// which all went to that company.
    /// </summary>
    public static LedgerAccount ReceivableFromWalletIssuer(string issuer, AssetId asset) =>
        new($"assets:receivable_from_wallet_issuer:{issuer}", asset);

    /// <summary>What people pay the gateway for adding money.</summary>
    public static LedgerAccount WalletFees(AssetId asset) => new("revenue:wallet_fees", asset);

    /// <summary>The GST on it, held for the tax office and never revenue (see <see cref="AccountCodes.WalletGstPayable"/>).</summary>
    public static LedgerAccount WalletGstPayable(AssetId asset) => new(AccountCodes.WalletGstPayable, asset);
}

public sealed record JournalLine(LedgerAccount Account, EntrySide Side, Money Amount);

/// <summary>Kinds of journal entry. Provider settlement reports use the same names for the movements they list.</summary>
public static class EntryKinds
{
    public const string FiatReceived = "FIAT_RECEIVED";
    public const string CryptoPurchased = "CRYPTO_PURCHASED";
    public const string CryptoSent = "CRYPTO_SENT";
    public const string FiatRefunded = "FIAT_REFUNDED";

    /// <summary>
    /// Money arrived at the bank for no payment it could be applied to: the gateway holds it, in its own account, until it is sent
    /// back to the sender (<see cref="BankCreditReturned"/>).
    /// </summary>
    public const string BankCreditHeld = "BANK_CREDIT_HELD";

    /// <summary>Money that was held for want of a payment was sent back to the sender.</summary>
    public const string BankCreditReturned = "BANK_CREDIT_RETURNED";

    /// <summary>A customer's deposit of crypto arrived in custody and was confirmed (a payment made in crypto).</summary>
    public const string CryptoReceived = "CRYPTO_RECEIVED";

    /// <summary>Crypto returned to the paying wallet (a payment made in crypto that was refunded).</summary>
    public const string CryptoRefunded = "CRYPTO_REFUNDED";

    /// <summary>
    /// The merchant's share of a payment made in crypto, settled in the stablecoin, became payable: the fee and the GST are taken
    /// and the rest is held for the merchant until its payout schedule says it is paid (<see cref="CryptoSent"/>).
    /// </summary>
    public const string CryptoSettlementDue = "CRYPTO_SETTLEMENT_DUE";

    /// <summary>A customer's stablecoin sold for rupees on an exchange (a merchant paid in rupees).</summary>
    public const string CryptoSold = "CRYPTO_SOLD";

    /// <summary>A merchant's rupees paid out to its bank account or UPI address, as the payout network confirmed.</summary>
    public const string RupeePayout = "RUPEE_PAYOUT";

    /// <summary>A card network took a disputed payment back from the processor for the customer (a chargeback).</summary>
    public const string Chargeback = "CHARGEBACK";

    /// <summary>A card network gave a disputed payment back to the processor, because the merchant won the dispute.</summary>
    public const string ChargebackReversed = "CHARGEBACK_REVERSED";

    /// <summary>
    /// What a merchant owed the gateway was taken out of one of its settlements: part or all of the crypto held for the merchant is
    /// kept, and the debt it pays is repaid. Nothing moves on a network, so the entry carries no partner's reference.
    /// </summary>
    public const string SettlementSetOff = "SETTLEMENT_SET_OFF";

    /// <summary>
    /// A settlement taken whole for what the merchant owed leaves nothing to send, so the order is closed without a transfer: what
    /// the quote charged for the network fee is kept, as it is when a transfer is sent.
    /// </summary>
    public const string SettlementClosed = "SETTLEMENT_CLOSED";

    /// <summary>A person added money to their wallet.</summary>
    public const string WalletMoneyAdded = "WALLET_MONEY_ADDED";

    /// <summary>A person paid a shop out of their wallet.</summary>
    public const string WalletPayment = "WALLET_PAYMENT";

    /// <summary>Money was taken from a person's card to be added to their wallet.</summary>
    public const string WalletCardCharged = "WALLET_CARD_CHARGED";

    /// <summary>A person sent back what was left in their wallet, and it is on its way to the card it came from.</summary>
    public const string WalletSentBack = "WALLET_SENT_BACK";

    /// <summary>Money went back to a person's card: what could not be added to their wallet, or what was left in it.</summary>
    public const string WalletCardReturned = "WALLET_CARD_RETURNED";
}

/// <summary>
/// The provider's own record of the money movement an entry accounts for: the provider, its ID for the
/// movement, the amount it moved and when (by the provider's clock). Daily reconciliation matches these
/// against the provider's settlement report.
/// </summary>
public sealed record ExternalReference(string Provider, string Id, Money Amount, DateTimeOffset OccurredAt);

/// <summary>
/// An immutable, balanced set of lines. Debits equal credits separately for every asset, so a
/// cross-currency conversion can never balance by mixing units. Corrections are new entries, never edits.
/// </summary>
public sealed class JournalEntry
{
    public JournalEntry(
        Guid entryId,
        string kind,
        Guid? orderId,
        DateTimeOffset postedAt,
        IReadOnlyList<JournalLine> lines,
        ExternalReference? external = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(lines);

        if (external is not null &&
            (string.IsNullOrWhiteSpace(external.Provider) || string.IsNullOrWhiteSpace(external.Id) || !external.Amount.IsPositive))
        {
            throw new GatewayRuleException("INVALID_EXTERNAL_REFERENCE", "A provider reference needs a provider, an ID and a positive amount.");
        }

        if (entryId == Guid.Empty)
        {
            throw new ArgumentException("An entry ID is required.", nameof(entryId));
        }

        if (lines.Count < 2)
        {
            throw new GatewayRuleException("UNBALANCED_ENTRY", "A journal entry needs at least two lines.");
        }

        foreach (var line in lines)
        {
            if (!line.Amount.IsPositive)
            {
                throw new GatewayRuleException("INVALID_LINE", "Journal line amounts must be positive.");
            }

            if (line.Amount.Asset.Id != line.Account.Asset)
            {
                throw new GatewayRuleException("ACCOUNT_ASSET_MISMATCH", $"{line.Account.Code} holds {line.Account.Asset}, not {line.Amount.Asset.Id}.");
            }
        }

        foreach (var asset in lines.GroupBy(line => line.Amount.Asset.Id))
        {
            var net = asset.Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount);
            if (net != 0)
            {
                throw new GatewayRuleException("UNBALANCED_ENTRY", $"Debits and credits differ by {net} {asset.Key}.");
            }
        }

        EntryId = entryId;
        Kind = kind;
        OrderId = orderId;
        PostedAt = postedAt;
        Lines = [.. lines];
        External = external;
    }

    public Guid EntryId { get; }

    public string Kind { get; }

    public Guid? OrderId { get; }

    public DateTimeOffset PostedAt { get; }

    public IReadOnlyList<JournalLine> Lines { get; }

    /// <summary>The provider movement this entry records, or null for an internal entry.</summary>
    public ExternalReference? External { get; }
}

/// <summary>Collects lines; skips zero amounts and turns a negative amount into the opposite side.</summary>
public sealed class JournalEntryBuilder
{
    private readonly List<JournalLine> _lines = [];

    public JournalEntryBuilder Debit(LedgerAccount account, Money amount) => Add(account, EntrySide.Debit, amount);

    public JournalEntryBuilder Credit(LedgerAccount account, Money amount) => Add(account, EntrySide.Credit, amount);

    public JournalEntry Build(string kind, Guid? orderId, DateTimeOffset postedAt, ExternalReference? external = null) =>
        new(Guid.NewGuid(), kind, orderId, postedAt, _lines, external);

    private JournalEntryBuilder Add(LedgerAccount account, EntrySide side, Money amount)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(amount);

        if (amount.Amount == 0)
        {
            return this;
        }

        if (amount.IsNegative)
        {
            side = side == EntrySide.Debit ? EntrySide.Credit : EntrySide.Debit;
            amount = amount.Negate();
        }

        _lines.Add(new JournalLine(account, side, amount));
        return this;
    }
}

public sealed record AccountBalance(string Account, AssetId Asset, decimal DebitMinusCredit);

public static class LedgerBalances
{
    /// <summary>Balances per account and asset, debit-positive. For a correct ledger they sum to zero per asset.</summary>
    public static IReadOnlyList<AccountBalance> Compute(IEnumerable<JournalEntry> entries, Guid? orderId = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries
            .Where(entry => orderId is null || entry.OrderId == orderId)
            .SelectMany(entry => entry.Lines)
            .GroupBy(line => (line.Account.Code, line.Account.Asset))
            .Select(group => new AccountBalance(
                group.Key.Code,
                group.Key.Asset,
                group.Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount)))
            .OrderBy(balance => balance.Account, StringComparer.Ordinal)
            .ThenBy(balance => balance.Asset.ToString(), StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>
/// The journal entries an on-ramp order produces. After completion both customer-money liabilities for the order
/// (funds held for customers, in rupees, and payable to merchants, in the stablecoin) are zero: the customer's fiat paid
/// the fee and the purchase, and the crypto bought was delivered plus the network fee charged.
/// </summary>
public static class OnRampPostings
{
    public static JournalEntry FiatReceived(PaymentOrder order, FiatPaymentConfirmation payment, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(payment);
        var fiat = payment.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing(payment.Provider, fiat), payment.Amount)
            .Credit(LedgerAccount.FundsHeldForCustomers(fiat), payment.Amount)
            .Build(
                EntryKinds.FiatReceived,
                order.OrderId,
                at,
                new ExternalReference(payment.Provider, payment.ProviderPaymentId, payment.Amount, payment.CapturedAt));
    }

    public static JournalEntry CryptoPurchased(PaymentOrder order, LiquidityExecution execution, string custodian, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(execution);
        var quote = order.Quote;
        var fiat = quote.SourceAmount.Asset.Id;
        var crypto = quote.DestinationAmount.Asset.Id;

        // Positive when the provider delivered more than the customer is owed (spread earned);
        // negative when execution was worse than the quote (slippage absorbed by the gateway).
        var spread = execution.CryptoReceived.Subtract(quote.GrossDestinationAmount);

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.FundsHeldForCustomers(fiat), quote.ServiceFee)
            .Credit(LedgerAccount.ServiceFees(fiat), quote.ServiceFee)
            .Debit(LedgerAccount.FundsHeldForCustomers(fiat), quote.Gst)
            .Credit(LedgerAccount.GstPayable(fiat), quote.Gst)
            .Debit(LedgerAccount.FundsHeldForCustomers(fiat), quote.NetSourceAmount)
            .Credit(LedgerAccount.LiquidityPayable(execution.Provider, fiat), execution.FiatSpent)
            .Debit(LedgerAccount.HotWallet(custodian, crypto), execution.CryptoReceived)
            .Credit(LedgerAccount.PayableToMerchants(crypto), quote.GrossDestinationAmount)
            .Credit(LedgerAccount.Spread(crypto), spread)
            .Build(
                EntryKinds.CryptoPurchased,
                order.OrderId,
                at,
                new ExternalReference(execution.Provider, execution.ExecutionId, execution.CryptoReceived, execution.ExecutedAt));
    }

    public static JournalEntry CryptoSent(PaymentOrder order, CryptoTransfer transfer, string custodian, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(transfer);
        var quote = order.Quote;
        var crypto = quote.DestinationAmount.Asset.Id;
        var feeAsset = transfer.NetworkFeePaid.Asset.Id;

        // What was taken for what the merchant owed left payable earlier (SettlementSetOffPostings), so only the rest leaves now.
        var taken = order.SetOff?.Taken ?? Money.Zero(quote.DestinationAmount.Asset);

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PayableToMerchants(crypto), quote.GrossDestinationAmount.Subtract(taken))
            .Credit(LedgerAccount.HotWallet(custodian, crypto), transfer.Amount)
            .Credit(LedgerAccount.NetworkFeeRecovery(crypto), quote.NetworkFee)
            .Debit(LedgerAccount.NetworkFees(feeAsset), transfer.NetworkFeePaid)
            .Credit(LedgerAccount.HotWallet(custodian, feeAsset), transfer.NetworkFeePaid)
            .Build(
                EntryKinds.CryptoSent,
                order.OrderId,
                at,
                new ExternalReference(transfer.Provider, transfer.TransactionHash, transfer.Amount, transfer.BroadcastAt));
    }

    public static JournalEntry Refunded(PaymentOrder order, FiatRefund refund, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(refund);
        var fiat = refund.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.FundsHeldForCustomers(fiat), refund.Amount)
            .Credit(LedgerAccount.PspClearing(refund.Provider, fiat), refund.Amount)
            .Build(
                EntryKinds.FiatRefunded,
                order.OrderId,
                at,
                new ExternalReference(refund.Provider, refund.RefundId, refund.Amount, refund.RefundedAt));
    }
}

/// <summary>
/// The journal entries of taking what a merchant owes out of one of its settlements, a card or UPI order or a payment made in a
/// stablecoin (M4, fourth part). The crypto kept back leaves what is payable to the merchant and the debt it pays leaves what the
/// merchant owes, each through the gateway's clearing account in its own asset, so every asset balances on its own and the books
/// show the conversion at the payment's market rate. The crypto itself stays in the custodian's wallet: it is no longer owed to
/// anyone.
/// </summary>
public static class SettlementSetOffPostings
{
    public static JournalEntry SetOff(PaymentOrder order, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(order);
        var setOff = order.SetOff is { TakesAnything: true } recorded
            ? recorded
            : throw new InvalidOperationException("Only a set-off that takes something, recorded on the order, is booked.");
        return Booked(setOff, order.OrderId, at);
    }

    /// <summary>The same entry for a payment made in a stablecoin: its settlement is what is held for the merchant.</summary>
    public static JournalEntry SetOff(CryptoPaymentOrder payment, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var setOff = payment.SetOff is { TakesAnything: true } recorded
            ? recorded
            : throw new InvalidOperationException("Only a set-off that takes something, recorded on the payment, is booked.");
        return Booked(setOff, payment.PaymentId, at);
    }

    private static JournalEntry Booked(SettlementSetOff setOff, Guid subject, DateTimeOffset at)
    {
        var crypto = setOff.Taken.Asset.Id;
        var fiat = setOff.Repaid.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PayableToMerchants(crypto), setOff.Taken)
            .Credit(LedgerAccount.SetOffClearing(crypto), setOff.Taken)
            .Debit(LedgerAccount.SetOffClearing(fiat), setOff.Repaid)
            .Credit(LedgerAccount.ReceivableFromMerchants(fiat), setOff.Repaid)
            .Build(EntryKinds.SettlementSetOff, subject, at);
    }

    /// <summary>
    /// The order was settled whole by the set-off, so nothing is sent: the network fee the quote charged, all that is left payable,
    /// is kept as it is when a transfer goes out. Null when the quote charged no network fee, as nothing is then left.
    /// </summary>
    public static JournalEntry? Closed(PaymentOrder order, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.SetOff is null || order.AmountToSend.IsPositive)
        {
            throw new InvalidOperationException("Only an order whose whole settlement was taken for what the merchant owed is closed without a transfer.");
        }

        return NetworkFeeKept(order.Quote.NetworkFee, order.OrderId, at);
    }

    /// <summary>
    /// The payment was settled whole by the set-off, so nothing is sent: the network fee its terms charged, all that is left payable,
    /// is kept as it is when a transfer goes out. Null when the terms charged no network fee, as nothing is then left.
    /// </summary>
    public static JournalEntry? Closed(CryptoPaymentOrder payment, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        if (payment.SetOff is null || payment.AmountToSend.IsPositive)
        {
            throw new InvalidOperationException("Only a payment whose whole settlement was taken for what the merchant owed is closed without a transfer.");
        }

        var terms = payment.Quote.Settlement as StablecoinTerms
            ?? throw new InvalidOperationException("Only a payment settled in a stablecoin is closed this way.");
        return NetworkFeeKept(terms.NetworkFee, payment.PaymentId, at);
    }

    private static JournalEntry? NetworkFeeKept(Money fee, Guid subject, DateTimeOffset at)
    {
        if (!fee.IsPositive)
        {
            return null;
        }

        var crypto = fee.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PayableToMerchants(crypto), fee)
            .Credit(LedgerAccount.NetworkFeeRecovery(crypto), fee)
            .Build(EntryKinds.SettlementClosed, subject, at);
    }
}

/// <summary>
/// The journal entry of a merchant's refund after it was paid. The processor's money went back to the customer, and the
/// merchant owes it to the gateway; nothing the customer is owed or the merchant is owed changes, because both were settled.
/// The gateway's fee and the GST on it stay as they were: they are not reversed (a credit note is for the accountant to decide).
/// </summary>
public static class MerchantRefundPostings
{
    public static JournalEntry Refunded(MerchantRefund refund, string provider, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(refund);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var refundedAt = refund.RefundedAt ?? throw new InvalidOperationException("A refund is booked once the network has returned the money.");
        var fiat = refund.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.ReceivableFromMerchants(fiat), refund.Amount)
            .Credit(LedgerAccount.PspClearing(provider, fiat), refund.Amount)
            .Build(
                EntryKinds.FiatRefunded,
                refund.OrderId,
                at,
                new ExternalReference(provider, refund.ProviderRefundId, refund.Amount, refundedAt));
    }
}

/// <summary>
/// The journal entries of a card dispute. When the dispute opens, the card network takes the disputed amount back from the
/// processor for the customer, and the merchant, who was already paid for the order, owes it to the gateway while the dispute
/// runs. If the merchant wins, the network gives the amount back to the processor and the merchant owes nothing more. If the
/// merchant loses or gives up, nothing moves: the network keeps what it took, and the merchant keeps owing it. As with a
/// refund, the gateway's fee and the GST on it stay as they were.
/// </summary>
public static class CardDisputePostings
{
    public static JournalEntry Opened(CardDispute dispute, string provider, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var fiat = dispute.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.ReceivableFromMerchants(fiat), dispute.Amount)
            .Credit(LedgerAccount.PspClearing(provider, fiat), dispute.Amount)
            .Build(
                EntryKinds.Chargeback,
                dispute.OrderId,
                at,
                new ExternalReference(provider, dispute.NetworkCaseId, dispute.Amount, dispute.OpenedAt));
    }

    /// <summary>
    /// The network gave a won dispute's amount back to the processor, so the merchant no longer owes it. The daily report lists
    /// it under the same case as the chargeback it undoes, at the time the network ruled.
    /// </summary>
    public static JournalEntry Won(CardDispute dispute, string provider, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (dispute.Status != CardDisputeStatus.Won || dispute.DecidedAt is not { } decidedAt)
        {
            throw new InvalidOperationException("The money comes back to the processor only for a dispute the network ruled on for the merchant.");
        }

        var fiat = dispute.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PspClearing(provider, fiat), dispute.Amount)
            .Credit(LedgerAccount.ReceivableFromMerchants(fiat), dispute.Amount)
            .Build(
                EntryKinds.ChargebackReversed,
                dispute.OrderId,
                at,
                new ExternalReference(provider, dispute.NetworkCaseId, dispute.Amount, decidedAt));
    }
}

/// <summary>
/// The journal entries a payment made in crypto produces. The customer's deposit is a liability (funds held for
/// customers) from the moment it is confirmed, because it is not ours: it becomes the fee, the GST and the network-fee
/// recovery only when the merchant is paid, and goes back to the customer, less the fee kept for the network, when the
/// payment is refunded. After completion or a refund the funds held for the payment are zero.
/// </summary>
public static class CryptoPaymentPostings
{
    public static JournalEntry DepositReceived(CryptoPaymentOrder payment, string custodian, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var deposit = payment.Deposit ?? throw new InvalidOperationException("A deposit has to be recorded before it can be booked.");
        var asset = deposit.Amount.Asset.Id;
        return new JournalEntryBuilder()
            .Debit(LedgerAccount.HotWallet(custodian, asset), deposit.Amount)
            .Credit(LedgerAccount.FundsHeldForCustomers(asset), deposit.Amount)
            .Build(
                EntryKinds.CryptoReceived,
                payment.PaymentId,
                at,
                new ExternalReference(custodian, deposit.TransactionHash, deposit.Amount, deposit.SeenAt));
    }

    /// <summary>
    /// The merchant's share of the payment becomes payable: the whole deposit leaves funds held for customers, the fee and the
    /// GST are taken from it, and the rest, which is what the merchant is sent and the network fee recovered from it, is held for
    /// the merchant (waiting to settle) until the merchant falls due to be paid. Nothing moves on the network, so the entry
    /// carries no reference of a partner's. <see cref="SettlementSent"/> books the payment itself.
    /// </summary>
    public static JournalEntry SettlementDue(CryptoPaymentOrder payment, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var terms = payment.Quote.Settlement as StablecoinTerms
            ?? throw new InvalidOperationException("Only a payment settled in a stablecoin is booked this way.");
        var asset = payment.Quote.PayAmount.Asset.Id;

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.FundsHeldForCustomers(asset), payment.Quote.PayAmount)
            .Credit(LedgerAccount.ServiceFees(asset), terms.ServiceFee)
            .Credit(LedgerAccount.GstPayable(asset), terms.Gst)
            .Credit(LedgerAccount.PayableToMerchants(asset), terms.Amount.Add(terms.NetworkFee))
            .Build(EntryKinds.CryptoSettlementDue, payment.PaymentId, at);
    }

    /// <summary>
    /// The merchant is paid: what was held for it (<see cref="SettlementDue"/>) leaves, the network fee recovered from it is taken,
    /// and the rest goes to the merchant's wallet. What the network charged for the send is an expense in the network's own asset.
    /// </summary>
    public static JournalEntry SettlementSent(CryptoPaymentOrder payment, CryptoTransfer transfer, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(transfer);
        var terms = payment.Quote.Settlement as StablecoinTerms
            ?? throw new InvalidOperationException("Only a payment settled in a stablecoin is booked this way.");
        var asset = payment.Quote.PayAmount.Asset.Id;
        var feeAsset = transfer.NetworkFeePaid.Asset.Id;

        // What was taken for what the merchant owed left payable earlier (SettlementSetOffPostings), so only the rest leaves now.
        var taken = payment.SetOff?.Taken ?? Money.Zero(terms.Amount.Asset);

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PayableToMerchants(asset), terms.Amount.Add(terms.NetworkFee).Subtract(taken))
            .Credit(LedgerAccount.NetworkFeeRecovery(asset), terms.NetworkFee)
            .Credit(LedgerAccount.HotWallet(transfer.Provider, asset), transfer.Amount)
            .Debit(LedgerAccount.NetworkFees(feeAsset), transfer.NetworkFeePaid)
            .Credit(LedgerAccount.HotWallet(transfer.Provider, feeAsset), transfer.NetworkFeePaid)
            .Build(
                EntryKinds.CryptoSent,
                payment.PaymentId,
                at,
                new ExternalReference(transfer.Provider, transfer.TransactionHash, transfer.Amount, transfer.BroadcastAt));
    }

    /// <summary>The deposit goes back to the paying wallet, less the fee kept to cover what the network charged.</summary>
    public static JournalEntry Refunded(CryptoPaymentOrder payment, CryptoRefund refund, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(refund);
        var asset = refund.Amount.Asset.Id;
        var feeAsset = refund.NetworkFeePaid.Asset.Id;

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.FundsHeldForCustomers(asset), refund.Amount.Add(refund.FeeKept))
            .Credit(LedgerAccount.HotWallet(refund.Provider, asset), refund.Amount)
            .Credit(LedgerAccount.NetworkFeeRecovery(asset), refund.FeeKept)
            .Debit(LedgerAccount.NetworkFees(feeAsset), refund.NetworkFeePaid)
            .Credit(LedgerAccount.HotWallet(refund.Provider, feeAsset), refund.NetworkFeePaid)
            .Build(
                EntryKinds.CryptoRefunded,
                payment.PaymentId,
                at,
                new ExternalReference(refund.Provider, refund.TransactionHash, refund.Amount, refund.RefundedAt));
    }

    /// <summary>
    /// The customer's stablecoin is sold for rupees. The whole deposit leaves funds held for customers and the custodian's wallet.
    /// The rupees the exchange paid are held for the gateway; from them the merchant's share becomes payable to the merchant and
    /// the rest is the gateway's: the spread, the service fee, the GST on it (owed to the tax authority) and the payout charge
    /// recovered from the merchant. Whatever the exchange paid above or below the price is a gain or a loss on the exchange.
    /// </summary>
    public static JournalEntry Sold(CryptoPaymentOrder payment, CryptoSale sale, string custodian, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentException.ThrowIfNullOrWhiteSpace(custodian);
        var terms = payment.Quote.Settlement as RupeeTerms
            ?? throw new InvalidOperationException("Only a payment settled in rupees is booked this way.");
        var coin = sale.Sold.Asset.Id;
        var rupee = sale.Proceeds.Asset.Id;

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.FundsHeldForCustomers(coin), sale.Sold)
            .Credit(LedgerAccount.HotWallet(custodian, coin), sale.Sold)
            .Debit(LedgerAccount.ExchangeClearing(sale.Provider, rupee), sale.Proceeds)
            .Credit(LedgerAccount.PayableToMerchants(rupee), terms.Amount)
            .Credit(LedgerAccount.ServiceFees(rupee), terms.ServiceFee)
            .Credit(LedgerAccount.GstPayable(rupee), terms.Gst)
            .Credit(LedgerAccount.Spread(rupee), terms.Spread)
            .Credit(LedgerAccount.NetworkFeeRecovery(rupee), terms.PayoutFee)
            .Credit(LedgerAccount.FxGainLoss(rupee), sale.Proceeds.Subtract(payment.Quote.Price))
            .Build(EntryKinds.CryptoSold, payment.PaymentId, at, new ExternalReference(sale.Provider, sale.ExecutionId, sale.Proceeds, sale.ExecutedAt));
    }

    /// <summary>
    /// The payout network confirms that the merchant has its rupees: what was owed to the merchant is paid out of the rupees held
    /// for the gateway, and what the network charged for it is an expense.
    /// </summary>
    public static JournalEntry PayoutCompleted(CryptoPaymentOrder payment, RupeePayout payout, string exchangeProvider, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(payout);
        ArgumentException.ThrowIfNullOrWhiteSpace(exchangeProvider);
        var completedAt = payout.CompletedAt ?? throw new InvalidOperationException("A payout has to be completed before it is booked as paid.");
        var rupee = payout.Amount.Asset.Id;

        return new JournalEntryBuilder()
            .Debit(LedgerAccount.PayableToMerchants(rupee), payout.Amount)
            .Debit(LedgerAccount.PayoutNetworkFees(rupee), payout.NetworkFeePaid)
            .Credit(LedgerAccount.ExchangeClearing(exchangeProvider, rupee), payout.Amount.Add(payout.NetworkFeePaid))
            .Build(EntryKinds.RupeePayout, payment.PaymentId, at, new ExternalReference(payout.Provider, payout.Reference, payout.Amount, completedAt));
    }
}
