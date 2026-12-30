using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>Money that somebody agreed to send back to a card, and what takes it out of their wallet.</summary>
/// <param name="SendBack">What goes back.</param>
/// <param name="Movement">The movement that takes it out of the wallet.</param>
/// <param name="Entry">The movement's entry in the books.</param>
public sealed record MoneyTakenOut(SendBack SendBack, WalletMovement Movement, JournalEntry Entry);

/// <summary>
/// Where money that goes from wallets back to cards is kept track of. Saving fails with <see cref="WalletConcurrencyException"/>, and changes
/// nothing, when it was changed since it was read.
/// </summary>
public interface ISendBackStore
{
    /// <summary>What cards paid into this wallet and can still get back, the one that paid last first.</summary>
    Task<IReadOnlyList<CardCharge>> ListChargesAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps what somebody is offered, and returns it as it is kept. What they were offered before and did not agree to is forgotten.
    /// </summary>
    Task<IReadOnlyList<SendBack>> OfferAsync(IReadOnlyList<SendBack> parts, CancellationToken cancellationToken);

    /// <summary>All that was offered together, in the order it was offered in. Empty when there is no offer with this ID.</summary>
    Task<IReadOnlyList<SendBack>> ListAsync(Guid offerId, CancellationToken cancellationToken);

    /// <summary>One of what was offered together; null when there is none with this ID.</summary>
    Task<SendBack?> FindAsync(Guid sendBackId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves that the money has left the wallet, all of it together: what goes back, its movements, the balance they make and their entries in
    /// the books. Fails for the same reasons as <see cref="IWalletStore.SaveMovementAsync"/>, too.
    /// </summary>
    Task<IReadOnlyList<SendBack>> SaveTakenOutAsync(
        WalletBalance balance, IReadOnlyList<MoneyTakenOut> parts, CancellationToken cancellationToken);

    /// <summary>Saves that the card has it, with its entry in the books, and returns it as it is kept.</summary>
    Task<SendBack> SaveReturnedAsync(SendBack sendBack, JournalEntry entry, CancellationToken cancellationToken);

    /// <summary>What has been on its way to a card since <paramref name="stuckSince"/> or before, oldest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<SendBack>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// What went back to cards from this wallet, or is on its way there, the last first, at most <paramref name="limit"/>. What was agreed to
    /// together stays in the order it was offered in. An offer that nobody agreed to is not among it.
    /// </summary>
    Task<IReadOnlyList<SendBack>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken);
}
