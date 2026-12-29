using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>The people with a wallet, in process memory: lost on restart, one instance only.</summary>
public sealed class InMemoryWalletHolderStore(InMemoryWalletStore wallets) : IWalletHolderStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, WalletHolder> _holders = [];

    public Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_holders.GetValueOrDefault(walletId));
        }
    }

    public Task<WalletHolder?> FindByAddressAsync(string address, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_holders.Values.FirstOrDefault(holder => holder.Address == address));
        }
    }

    public Task<bool> AddAsync(
        WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        lock (_gate)
        {
            if (_holders.Values.Any(other => other.Address == holder.Address))
            {
                return Task.FromResult(false);
            }

            wallets.Add(wallet, balances);
            _holders.Add(holder.WalletId, holder);
            return Task.FromResult(true);
        }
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
