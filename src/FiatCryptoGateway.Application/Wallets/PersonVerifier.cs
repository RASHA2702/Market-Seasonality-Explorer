using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>
/// The verification company that knows whose passport and visa these are. It holds the numbers and what it knows about the person; the gateway
/// keeps its reference, the last characters of both numbers, and what staff need to compare the papers with.
/// </summary>
public interface IPersonVerifier
{
    /// <summary>
    /// Says whose papers these are. Null when no passport and visa with these numbers belong together, or either of them was never issued.
    /// Throws when the company cannot be reached or does not answer in time; not an <see cref="OperationCanceledException"/>, which means that
    /// the request itself was given up (an HTTP client reports its own timeout as one).
    /// </summary>
    Task<PersonReport?> CheckAsync(PapersNumber passport, PapersNumber visa, CancellationToken cancellationToken);
}
