using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What a list shows of someone with a wallet.</summary>
/// <param name="WalletId">Their wallet.</param>
/// <param name="Address">What they sign in with.</param>
/// <param name="SignedUpAt">When they signed up.</param>
/// <param name="Standing">Whether their money may move.</param>
/// <param name="Papers">The papers they sent last; null when they have sent none.</param>
public sealed record WalletHolderOverview(
    Guid WalletId, string Address, DateTimeOffset SignedUpAt, WalletStanding Standing, PersonCheck? Papers);

/// <summary>Where the people with a wallet are kept. The secrets in it are their PINs; each record is the wallet.</summary>
public interface IWalletHolderStore : ISecretStore
{
    /// <summary>Whose wallet this is, with their papers and their history; null when nobody signed up for it, or there is none.</summary>
    Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>What whoever has this wallet signs in with; null when nobody signed up for it. Every request asks for this, so it is all there is.</summary>
    Task<WalletSignIn?> FindSignInAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>Who signs in with this address (as <see cref="MailAddresses"/> writes it); null when nobody does.</summary>
    Task<WalletSignIn?> FindSignInAsync(string address, CancellationToken cancellationToken);

    /// <summary>
    /// Whose wallet opens with the PIN alone on the phone that has the secret with this SHA-256, in lowercase hex; null when no phone that is
    /// remembered has it.
    /// </summary>
    Task<WalletSignIn?> FindSignInByPhoneAsync(string secretSha256, CancellationToken cancellationToken);

    /// <summary>What decides whether the money in this wallet may move; null when nobody signed up for it.</summary>
    Task<WalletStanding?> FindStandingAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>Everybody whose papers staff have yet to decide about, whoever has waited longest first.</summary>
    Task<IReadOnlyList<WalletHolderOverview>> ListWaitingAsync(CancellationToken cancellationToken);

    /// <summary>The last people who signed up, at most <paramref name="limit"/> of them, the latest first.</summary>
    Task<IReadOnlyList<WalletHolderOverview>> ListLatestAsync(int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps someone who has just signed up, with their wallet and its empty balances. False, keeping nothing, when somebody already signs in
    /// with that address.
    /// </summary>
    Task<bool> AddAsync(WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a change with its history. Null when it is saved. A person has one approved wallet at a time: when somebody would be approved
    /// who has another, nothing is saved, and this is that other wallet. Throws <see cref="WalletConcurrencyException"/> when the person was
    /// changed since they were read.
    /// </summary>
    Task<Guid?> SaveAsync(WalletHolder holder, CancellationToken cancellationToken);
}

/// <summary>The sign-in state, sessions and sign-in log of people with a wallet. The account is the wallet's identifier.</summary>
public interface IWalletAccessStore : IAccessStore;
