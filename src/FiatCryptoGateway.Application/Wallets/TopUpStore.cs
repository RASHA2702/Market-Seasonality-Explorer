using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What somebody did lately with cards, for the limits.</summary>
/// <param name="Tries">How often they gave a card, however it ended.</param>
/// <param name="Added">
/// What the banks agreed to for cards they gave since then, in the wallet's currency: it is in the wallet or on its way there. What could not
/// go into the wallet, and so went straight back to the card, is not in it.
/// </param>
public sealed record TopUpActivity(int Tries, Money Added);

/// <summary>
/// Where the money that people add with cards is kept track of. Saving fails with <see cref="WalletConcurrencyException"/>, and changes nothing,
/// when the top-up was changed since it was read.
/// </summary>
public interface ITopUpStore
{
    /// <summary>The top-up; null when there is none with this ID.</summary>
    Task<TopUp?> FindAsync(Guid topUpId, CancellationToken cancellationToken);

    /// <summary>The one of this wallet that is under way (<see cref="TopUp.IsUnderWay"/>); null when none is. There is never more than one.</summary>
    Task<TopUp?> FindUnderWayAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps an offer and returns it as it is kept. The one this wallet had before is forgotten if nobody agreed to it: a person who looks at ten
    /// amounts leaves one offer behind, not ten.
    /// </summary>
    Task<TopUp> OfferAsync(TopUp offer, CancellationToken cancellationToken);

    /// <summary>Saves a step, with its entry in the books when it has one, and returns the top-up as it is kept.</summary>
    Task<TopUp> SaveAsync(TopUp topUp, JournalEntry? entry, CancellationToken cancellationToken);

    /// <summary>
    /// Saves that the money is in the wallet, all together: the top-up, the movement, the balance it makes and its entry in the books. Fails
    /// for the same reasons as <see cref="IWalletStore.SaveMovementAsync"/>, too.
    /// </summary>
    Task<TopUp> SaveAddedAsync(
        TopUp topUp, WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken);

    /// <summary>What was done with cards that were given for this wallet: tries since one time, and money in this currency since another.</summary>
    Task<TopUpActivity> ReadActivityAsync(
        Guid walletId, Asset currency, DateTimeOffset triesSince, DateTimeOffset addedSince, CancellationToken cancellationToken);

    /// <summary>
    /// The cards whose bank and owner had time to answer until <paramref name="now"/> or before, and did not. The one that has had no answer
    /// longest comes first, and there are at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<TopUp>> ListUnansweredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Money that has been on its way (<see cref="TopUp.IsOnItsWay"/>) since <paramref name="stuckSince"/> or before, oldest first, at most
    /// <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<TopUp>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// What became of the cards that were given for this wallet, the last one first, at most <paramref name="limit"/>. An offer that nobody
    /// agreed to is not among them.
    /// </summary>
    Task<IReadOnlyList<TopUp>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken);
}
