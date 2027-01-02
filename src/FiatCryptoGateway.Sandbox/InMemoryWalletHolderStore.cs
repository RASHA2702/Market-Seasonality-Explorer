using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The people with a wallet, in process memory: lost on restart, one instance only. Keeps copies, so a change is visible only once saved and
/// a stale copy cannot overwrite a newer one. Whether money may move is told to the wallets with every change, which look at it again when
/// they save a movement.
/// </summary>
public sealed class InMemoryWalletHolderStore(InMemoryWalletStore wallets) : IWalletHolderStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, WalletHolder> _holders = [];

    public Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_holders.GetValueOrDefault(walletId)?.Copy());
        }
    }

    public Task<WalletSignIn?> FindSignInAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_holders.GetValueOrDefault(walletId)?.SignIn);
        }
    }

    public Task<WalletSignIn?> FindSignInAsync(string address, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_holders.Values.FirstOrDefault(holder => holder.SignIn.Address == address)?.SignIn);
        }
    }

    public Task<WalletSignIn?> FindSignInByPhoneAsync(string secretSha256, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _holders.Values.FirstOrDefault(holder => holder.Phones.Any(phone => phone.SecretSha256 == secretSha256))?.SignIn);
        }
    }

    public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<KeptSecret>>([.. _holders.Values
                .Where(holder => holder.Pin is not null)
                .Select(holder => new KeptSecret(WalletSecrets.Pin(holder.WalletId), holder.WalletId, holder.Pin!.Kept))]);
        }
    }

    public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        lock (_gate)
        {
            if (_holders.GetValueOrDefault(secret.RecordId) is not { Pin: { } pin } holder || pin.Kept != secret.Text)
            {
                return Task.FromResult(false);
            }

            _holders[holder.WalletId] = WalletHolder.Restore(
                holder.SignIn,
                holder.SignedUpAt,
                holder.FrozenByHolderAt,
                holder.FrozenByStaffAt,
                pin with { Kept = text },
                holder.Phones,
                holder.Papers,
                holder.History,
                holder.Version + 1);
            return Task.FromResult(true);
        }
    }

    public Task<WalletStanding?> FindStandingAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_holders.GetValueOrDefault(walletId)?.Standing);
        }
    }

    public Task<IReadOnlyList<WalletHolderOverview>> ListWaitingAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<WalletHolderOverview>>([.. _holders.Values
                .Where(holder => holder.LatestPapers is { Status: PersonCheckStatus.UnderReview })
                .OrderBy(holder => holder.LatestPapers!.SentAt)
                .ThenBy(holder => holder.WalletId)
                .Select(Overview)]);
        }
    }

    public Task<IReadOnlyList<WalletHolderOverview>> ListLatestAsync(int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<WalletHolderOverview>>([.. _holders.Values
                .OrderByDescending(holder => holder.SignedUpAt)
                .ThenBy(holder => holder.WalletId)
                .Take(limit)
                .Select(Overview)]);
        }
    }

    public Task<bool> AddAsync(
        WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentOutOfRangeException.ThrowIfNotEqual(holder.Version, 0);
        lock (_gate)
        {
            if (_holders.Values.Any(other => other.SignIn.Address == holder.SignIn.Address))
            {
                return Task.FromResult(false);
            }

            wallets.Add(wallet, balances);
            Keep(holder);
            return Task.FromResult(true);
        }
    }

    public Task<Guid?> SaveAsync(WalletHolder holder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        lock (_gate)
        {
            if (!_holders.TryGetValue(holder.WalletId, out var stored) || stored.Version != holder.Version)
            {
                throw new WalletConcurrencyException();
            }

            if (holder.LatestPapers is { Status: PersonCheckStatus.Approved } approved &&
                _holders.Values.FirstOrDefault(other =>
                    other.WalletId != holder.WalletId && other.LatestPapers is { Status: PersonCheckStatus.Approved } theirs &&
                    theirs.IsOfTheSamePersonAs(approved)) is { } elsewhere)
            {
                return Task.FromResult<Guid?>(elsewhere.WalletId);
            }

            Keep(holder);
            return Task.FromResult<Guid?>(null);
        }
    }

    private static WalletHolderOverview Overview(WalletHolder holder) =>
        new(holder.WalletId, holder.SignIn.Address, holder.SignedUpAt, holder.Standing, holder.LatestPapers);

    private void Keep(WalletHolder holder)
    {
        wallets.SetStanding(holder.WalletId, holder.Standing);
        holder.Version++;
        _holders[holder.WalletId] = holder.Copy();
    }
}

/// <summary>The codes that were mailed, in process memory. Each method holds one lock.</summary>
public sealed class InMemoryWalletCodeStore : IWalletCodeStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Kept> _codes = new(StringComparer.Ordinal);

    public Task<bool> KeepAsync(WalletCode code, int mostInAnHour, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        lock (_gate)
        {
            foreach (var old in _codes.Values.Where(kept => kept.Code.ExpiresAt < code.SentAt.AddDays(-1)).ToList())
            {
                _codes.Remove(old.Code.TicketSha256);
            }

            if (_codes.Values.Count(kept => kept.Code.Address == code.Address && kept.Code.Purpose == code.Purpose &&
                                            kept.Code.SentAt > code.SentAt.AddHours(-1)) >= mostInAnHour)
            {
                return Task.FromResult(false);
            }

            _codes.Add(code.TicketSha256, new Kept(code, WrongTries: 0, Closed: false));
            return Task.FromResult(true);
        }
    }

    public Task<WalletCodeTry?> TryAsync(
        string ticketSha256, string codeSha256, int mostWrong, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_codes.TryGetValue(ticketSha256, out var kept) || kept.Closed || now >= kept.Code.ExpiresAt)
            {
                return Task.FromResult<WalletCodeTry?>(null);
            }

            var right = kept.Code.CodeSha256 == codeSha256;
            var wrong = kept.WrongTries + (right ? 0 : 1);
            _codes[ticketSha256] = kept with { WrongTries = wrong, Closed = right || wrong >= mostWrong };
            return Task.FromResult<WalletCodeTry?>(new WalletCodeTry(kept.Code, right, mostWrong - wrong));
        }
    }

    private sealed record Kept(WalletCode Code, int WrongTries, bool Closed);
}
