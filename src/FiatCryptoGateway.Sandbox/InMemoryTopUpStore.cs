using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The money people add with cards, in process memory, lost on restart. The promises the database keeps are kept here: a step is saved only
/// over the version it was made from and together with its entry in the books, and a wallet has one offer and one card under way at a time.
/// </summary>
public sealed class InMemoryTopUpStore(InMemoryWalletStore wallets, InMemoryLedgerStore ledger) : ITopUpStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TopUp> _topUps = [];

    public Task<TopUp?> FindAsync(Guid topUpId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_topUps.GetValueOrDefault(topUpId));
        }
    }

    public Task<TopUp?> FindUnderWayAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_topUps.Values.SingleOrDefault(topUp => topUp.WalletId == walletId && topUp.IsUnderWay));
        }
    }

    public Task<TopUp> OfferAsync(TopUp offer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);
        lock (_gate)
        {
            foreach (var earlier in _topUps.Values.Where(topUp => topUp.WalletId == offer.WalletId && topUp.Status == TopUpStatus.Offered).ToList())
            {
                _topUps.Remove(earlier.TopUpId);
            }

            return Task.FromResult(_topUps[offer.TopUpId] = offer with { Version = 1 });
        }
    }

    public Task<TopUp> SaveAsync(TopUp topUp, JournalEntry? entry, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            EnsureNobodyWasFirst(topUp);
            if (entry is not null)
            {
                ledger.AppendAll([entry]);
            }

            return Task.FromResult(Keep(topUp));
        }
    }

    public Task<TopUp> SaveAddedAsync(
        TopUp topUp, WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            EnsureNobodyWasFirst(topUp);
            wallets.SaveMovements(balance, [(movement, entry)]);
            return Task.FromResult(Keep(topUp));
        }
    }

    public Task<TopUpActivity> ReadActivityAsync(
        Guid walletId, Asset currency, DateTimeOffset triesSince, DateTimeOffset addedSince, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var given = _topUps.Values.Where(topUp => topUp.WalletId == walletId && topUp.Card is not null).ToList();
            var added = given
                .Where(topUp => topUp.Card!.StartedAt >= addedSince && topUp.Cost.Amount.Asset == currency &&
                                topUp.Status is TopUpStatus.Approved or TopUpStatus.Taken or TopUpStatus.Added)
                .Sum(topUp => topUp.Cost.Amount.Amount);
            return Task.FromResult(new TopUpActivity(given.Count(topUp => topUp.Card!.StartedAt > triesSince), new Money(added, currency)));
        }
    }

    public Task<IReadOnlyList<TopUp>> ListUnansweredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
        ListOldestAsync(topUp => topUp.Status is TopUpStatus.Started or TopUpStatus.AwaitingCode && topUp.Card!.AnswerBy <= now, limit);

    public Task<IReadOnlyList<TopUp>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken) =>
        ListOldestAsync(topUp => topUp.IsOnItsWay && topUp.Since <= stuckSince, limit);

    public Task<IReadOnlyList<TopUp>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<TopUp>>(
                [.. _topUps.Values
                    .Where(topUp => topUp.WalletId == walletId && topUp.Card is not null)
                    .OrderByDescending(topUp => topUp.Card!.StartedAt)
                    .ThenBy(topUp => topUp.TopUpId)
                    .Take(limit)]);
        }
    }

    /// <summary>The top-ups that put money into this wallet, the last one first.</summary>
    internal IReadOnlyList<TopUp> ListAdded(Guid walletId)
    {
        lock (_gate)
        {
            return [.. _topUps.Values
                .Where(topUp => topUp.WalletId == walletId && topUp.Status == TopUpStatus.Added)
                .OrderByDescending(topUp => topUp.Since)
                .ThenBy(topUp => topUp.TopUpId)];
        }
    }

    private Task<IReadOnlyList<TopUp>> ListOldestAsync(Func<TopUp, bool> wanted, int limit)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<TopUp>>(
                [.. _topUps.Values.Where(wanted).OrderBy(topUp => topUp.Since).ThenBy(topUp => topUp.TopUpId).Take(limit)]);
        }
    }

    private void EnsureNobodyWasFirst(TopUp topUp)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        if (!_topUps.TryGetValue(topUp.TopUpId, out var stored) || stored.Version != topUp.Version ||
            (topUp.IsUnderWay && _topUps.Values.Any(other => other.TopUpId != topUp.TopUpId && other.WalletId == topUp.WalletId && other.IsUnderWay)))
        {
            throw new WalletConcurrencyException();
        }
    }

    private TopUp Keep(TopUp topUp) => _topUps[topUp.TopUpId] = topUp with { Version = topUp.Version + 1 };
}
