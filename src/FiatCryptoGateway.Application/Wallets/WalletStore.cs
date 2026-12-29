using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What connects an app to a wallet, until it expires or is ended.</summary>
/// <param name="SessionId">The gateway's own identifier.</param>
/// <param name="TokenSha256">The SHA-256 of the token the app holds, in lowercase hex. The token itself is kept nowhere.</param>
/// <param name="WalletId">The wallet it opens.</param>
/// <param name="OpenedAt">When it began.</param>
/// <param name="ExpiresAt">From when on it no longer works.</param>
/// <param name="EndedAt">When it was ended before that.</param>
public sealed record WalletSession(
    Guid SessionId, string TokenSha256, Guid WalletId, DateTimeOffset OpenedAt, DateTimeOffset ExpiresAt, DateTimeOffset? EndedAt);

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

/// <summary>Where people's wallets are kept, with their movements and the sessions of the apps that show them.</summary>
public interface IWalletStore
{
    /// <summary>Keeps a wallet that has just been opened, with its empty balances and the session of the app that opened it.</summary>
    Task AddAsync(PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, WalletSession session, CancellationToken cancellationToken);

    /// <summary>The wallet; null when there is none with this ID.</summary>
    Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>What the wallet holds, one balance for each of its currencies, in the order of their codes.</summary>
    Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a movement, the balance it makes and its entry in the books together. Throws <see cref="WalletConcurrencyException"/> and
    /// saves nothing when the balance has changed since it was read, when a movement was made for the same request in the meantime, or when
    /// the person's money may not move (<see cref="WalletStanding"/>), which may have come about since that was looked at.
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

    /// <summary>The session whose token has this SHA-256 (lowercase hex), whether or not it still works; null when there is none.</summary>
    Task<WalletSession?> FindSessionAsync(string tokenSha256, CancellationToken cancellationToken);

    /// <summary>Ends a session. One that was ended before stays as it was.</summary>
    Task EndSessionAsync(Guid sessionId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>
    /// Every balance next to what the books say it is, in the order the wallets were opened; then, for each currency, what the books hold
    /// for no wallet, if there is anything.
    /// </summary>
    Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken);
}
