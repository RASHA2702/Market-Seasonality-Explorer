using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// Merchants' refunds in process memory, lost on restart. Each change is recorded with its journal entries and the merchant's
/// notifications under one lock, as the database does in one transaction.
/// </summary>
public sealed class InMemoryMerchantRefundStore(InMemoryLedgerStore ledger, InMemoryOutbox outbox) : IMerchantRefundStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, MerchantRefund> _refunds = [];

    public Task AddAsync(MerchantRefund refund, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);
        lock (_gate)
        {
            if (_refunds.ContainsKey(refund.RefundId) ||
                _refunds.Values.Any(other => string.Equals(other.ProviderRefundId, refund.ProviderRefundId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Refund {refund.RefundId} or its provider identifier was already used.");
            }

            refund.Version = 1;
            _refunds[refund.RefundId] = refund.Copy();
            outbox.Enqueue(MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 0));
        }

        return Task.CompletedTask;
    }

    public Task SaveAsync(MerchantRefund refund, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);
        ArgumentNullException.ThrowIfNull(journalEntries);
        lock (_gate)
        {
            if (!_refunds.TryGetValue(refund.RefundId, out var stored) || stored.Version != refund.Version)
            {
                throw new RefundConcurrencyException();
            }

            ledger.AppendAll(journalEntries);
            outbox.Enqueue(MerchantRefundNotifications.ForNewEvents(refund, stored.Events.Count));
            refund.Version++;
            _refunds[refund.RefundId] = refund.Copy();
        }

        return Task.CompletedTask;
    }

    public Task<MerchantRefund?> FindAsync(Guid refundId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_refunds.TryGetValue(refundId, out var refund) ? refund.Copy() : null);
        }
    }

    public Task<IReadOnlyList<MerchantRefund>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        Task.FromResult(List(refund => refund.OrderId == orderId, int.MaxValue));

    public Task<IReadOnlyList<MerchantRefund>> ListForMerchantAsync(string clientId, ListPosition? after, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<MerchantRefund>>(
            [
                .. _refunds.Values
                    .Where(refund => string.Equals(refund.ClientId, clientId, StringComparison.Ordinal))
                    .Where(refund => after is null || after.IsFollowedBy(refund.CreatedAt, refund.RefundId))
                    .OrderByDescending(refund => refund.CreatedAt)
                    .ThenByDescending(refund => refund.RefundId)
                    .Take(limit)
                    .Select(refund => refund.Copy()),
            ]);
        }
    }

    public Task<IReadOnlyList<MerchantRefund>> ListPendingAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(refund => refund.Status == MerchantRefundStatus.Pending, limit));

    public Task<IReadOnlyList<MerchantRefund>> ListRefundedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(List(refund => refund.RefundedAt >= windowStart && refund.RefundedAt < windowEnd, int.MaxValue));

    public Task<decimal> GetPendingAmountAsync(string clientId, AssetId asset, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_refunds.Values
                .Where(refund => refund.Status == MerchantRefundStatus.Pending
                    && string.Equals(refund.ClientId, clientId, StringComparison.Ordinal)
                    && refund.Amount.Asset.Id == asset)
                .Sum(refund => refund.Amount.Amount));
        }
    }

    private IReadOnlyList<MerchantRefund> List(Func<MerchantRefund, bool> filter, int limit)
    {
        lock (_gate)
        {
            return [.. _refunds.Values.Where(filter).OrderBy(refund => refund.CreatedAt).ThenBy(refund => refund.RefundId).Take(limit).Select(refund => refund.Copy())];
        }
    }
}
