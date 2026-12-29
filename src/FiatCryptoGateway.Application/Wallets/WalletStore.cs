using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>A balance next to what the books say it is. The two must be the same.</summary>
/// <param name="WalletId">The wallet; null for what the books hold in this currency that belongs to no wallet, which must be nothing.</param>
/// <param name="Currency">The currency.</param>
/// <param name="Balance">What the wallet says.</param>
/// <param name="InBooks">What its movements come to in the books.</param>
public sealed record WalletBooksLine(Guid? WalletId, AssetId Currency, decimal Balance, decimal InBooks)
{
    public bool AddsUp => Balance == InBooks;
}

/// <summary>The wallet, or the person whose it is, was changed since it was read.</summary>
public sealed class WalletConcurrencyException : Exception
{
    public WalletConcurrencyException()
        : this("The wallet has changed since it was read; read it again.")
    {
    }

    public WalletConcurrencyException(string message)
        : base(message)
    {
    }

    public WalletConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Where people's wallets are kept, with their movements. A new one comes with the person who signed up for it, so it is
/// <see cref="IWalletHolderStore"/> that keeps it.
/// </summary>
public interface IWalletStore
{
    /// <summary>The wallet; null when there is none with this ID.</summary>
    Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>What the wallet holds, one balance for each of its currencies, in the order of their codes.</summary>
    Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a movement, the balance it makes and its entry in the books together. Throws <see cref="WalletConcurrencyException"/> and
    /// saves nothing when the balance has changed since it was read, when a movement was made for the same request in the meantime, or when
    /// the person's money may not move (<see cref="WalletStanding"/>), which may have come about since that was looked at. In a wallet that is
    /// nobody's it never may.
    /// </summary>
    Task SaveMovementAsync(WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken);

    /// <summary>The movement that was made for this request; null when none was.</summary>
    Task<WalletMovement?> FindMovementAsync(Guid walletId, string requestId, CancellationToken cancellationToken);

    /// <summary>
    /// The movements of one balance, the latest first: at most <paramref name="limit"/>, and only those numbered below
    /// <paramref name="before"/> when that is given.
    /// </summary>
    Task<IReadOnlyList<WalletMovement>> ListMovementsAsync(
        Guid walletId, AssetId currency, int? before, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Every balance next to what the books say it is, in the order the wallets were opened; then, for each currency, what the books hold
    /// for no wallet, if there is anything.
    /// </summary>
    Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken);
}
