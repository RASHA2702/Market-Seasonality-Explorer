using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The money that goes from wallets back to cards, in process memory, lost on restart. The promises the database keeps are kept here: what
/// somebody agreed to leaves the wallet all together or not at all, a step is saved only over the version it was made from and together with
/// its entry in the books, and a wallet has one offer at a time.
/// </summary>
public sealed class InMemorySendBackStore(InMemoryWalletStore wallets, InMemoryTopUpStore topUps, InMemoryLedgerStore ledger) : ISendBackStore
{
    private readonly Lock _gate = new();

    /// <summary>In the order they were offered in.</summary>
    private readonly List<SendBack> _sendBacks = [];

    public Task<IReadOnlyList<CardCharge>> ListChargesAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<CardCharge>>(
                [.. topUps.ListAdded(walletId).Select(ChargeOf).Where(charge => charge.Amount.IsPositive && charge.Charged.IsPositive)]);
        }
    }

    public Task<IReadOnlyList<SendBack>> OfferAsync(IReadOnlyList<SendBack> parts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parts);
        lock (_gate)
        {
            _sendBacks.RemoveAll(earlier => earlier.WalletId == parts[0].WalletId && earlier.Status == SendBackStatus.Offered);
            var kept = parts.Select(part => part with { Version = 1 }).ToList();
            _sendBacks.AddRange(kept);
            return Task.FromResult<IReadOnlyList<SendBack>>(kept);
        }
    }

    public Task<IReadOnlyList<SendBack>> ListAsync(Guid offerId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<SendBack>>([.. _sendBacks.Where(sendBack => sendBack.OfferId == offerId)]);
        }
    }

    public Task<SendBack?> FindAsync(Guid sendBackId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_sendBacks.Find(sendBack => sendBack.SendBackId == sendBackId));
        }
    }

    public Task<IReadOnlyList<SendBack>> SaveTakenOutAsync(
        WalletBalance balance, IReadOnlyList<MoneyTakenOut> parts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parts);
        lock (_gate)
        {
            foreach (var part in parts)
            {
                EnsureNobodyWasFirst(part.SendBack);
            }

            wallets.SaveMovements(balance, [.. parts.Select(part => (part.Movement, part.Entry))]);
            return Task.FromResult<IReadOnlyList<SendBack>>([.. parts.Select(part => Keep(part.SendBack))]);
        }
    }

    public Task<SendBack> SaveReturnedAsync(SendBack sendBack, JournalEntry entry, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            EnsureNobodyWasFirst(sendBack);
            ledger.AppendAll([entry]);
            return Task.FromResult(Keep(sendBack));
        }
    }

    public Task<IReadOnlyList<SendBack>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<SendBack>>(
                [.. _sendBacks
                    .Where(sendBack => sendBack.Status == SendBackStatus.Returning && sendBack.Since <= stuckSince)
                    .OrderBy(sendBack => sendBack.Since)
                    .ThenBy(sendBack => sendBack.SendBackId)
                    .Take(limit)]);
        }
    }

    public Task<IReadOnlyList<SendBack>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<SendBack>>(
                [.. _sendBacks
                    .Where(sendBack => sendBack.WalletId == walletId && sendBack.Status != SendBackStatus.Offered)
                    .OrderByDescending(sendBack => sendBack.OfferedAt) // those with the same time stay in the order they are kept in
                    .Take(limit)]);
        }
    }

    /// <summary>What a card paid, less what was sent back to it, whether it has arrived or not.</summary>
    private CardCharge ChargeOf(TopUp topUp)
    {
        var sent = _sendBacks.Where(sendBack => sendBack.TopUpId == topUp.TopUpId && sendBack.Status != SendBackStatus.Offered).ToList();
        return new CardCharge(
            topUp.TopUpId,
            topUp.Card!.Instrument,
            topUp.Card.RailReference!,
            sent.Aggregate(topUp.Cost.Amount, (left, sendBack) => left.Subtract(sendBack.Cost.Amount)),
            sent.Aggregate(topUp.Cost.Charged, (left, sendBack) => left.Subtract(sendBack.Cost.Returned)));
    }

    private void EnsureNobodyWasFirst(SendBack sendBack)
    {
        ArgumentNullException.ThrowIfNull(sendBack);
        if (_sendBacks.Find(stored => stored.SendBackId == sendBack.SendBackId)?.Version != sendBack.Version)
        {
            throw new WalletConcurrencyException();
        }
    }

    private SendBack Keep(SendBack sendBack) =>
        _sendBacks[_sendBacks.FindIndex(stored => stored.SendBackId == sendBack.SendBackId)] = sendBack with { Version = sendBack.Version + 1 };
}
