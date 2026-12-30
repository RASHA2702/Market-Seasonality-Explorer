using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application.Ports;

namespace FiatCryptoGateway.Application.OnRamp;

/// <summary>
/// Serialises work on each order inside one process. Only safe with a single API instance; the
/// PostgreSQL store provides a lock that holds across instances.
/// </summary>
public sealed class InMemoryOrderLocks : IOrderLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<IAsyncDisposable> AcquireAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Lock keys for things other than a single order, in the same lock space as order IDs.</summary>
public static class OrderLockKeys
{
    /// <summary>A stable key per customer, so their order creations run one at a time on every instance.</summary>
    public static Guid Customer(string clientId, string customerId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"customer\n{clientId}\n{customerId}")).AsSpan(0, 16));

    /// <summary>One change to a merchant's settlement settings at a time, on every instance.</summary>
    public static Guid Settlement(string clientId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"settlement\n{clientId}")).AsSpan(0, 16));

    /// <summary>One change to a merchant's payout destinations at a time, on every instance.</summary>
    public static Guid Payouts(string clientId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"payouts\n{clientId}")).AsSpan(0, 16));

    /// <summary>
    /// One payment operation per order at a time (starting an attempt, answering the bank's check, capturing), on every
    /// instance. It is not the order's own lock, which recording a payment takes: no code holds both at once, so the two
    /// can never wait on each other.
    /// </summary>
    public static Guid Payment(Guid orderId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"payment\n{orderId:N}")).AsSpan(0, 16));

    /// <summary>
    /// One merchant's payments are judged by the risk rules, and saved as attempts, one at a time on every instance, so
    /// two payments cannot both slip under a limit the other used. It is taken inside the order's payment lock and held
    /// only for that, never while the payment network is asked.
    /// </summary>
    public static Guid Merchant(string clientId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"merchant\n{clientId}")).AsSpan(0, 16));

    /// <summary>One change at a time to how a merchant kept by the gateway is set up, and to its API keys, on every instance.</summary>
    public static Guid Account(string clientId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"account\n{clientId}")).AsSpan(0, 16));

    /// <summary>
    /// One thing at a time with the cards that money comes from into one wallet, and goes back to, on every instance. Held while the card
    /// network is asked. Freezing the wallet never waits for it: what stops the money then is looked at again before it is taken from a card,
    /// and when it goes into the wallet or out of it.
    /// </summary>
    public static Guid WalletCards(Guid walletId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"wallet cards\n{walletId:N}")).AsSpan(0, 16));

    /// <summary>One reconciliation of a provider's day at a time, on every instance.</summary>
    public static Guid Reconciliation(string provider, DateOnly day) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"reconciliation\n{provider}\n{day:yyyy-MM-dd}")).AsSpan(0, 16));

    /// <summary>
    /// One decision at a time on a merchant's refunds and card disputes, on every instance, so two refunds cannot both fit under
    /// what the merchant may owe, or under what is left of one payment, and a payment is never refunded while its dispute is
    /// being recorded. Held only while a refund or a dispute is judged and recorded, never while a payment network is asked.
    /// </summary>
    public static Guid Refunds(string clientId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"refunds\n{clientId}")).AsSpan(0, 16));

    /// <summary>One try at a time to send one refund, on every instance: the merchant's own request and the sweep never overlap.</summary>
    public static Guid Refund(Guid refundId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"refund\n{refundId:N}")).AsSpan(0, 16));
}
