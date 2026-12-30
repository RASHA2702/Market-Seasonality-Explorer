using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// People's wallets in process memory, lost on restart. A movement is saved with its balance and its entry in the books under one lock, as
/// the database does in one transaction, only over the balance it was made from, once for a request, and only while the person's papers and
/// freezes let their money move.
/// </summary>
public sealed class InMemoryWalletStore(InMemoryLedgerStore ledger) : IWalletStore
{
    private readonly Lock _gate = new();
    private readonly List<PersonalWallet> _wallets = [];
    private readonly Dictionary<(Guid WalletId, AssetId Currency), WalletBalance> _balances = [];
    private readonly List<WalletMovement> _movements = [];
    private readonly Dictionary<Guid, WalletStanding> _standings = [];

    /// <summary>Keeps a wallet that has just been opened, with its empty balances. Whether its money may move is said next.</summary>
    internal void Add(PersonalWallet wallet, IReadOnlyList<WalletBalance> balances)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(balances);
        lock (_gate)
        {
            _wallets.Add(wallet);
            foreach (var balance in balances)
            {
                balance.Version = 1;
                _balances.Add((wallet.WalletId, balance.Amount.Asset.Id), balance.Copy());
            }
        }
    }

    /// <summary>What decides from now on whether the money in this wallet may move.</summary>
    internal void SetStanding(Guid walletId, WalletStanding standing)
    {
        lock (_gate)
        {
            _standings[walletId] = standing;
        }
    }

    public Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_wallets.Find(wallet => wallet.WalletId == walletId));
        }
    }

    public Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<WalletBalance>>([.. BalancesOf(walletId).Select(balance => balance.Copy())]);
        }
    }

    public Task SaveMovementAsync(WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken)
    {
        SaveMovements(balance, [(movement, entry)]);
        return Task.CompletedTask;
    }

    /// <summary>Saves all the movements that made this balance out of the one that is kept, or none of them.</summary>
    internal void SaveMovements(WalletBalance balance, IReadOnlyList<(WalletMovement Movement, JournalEntry Entry)> made)
    {
        ArgumentNullException.ThrowIfNull(balance);
        lock (_gate)
        {
            var key = (balance.WalletId, balance.Amount.Asset.Id);
            if (!_balances.TryGetValue(key, out var stored) || stored.Version != balance.Version ||
                made.Any(one => MadeFor(balance.WalletId, one.Movement.RequestId) is not null ||
                                _standings[balance.WalletId].WhyNot(one.Movement.Kind, one.Movement.At) is not null))
            {
                throw new WalletConcurrencyException();
            }

            balance.Version++;
            _balances[key] = balance.Copy();
            _movements.AddRange(made.Select(one => one.Movement));
            ledger.AppendAll([.. made.Select(one => one.Entry)]);
        }
    }

    public Task<WalletMovement?> FindMovementAsync(Guid walletId, string requestId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(MadeFor(walletId, requestId));
        }
    }

    public Task<IReadOnlyList<WalletMovement>> ListMovementsAsync(
        Guid walletId, AssetId currency, int? before, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<WalletMovement>>(
                [.. _movements
                    .Where(movement => movement.WalletId == walletId && movement.Amount.Asset.Id == currency &&
                                       (before is null || movement.Number < before))
                    .OrderByDescending(movement => movement.Number)
                    .Take(limit)]);
        }
    }

    public async Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken)
    {
        var entries = await ledger.ListAsync(orderId: null, cancellationToken);
        lock (_gate)
        {
            var walletOf = _movements.ToDictionary(movement => movement.MovementId, movement => movement.WalletId);
            var booked = entries
                .SelectMany(entry => entry.Lines
                    .Where(line => line.Account.Code == AccountCodes.WalletBalances)
                    .Select(line => (
                        WalletId: entry.OrderId is { } movement && walletOf.TryGetValue(movement, out var wallet) ? wallet : (Guid?)null,
                        Currency: line.Account.Asset,
                        Change: line.Side == EntrySide.Credit ? line.Amount.Amount : -line.Amount.Amount)))
                .GroupBy(line => (line.WalletId, line.Currency))
                .ToDictionary(lines => lines.Key, lines => lines.Sum(line => line.Change));
            var kept = _wallets
                .OrderBy(wallet => wallet.OpenedAt)
                .ThenBy(wallet => wallet.WalletId)
                .SelectMany(wallet => BalancesOf(wallet.WalletId))
                .Select(balance => new WalletBooksLine(
                    balance.WalletId,
                    balance.Amount.Asset.Id,
                    balance.Amount.Amount,
                    booked.GetValueOrDefault((balance.WalletId, balance.Amount.Asset.Id))));
            var strays = booked
                .Where(line => line.Key.WalletId is null && line.Value != 0)
                .OrderBy(line => line.Key.Currency.ToString(), StringComparer.Ordinal)
                .Select(line => new WalletBooksLine(WalletId: null, line.Key.Currency, Balance: 0, line.Value));
            return [.. kept, .. strays];
        }
    }

    private IEnumerable<WalletBalance> BalancesOf(Guid walletId) =>
        _balances.Values.Where(balance => balance.WalletId == walletId).OrderBy(balance => balance.Amount.Asset.Id.ToString(), StringComparer.Ordinal);

    private WalletMovement? MadeFor(Guid walletId, string requestId) =>
        _movements.Find(movement => movement.WalletId == walletId && string.Equals(movement.RequestId, requestId, StringComparison.Ordinal));
}
