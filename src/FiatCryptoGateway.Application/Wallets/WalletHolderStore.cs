using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>Where the people with a wallet are kept.</summary>
public interface IWalletHolderStore
{
    /// <summary>Whose wallet this is; null when nobody signed up for it, or there is none.</summary>
    Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken);

    /// <summary>Who signs in with this address (as <see cref="MailAddresses"/> writes it); null when nobody does.</summary>
    Task<WalletHolder?> FindByAddressAsync(string address, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps someone who has just signed up, with their wallet and its empty balances. False, keeping nothing, when somebody already signs in
    /// with that address.
    /// </summary>
    Task<bool> AddAsync(WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken);
}

/// <summary>The sign-in state, sessions and sign-in log of people with a wallet. The account is the wallet's identifier.</summary>
public interface IWalletAccessStore : IAccessStore;
