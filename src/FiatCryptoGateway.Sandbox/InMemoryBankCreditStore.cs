using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// Bank credits in process memory, lost on restart. A credit is saved with its journal entries under one lock, as the database
/// does in one transaction, and the promises the database keeps are kept here: one credit per bank identifier, one credit that
/// pays a given payment, a change saved only over the version it was made from, and lists in a fixed order.
/// </summary>
public sealed class InMemoryBankCreditStore(InMemoryLedgerStore ledger) : IBankCreditStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, BankCredit> _credits = [];

    public Task<BankCreditAdded> AddIfNewAsync(BankCredit credit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credit);
        lock (_gate)
        {
            var earlier = _credits.Values.FirstOrDefault(other => string.Equals(other.BankCreditId, credit.BankCreditId, StringComparison.Ordinal));
            if (earlier is not null)
            {
                return Task.FromResult(new BankCreditAdded(earlier.Copy(), IsNew: false));
            }

            if (_credits.ContainsKey(credit.CreditId))
            {
                throw new InvalidOperationException($"Bank credit {credit.CreditId} was already recorded under another bank identifier.");
            }

            credit.Version = 1;
            _credits[credit.CreditId] = credit.Copy();
            return Task.FromResult(new BankCreditAdded(credit.Copy(), IsNew: true));
        }
    }

    public Task SaveAsync(BankCredit credit, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credit);
        ArgumentNullException.ThrowIfNull(journalEntries);
        lock (_gate)
        {
            if (!_credits.TryGetValue(credit.CreditId, out var stored) || stored.Version != credit.Version)
            {
                throw new BankCreditConcurrencyException();
            }

            // What PostgreSQL's unique index does: at most one credit pays a payment, from the moment it is matched.
            if (credit.Status is BankCreditStatus.Matched or BankCreditStatus.Applied && _credits.Values.Any(other =>
                    other.CreditId != credit.CreditId && other.AttemptId == credit.AttemptId
                    && other.Status is BankCreditStatus.Matched or BankCreditStatus.Applied))
            {
                throw new InvalidOperationException($"Another credit already pays payment {credit.AttemptId}.");
            }

            ledger.AppendAll(journalEntries);
            credit.Version++;
            _credits[credit.CreditId] = credit.Copy();
        }

        return Task.CompletedTask;
    }

    public Task<BankCredit?> FindAsync(Guid creditId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_credits.TryGetValue(creditId, out var credit) ? credit.Copy() : null);
        }
    }

    public Task<BankCredit?> FindByBankIdAsync(string bankCreditId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _credits.Values.FirstOrDefault(credit => string.Equals(credit.BankCreditId, bankCreditId, StringComparison.Ordinal))?.Copy());
        }
    }

    public Task<BankCredit?> FindMatchedForAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _credits.Values.FirstOrDefault(credit => credit.Status == BankCreditStatus.Matched && credit.AttemptId == attemptId)?.Copy());
        }
    }

    public Task<BankCredit?> FindLatestHeldForOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var held = List(credit => credit.WasHeld && credit.OrderId == orderId, credit => credit.ReceivedAt, int.MaxValue);
        return Task.FromResult<BankCredit?>(held.Count == 0 ? null : held[^1]);
    }

    public Task<IReadOnlyList<BankCredit>> ListByStatusAsync(BankCreditStatus status, int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(credit => credit.Status == status, credit => credit.ReceivedAt, limit));

    public Task<IReadOnlyList<BankCredit>> ListUnfinishedAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(
            credit => credit.Status is BankCreditStatus.Received or BankCreditStatus.Matched or BankCreditStatus.ToReturn,
            credit => credit.ReceivedAt,
            limit));

    public Task<IReadOnlyList<BankCredit>> ListLatestReturnedAsync(int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<BankCredit>>(
                [.. _credits.Values
                    .Where(credit => credit.ReturnedAt is not null)
                    .OrderByDescending(credit => credit.ReturnedAt)
                    .ThenByDescending(credit => credit.CreditId)
                    .Take(limit)
                    .Select(credit => credit.Copy())]);
        }
    }

    public Task<IReadOnlyList<BankCredit>> ListReceivedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(List(credit => credit.ReceivedAt >= windowStart && credit.ReceivedAt < windowEnd, credit => credit.ReceivedAt, int.MaxValue));

    public Task<IReadOnlyList<BankCredit>> ListHeldBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(List(credit => credit.WasHeld && credit.ReceivedAt >= windowStart && credit.ReceivedAt < windowEnd, credit => credit.ReceivedAt, int.MaxValue));

    public Task<IReadOnlyList<BankCredit>> ListReturnedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(List(
            credit => credit.ReturnedAt is { } at && at >= windowStart && at < windowEnd, credit => credit.ReturnedAt ?? credit.ReceivedAt, int.MaxValue));

    private IReadOnlyList<BankCredit> List(Func<BankCredit, bool> filter, Func<BankCredit, DateTimeOffset> order, int limit)
    {
        lock (_gate)
        {
            return [.. _credits.Values.Where(filter).OrderBy(order).ThenBy(credit => credit.CreditId).Take(limit).Select(credit => credit.Copy())];
        }
    }
}
