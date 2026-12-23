using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Application.Ports;

// Each interface is a seam for a real partner. This build ships only sandbox implementations;
// a production adapter (PSP, exchange, custodian, KYC vendor) implements the same interface.
//
// One rule holds for every adapter: a partner that does not answer in time is a failure, and the adapter reports it as a
// TimeoutException. An OperationCanceledException says something else: the caller gave up. HttpClient throws one for its own
// timeout, so an adapter converts it. How, and why: docs/partner-integration.md, "When a partner does not answer in time".

/// <summary>
/// Market prices with honest observed/available timestamps. A feed that does not answer in time is a <see cref="TimeoutException"/>,
/// never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface IPriceFeed
{
    /// <summary>A contiguous route, for example INR→USD then USD→USDC@ethereum.</summary>
    Task<IReadOnlyList<PriceObservation>> GetRouteAsync(AssetId source, AssetId destination, CancellationToken cancellationToken);
}

public sealed record FiatPaymentSession(string SessionId, Uri CheckoutUrl);

/// <summary>
/// Collects fiat from customers: a card acquirer, bank-transfer or local-payment-rail provider. One that does not answer in time is a
/// <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface IFiatPaymentProvider
{
    string Name { get; }

    Task<FiatPaymentSession> CreateSessionAsync(PaymentOrder order, CancellationToken cancellationToken);

    /// <summary>Must be idempotent on the order ID: a retry never refunds twice.</summary>
    Task<FiatRefund> RefundAsync(PaymentOrder order, Money amount, CancellationToken cancellationToken);
}

/// <summary>
/// Buys crypto with fiat: an exchange or OTC desk. One that does not answer in time is a <see cref="TimeoutException"/>, never an
/// <see cref="OperationCanceledException"/>.
/// </summary>
public interface ILiquidityProvider
{
    string Name { get; }

    /// <summary>Buys the quoted asset with the order's net fiat. Must be idempotent on the order ID: a retry never buys twice.</summary>
    Task<LiquidityExecution> BuyAsync(PaymentOrder order, CancellationToken cancellationToken);
}

/// <summary>
/// Holds crypto and sends it on-chain: a custodian or a self-custody wallet service. One that does not answer in time is a
/// <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface ICustodyProvider
{
    string Name { get; }

    bool IsValidAddress(Asset asset, string address);

    int RequiredConfirmations(Asset asset);

    /// <summary>The network fee charged to the customer, in the asset being delivered.</summary>
    Task<Money> EstimateCustomerNetworkFeeAsync(Asset asset, CancellationToken cancellationToken);

    /// <summary>Sends the quoted amount to the order's address. Must be idempotent on the order ID: a retry never sends twice.</summary>
    Task<CryptoTransfer> SendAsync(PaymentOrder order, CancellationToken cancellationToken);
}

/// <summary>
/// KYC status and sanctions screening of customers, as held by the KYC provider. A provider that does not answer in time is a
/// <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>: the payment then waits for a person.
/// </summary>
public interface ICustomerDirectory
{
    Task<CustomerProfile?> FindAsync(string clientId, string customerId, CancellationToken cancellationToken);
}

/// <summary>
/// Blockchain-analytics screening of destination wallets. A screening that does not answer in time is a <see cref="TimeoutException"/>,
/// never an <see cref="OperationCanceledException"/>: the payment or the wallet then waits for a person.
/// </summary>
public interface IWalletScreening
{
    Task<WalletScreeningResult> ScreenAsync(Asset asset, string address, CancellationToken cancellationToken);
}

public interface IQuoteStore
{
    Task AddAsync(Quote quote, CancellationToken cancellationToken);

    Task<Quote?> FindAsync(Guid quoteId, CancellationToken cancellationToken);

    /// <summary>Atomically marks the quote as used by an order. Returns false if it was already used.</summary>
    Task<bool> TryConsumeAsync(Guid quoteId, Guid orderId, CancellationToken cancellationToken);
}

/// <summary>
/// One place a customer's payments are kept (orders, payments made in crypto). Screening adds up every source, so the
/// customer's limits apply to everything they pay, whichever way they pay it.
/// </summary>
public interface ICustomerVolumeSource
{
    /// <summary>
    /// The customer's payments in the pivot currency since each cut-off, not counting expired or refunded ones, ones
    /// priced in another pivot currency, or the one being screened (<paramref name="excludeOrderId"/>).
    /// </summary>
    Task<CustomerVolume> GetCustomerVolumeAsync(
        string clientId,
        string customerId,
        AssetId pivotCurrency,
        DateTimeOffset daySince,
        DateTimeOffset monthSince,
        Guid excludeOrderId,
        CancellationToken cancellationToken);
}

