using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// Card disputes in process memory, lost on restart. A dispute is recorded with its journal entries and the merchant's
/// notification under one lock, as the database does in one transaction.
/// </summary>
public sealed class InMemoryCardDisputeStore(InMemoryLedgerStore ledger, InMemoryOutbox outbox) : ICardDisputeStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, CardDispute> _disputes = [];

    public Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        ArgumentNullException.ThrowIfNull(journalEntries);
        lock (_gate)
        {
            // What PostgreSQL's unique constraints do: one dispute per identifier, per network case and per payment.
            if (_disputes.ContainsKey(dispute.DisputeId) || _disputes.Values.Any(other =>
                    string.Equals(other.NetworkCaseId, dispute.NetworkCaseId, StringComparison.Ordinal) || other.AttemptId == dispute.AttemptId))
            {
                throw new InvalidOperationException($"Dispute {dispute.DisputeId}, its network case or its payment was already recorded.");
            }

            ledger.AppendAll(journalEntries);
            outbox.Enqueue(CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 0));
            dispute.Version = 1;
            _disputes[dispute.DisputeId] = dispute.Copy();
        }

        return Task.CompletedTask;
    }

    public Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_disputes.TryGetValue(disputeId, out var dispute) ? dispute.Copy() : null);
        }
    }

    public Task<CardDispute?> FindForAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_disputes.Values.FirstOrDefault(dispute => dispute.AttemptId == attemptId)?.Copy());
        }
    }

    public Task<IReadOnlyList<CardDispute>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        Task.FromResult(List(dispute => dispute.OrderId == orderId, newestFirst: false, int.MaxValue));

    public Task<IReadOnlyList<CardDispute>> ListForMerchantAsync(string clientId, int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(dispute => string.Equals(dispute.ClientId, clientId, StringComparison.Ordinal), newestFirst: true, limit));

    public Task<IReadOnlyList<CardDispute>> ListOpenedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(List(dispute => dispute.OpenedAt >= windowStart && dispute.OpenedAt < windowEnd, newestFirst: false, int.MaxValue));

    private IReadOnlyList<CardDispute> List(Func<CardDispute, bool> filter, bool newestFirst, int limit)
    {
        lock (_gate)
        {
            var matching = _disputes.Values.Where(filter);
            var ordered = newestFirst
                ? matching.OrderByDescending(dispute => dispute.CreatedAt).ThenByDescending(dispute => dispute.DisputeId)
                : matching.OrderBy(dispute => dispute.CreatedAt).ThenBy(dispute => dispute.DisputeId);
            return [.. ordered.Take(limit).Select(dispute => dispute.Copy())];
        }
    }
}
