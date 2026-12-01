using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>One transfer on the simulated chain, with how many blocks have been added on top of it.</summary>
public sealed record SandboxTransfer(string Hash, string From, string To, Money Amount, DateTimeOffset SeenAt, int Confirmations);

/// <summary>
/// A simulated blockchain for the sandbox: the transfers customers make to deposit addresses and the ones the custody
/// partner sends, plus a block counter that <see cref="Mine"/> moves forward. Nothing here touches a real network. It lives
/// in memory, so it forgets every transfer when the process restarts.
/// </summary>
public sealed class SandboxChain(TimeProvider time)
{
    private readonly List<SandboxTransfer> _transfers = [];
    private readonly Lock _gate = new();
    private long _counter;

    /// <summary>Puts a transfer on the chain, not yet in any block (zero confirmations).</summary>
    public SandboxTransfer Send(string from, string to, Money amount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        ArgumentNullException.ThrowIfNull(amount);
        lock (_gate)
        {
            _counter++;
            var hash = "sandboxtx_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{_counter}|{from}|{to}|{amount}")));
            var transfer = new SandboxTransfer(hash, from, to, amount, time.GetUtcNow(), 0);
            _transfers.Add(transfer);
            return transfer;
        }
    }

    /// <summary>Adds blocks: every transfer already on the chain gets that many more confirmations.</summary>
    public void Mine(int blocks)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blocks, 1);
        lock (_gate)
        {
            for (var index = 0; index < _transfers.Count; index++)
            {
                _transfers[index] = _transfers[index] with { Confirmations = _transfers[index].Confirmations + blocks };
            }
        }
    }

    public SandboxTransfer? Find(string hash)
    {
        lock (_gate)
        {
            return _transfers.Find(transfer => string.Equals(transfer.Hash, hash, StringComparison.Ordinal));
        }
    }

    /// <summary>Every transfer on the chain, oldest first, as it stands now.</summary>
    public IReadOnlyList<SandboxTransfer> Transfers()
    {
        lock (_gate)
        {
            return _transfers.ToList().AsReadOnly();
        }
    }

    /// <summary>Transfers of <paramref name="asset"/> to <paramref name="address"/>, oldest first.</summary>
    public IReadOnlyList<SandboxTransfer> TransfersTo(string address, Asset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        lock (_gate)
        {
            return _transfers
                .Where(transfer => string.Equals(transfer.To, address, StringComparison.Ordinal) && transfer.Amount.Asset == asset)
                .ToList()
                .AsReadOnly();
        }
    }
}
