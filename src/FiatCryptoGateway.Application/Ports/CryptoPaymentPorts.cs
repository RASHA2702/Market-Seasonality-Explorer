using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Application.Ports;

/// <summary>A transfer the custody partner saw arrive at a deposit address, with how deeply it is buried so far.</summary>
public sealed record ObservedDeposit(string TransactionHash, string FromAddress, Money Amount, DateTimeOffset SeenAt, int Confirmations);

/// <summary>
/// The custody partner for payments made in crypto: it allocates a deposit address for each payment, reports what arrives
/// there, and sends crypto on the gateway's behalf. The partner holds the keys; the gateway never does. Every call that
/// moves crypto must be idempotent on the payment ID: a retry never sends twice. A partner that does not answer in time is a
/// <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface ICryptoPaymentProvider
{
    string Name { get; }

    /// <summary>A fresh address for this payment alone, on the payment's network. Asking again gives the same address.</summary>
    Task<string> AllocateDepositAddressAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken);

    /// <summary>Transfers of <paramref name="asset"/> seen at <paramref name="address"/> so far, oldest first.</summary>
    Task<IReadOnlyList<ObservedDeposit>> ListDepositsAsync(string address, Asset asset, CancellationToken cancellationToken);

    /// <summary>How many blocks are on top of a transaction the partner knows of; 0 when it is not yet in a block.</summary>
    Task<int> GetConfirmationsAsync(string transactionHash, CancellationToken cancellationToken);

    /// <summary>Sends the settlement amount to the merchant's wallet.</summary>
    Task<CryptoTransfer> SettleAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken);

    /// <summary>Sends the deposit back to the paying wallet, keeping <paramref name="feeKept"/> for the network.</summary>
    Task<CryptoRefund> RefundAsync(CryptoPaymentOrder payment, Money feeKept, CancellationToken cancellationToken);
}

/// <summary>Payments made in crypto. Saved with the journal entries of the change, in one transaction.</summary>
public interface ICryptoPaymentStore : ICustomerVolumeSource
{
    Task AddAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken);

    Task<CryptoPaymentOrder?> FindAsync(Guid paymentId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves the payment's new state, its new history and the journal entries for that change in one transaction.
    /// Throws <see cref="OrderConcurrencyException"/> if the payment changed since it was loaded.
    /// </summary>
    Task SaveAsync(CryptoPaymentOrder payment, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<CryptoPaymentStatus> statuses, CancellationToken cancellationToken);

    /// <summary>
    /// The payments the sweep has to look at: every one waiting on the gateway or the network, and expired ones whose
    /// deadline passed after <paramref name="expiredSince"/>, because a deposit can still turn up and must be refunded.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListActionableAsync(DateTimeOffset expiredSince, CancellationToken cancellationToken);
}