public interface IOrderStore : ICustomerVolumeSource
{
    Task AddAsync(PaymentOrder order, CancellationToken cancellationToken);

    Task<PaymentOrder?> FindAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves the order's new state, its new history and the journal entries for that change in one
    /// transaction, so a crash can never record one without the other. Throws
    /// <see cref="OrderConcurrencyException"/> if the order changed since it was loaded.
    /// </summary>
    Task SaveAsync(PaymentOrder order, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<OrderStatus> statuses, CancellationToken cancellationToken);
}

/// <summary>
/// Serialises all work on one order. The database implementation holds the lock across API instances,
/// so two instances can never call a provider for the same order at the same time.
/// </summary>
public interface IOrderLocks
{
    Task<IAsyncDisposable> AcquireAsync(Guid orderId, CancellationToken cancellationToken);
}

public sealed class OrderConcurrencyException : Exception
{
    public OrderConcurrencyException()
        : this("The order was changed by another process.")
    {
    }

    public OrderConcurrencyException(string message)
        : base(message)
    {
    }

    public OrderConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public enum ApiClientRole
{
    Merchant,
    Reviewer,
}

public sealed record ApiClientRecord(string ClientId, string KeySha256, ApiClientRole Role);

/// <summary>Prepares storage at startup: schema migrations and reference data (assets, API clients).</summary>
public interface IStorageInitializer
{
    Task InitializeAsync(IEnumerable<Asset> assets, IEnumerable<ApiClientRecord> clients, CancellationToken cancellationToken);
}

/// <summary>A notification waiting to be sent to a merchant, written in the same transaction as the order change.</summary>
/// <summary>
/// A notification for one merchant about one aggregate (an order or a settlement wallet). <see cref="Sequence"/>
/// orders an aggregate's notifications: they are delivered one at a time, in sequence.
/// </summary>
public sealed record OutboxMessage(
    Guid MessageId,
    string ClientId,
    string AggregateType,
    Guid AggregateId,
    int Sequence,
    string EventType,
    string Payload,
    int Attempts,
    DateTimeOffset OccurredAt);

/// <summary>Delivery state of one notification. <c>Attempts</c> counts every try, including a successful one.</summary>
public sealed record OutboxMessageStatus(
    Guid MessageId,
    int Sequence,
    int Attempts,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? DeadAt,
    string? LastError);

/// <summary>Merchant notifications. Stores add messages when they save an order; the dispatcher sends them.</summary>
/// <summary>A notification the gateway gave up delivering, for a person to look at and perhaps send again.</summary>
public sealed record FailedDelivery(
    Guid MessageId,
    string ClientId,
    string AggregateType,
    Guid AggregateId,
    int Sequence,
    string EventType,
    int Attempts,
    string? LastError,
    DateTimeOffset GaveUpAt);

public interface IOutbox
{
    /// <summary>The <c>last_error</c> of a notification for a merchant with no webhook: recorded, but not a failure.</summary>
    const string NoWebhookConfigured = "NO_WEBHOOK_CONFIGURED";

    /// <summary>
    /// Claims up to <paramref name="limit"/> due messages, at most the earliest pending one per order (so
    /// each order's events go out in sequence), and hides them from other instances for <paramref name="lease"/>.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> ClaimDueAsync(DateTimeOffset now, TimeSpan lease, int limit, CancellationToken cancellationToken);

    Task MarkDeliveredAsync(Guid messageId, DateTimeOffset at, CancellationToken cancellationToken);

    Task ScheduleRetryAsync(Guid messageId, DateTimeOffset nextAttemptAt, string failure, CancellationToken cancellationToken);

