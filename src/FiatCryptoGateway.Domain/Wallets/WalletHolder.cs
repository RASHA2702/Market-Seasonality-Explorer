namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>
/// Someone with a wallet, and what they sign in with. Each person has one wallet and each wallet one person, so both have the same
/// identifier. What is known about the person is kept apart from the wallet and its movements: it has to go one day, and they have to stay.
/// </summary>
/// <param name="WalletId">Their wallet.</param>
/// <param name="Address">Their e-mail address (<see cref="MailAddresses"/>). A code sent to it is the second thing they sign in with.</param>
/// <param name="PasswordHash">Never the password itself.</param>
/// <param name="SignedUpAt">When they proved that the address is theirs.</param>
public sealed record WalletHolder(Guid WalletId, string Address, string PasswordHash, DateTimeOffset SignedUpAt);