    /// <summary>Stops retrying a message; it stays recorded with the last error.</summary>
    Task MarkDeadAsync(Guid messageId, string failure, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>
    /// Deliveries given up on since <paramref name="since"/>, newest first. Notifications for merchants without a
    /// webhook are not failures and are left out.
    /// </summary>
    Task<IReadOnlyList<FailedDelivery>> ListFailedAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Puts a delivery that was given up on back in line, due at once; one more failure gives up again. Returns false
    /// if there is no such delivery or it was not given up on.
    /// </summary>
    Task<bool> RetryAsync(Guid messageId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<OutboxMessageStatus>> ListForAggregateAsync(Guid aggregateId, CancellationToken cancellationToken);
}

/// <param name="Url">Where the merchant's notifications go.</param>
/// <param name="Secret">What they are signed with.</param>
/// <param name="OnTheInternetOnly">Whether to call the address only when it is on the public internet, because the merchant chose it.</param>
public sealed record MerchantWebhookTarget(Uri Url, string Secret, bool OnTheInternetOnly = false);

/// <summary>Where each merchant receives notifications, and the secret their signatures use.</summary>
public interface IMerchantWebhookTargets
{
    /// <summary>Null for a merchant with no webhook, or one the gateway does not know.</summary>
    /// <exception cref="Secrets.SecretUnreadableException">The merchant has a webhook, and its secret cannot be read.</exception>
    Task<MerchantWebhookTarget?> FindAsync(string clientId, CancellationToken cancellationToken);
}

public sealed record WebhookDeliveryResult(bool Succeeded, string? Error)
{
    public static WebhookDeliveryResult Success { get; } = new(true, null);

    public static WebhookDeliveryResult Failed(string error) => new(false, error);
}

public interface IWebhookSender
{
    /// <summary>
    /// Posts one notification. With <paramref name="onTheInternetOnly"/> it is sent only when <paramref name="url"/> leads to an address
    /// on the public internet at that moment.
    /// </summary>
    Task<WebhookDeliveryResult> SendAsync(
        Uri url, bool onTheInternetOnly, Guid eventId, string body, string signature, CancellationToken cancellationToken);
}

/// <summary>Append-only journal. There is deliberately no update or delete.</summary>
public interface ILedgerStore
{
    Task AppendAsync(JournalEntry entry, CancellationToken cancellationToken);

    Task<IReadOnlyList<JournalEntry>> ListAsync(Guid? orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Entries recording a movement by <paramref name="provider"/> that happened (by the provider's clock) in
    /// [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), plus any of its entries whose provider ID
    /// is in <paramref name="references"/>, wherever their time falls.
    /// </summary>
    Task<IReadOnlyList<JournalEntry>> ListForReconciliationAsync(
        string provider,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        IReadOnlyCollection<string> references,
        CancellationToken cancellationToken);
}

/// <summary>Merchants' settlement wallets. Each merchant's settings are loaded and saved as one unit.</summary>
public interface ISettlementStore
{
    /// <summary>The merchant's settings; empty (version 0) if it has none yet.</summary>
    Task<MerchantSettlement> GetAsync(string clientId, CancellationToken cancellationToken);

    /// <summary>Saves every change in one transaction. Throws <see cref="SettlementConcurrencyException"/> if the settings changed since they were loaded.</summary>
    Task SaveAsync(MerchantSettlement settlement, CancellationToken cancellationToken);

    Task<string?> FindOwnerAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>Wallets waiting for a reviewer, longest-waiting first.</summary>
    Task<IReadOnlyList<SettlementWallet>> ListUnderReviewAsync(CancellationToken cancellationToken);
}

public sealed class SettlementConcurrencyException : Exception
{
    public SettlementConcurrencyException()
        : this("The merchant's settlement settings were changed by another process.")
    {
    }

    public SettlementConcurrencyException(string message)
        : base(message)
    {
    }

    public SettlementConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A bank account or UPI address as a merchant gave it, already checked for shape. It is held in memory only, long enough to ask
/// the payout partner about it: it is never stored, and never written to a log (its text form is masked).
/// </summary>
public sealed record BeneficiaryDetails
{
    private BeneficiaryDetails(PayoutDestinationKind kind, string? accountNumber, string? ifsc, string? upiAddress)
    {
        Kind = kind;
        AccountNumber = accountNumber;
        Ifsc = ifsc;
        UpiAddress = upiAddress;
    }

    public PayoutDestinationKind Kind { get; }

    public string? AccountNumber { get; }

    public string? Ifsc { get; }

    public string? UpiAddress { get; }

    public static BeneficiaryDetails Bank(string accountNumber, string ifsc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(ifsc);
        return new BeneficiaryDetails(PayoutDestinationKind.BankAccount, accountNumber, ifsc, null);
    }

    public static BeneficiaryDetails Upi(string upiAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upiAddress);
        return new BeneficiaryDetails(PayoutDestinationKind.UpiAddress, null, null, upiAddress);
    }

    public override string ToString() =>
        Kind == PayoutDestinationKind.BankAccount
            ? $"BankAccount {PayoutDestinationFormats.Mask(AccountNumber!)}"
            : $"UpiAddress {PayoutDestinationFormats.MaskUpi(UpiAddress!)}";
}

/// <summary>
/// The payout partner's directory of beneficiaries. The partner holds a merchant's bank account or UPI details; the gateway
/// keeps its reference and a masked form, never the whole account number.
/// </summary>
public interface IBeneficiaryDirectory
{
    /// <summary>
    /// Checks that the account or UPI address exists and is open, and says whose it is and what the partner's screening of the
    /// holder found. Returns null when there is no such open account. <paramref name="expectedName"/> is the name the merchant
    /// is known by, for the partner's own name check. Throws when the partner cannot be reached or does not answer in time; not an
    /// <see cref="OperationCanceledException"/>, which means that the request itself was given up (an HTTP client reports its own
    /// timeout as one).
    /// </summary>
    Task<BeneficiaryCheck?> CheckAsync(BeneficiaryDetails details, string expectedName, CancellationToken cancellationToken);
}

/// <summary>
/// The verification company that looks at merchants' businesses. It holds the papers and what it knows about the owners; the gateway keeps
/// its reference, a masked form of the number and what it found.
/// </summary>
public interface IBusinessVerifier
{
    /// <summary>
    /// Says what is known about the business with this number. Null when there is no such business, or it has closed.
    /// <paramref name="merchantName"/> is the name the merchant is known by, for the company's own comparison. Throws when the company
    /// cannot be reached or does not answer in time; not an <see cref="OperationCanceledException"/>, which means that the request itself
    /// was given up (an HTTP client reports its own timeout as one).
    /// </summary>
    Task<BusinessReport?> CheckAsync(BusinessNumber number, string merchantName, CancellationToken cancellationToken);
}

/// <summary>Merchants' payout destinations. Each merchant's destinations are loaded and saved as one unit.</summary>
public interface IPayoutDestinationStore
{
    /// <summary>The merchant's destinations; empty (version 0) if it has none yet.</summary>
    Task<MerchantPayouts> GetAsync(string clientId, CancellationToken cancellationToken);

    /// <summary>Saves every change in one transaction. Throws <see cref="PayoutDestinationConcurrencyException"/> if they changed since they were loaded.</summary>
    Task SaveAsync(MerchantPayouts payouts, CancellationToken cancellationToken);

    Task<string?> FindOwnerAsync(Guid destinationId, CancellationToken cancellationToken);

    /// <summary>Destinations waiting for a reviewer, longest-waiting first.</summary>
    Task<IReadOnlyList<PayoutDestination>> ListUnderReviewAsync(CancellationToken cancellationToken);
}

public sealed class PayoutDestinationConcurrencyException : Exception
{
    public PayoutDestinationConcurrencyException()
        : this("The merchant's payout destinations were changed by another process.")
    {
    }

    public PayoutDestinationConcurrencyException(string message)
        : base(message)
    {
    }

    public PayoutDestinationConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A provider's daily settlement report: what it says it collected, refunded or delivered. A provider that does not answer in time is a
/// <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface ISettlementReportSource
{
    string Provider { get; }

    /// <summary>
    /// The report for <paramref name="day"/>, which covers [<paramref name="windowStart"/>, <paramref name="windowEnd"/>)
    /// in UTC. A real adapter asks the provider for that day; the window is given for sources that filter records themselves.
    /// </summary>
    Task<SettlementReport> GetReportAsync(DateOnly day, DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}

/// <summary>
/// A report checked against the gateway's own records of what the provider did rather than against the books: the bank's
/// statement, whose references the books do not carry for the money that paid a payment.
/// </summary>
public interface ISettlementRecordsSource : ISettlementReportSource
{
    /// <summary>What the gateway recorded of the provider's movements within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>).</summary>
    Task<IReadOnlyList<SettlementLine>> GetRecordsAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}

/// <summary>Reconciliation runs. Runs are evidence of what was checked and found, so they are never changed.</summary>
public interface IReconciliationStore
{
    Task SaveAsync(ReconciliationRun run, CancellationToken cancellationToken);

    /// <summary>Newest first; only <paramref name="day"/>'s runs when it is given.</summary>
    Task<IReadOnlyList<ReconciliationRun>> ListAsync(DateOnly? day, int limit, CancellationToken cancellationToken);
}

public sealed record StoredResponse(int StatusCode, string Body);

/// <summary>A claimed idempotency key. <see cref="Response"/> is null while the first request is still running.</summary>
public sealed record IdempotencyRecord(string RequestHash, StoredResponse? Response);

public interface IIdempotencyStore
{
    /// <summary>Claims the key. Returns null when this request now owns it, or the existing record otherwise.</summary>
    Task<IdempotencyRecord?> TryClaimAsync(string clientId, string key, string requestHash, CancellationToken cancellationToken);

    Task CompleteAsync(string clientId, string key, StoredResponse response, CancellationToken cancellationToken);

    /// <summary>Releases a claim whose request failed before producing a response, so the client can retry.</summary>
    Task ReleaseAsync(string clientId, string key, CancellationToken cancellationToken);
}

/// <summary>Deduplicates provider webhooks, which providers deliver at least once.</summary>
public interface IWebhookInbox
{
    /// <summary>Claims a provider event. Returns false when it was already received.</summary>
    Task<bool> TryClaimAsync(string provider, string eventId, string payloadSha256, CancellationToken cancellationToken);

    Task ReleaseAsync(string provider, string eventId, CancellationToken cancellationToken);
}
