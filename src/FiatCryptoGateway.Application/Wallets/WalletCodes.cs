using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What a code was mailed for.</summary>
public enum WalletCodePurpose
{
    SignUp,
    SignIn,
}

/// <summary>
/// A code that was mailed to someone, as the gateway keeps it. Whoever asked for it holds a ticket, and it takes the ticket and the code to
/// go on. The gateway keeps neither: <paramref name="TicketSha256"/> finds the row, and <paramref name="CodeSha256"/> is made of both, so
/// that nobody who reads the database can try the million codes there are.
/// </summary>
/// <param name="TicketSha256">The SHA-256 of the ticket, in lowercase hex.</param>
/// <param name="Purpose">What it was mailed for.</param>
/// <param name="Address">Where it was mailed.</param>
/// <param name="WalletId">For signing in, whose wallet it opens. Null for signing up: there is none yet.</param>
/// <param name="PasswordHash">For signing up, the hash of the password that was chosen. Null for signing in.</param>
/// <param name="CodeSha256">See <see cref="WalletCodes.Hash"/>.</param>
/// <param name="SentAt">When it was mailed.</param>
/// <param name="ExpiresAt">From when on it no longer works.</param>
public sealed record WalletCode(
    string TicketSha256,
    WalletCodePurpose Purpose,
    string Address,
    Guid? WalletId,
    string? PasswordHash,
    string CodeSha256,
    DateTimeOffset SentAt,
    DateTimeOffset ExpiresAt);

/// <summary>What came of entering a code.</summary>
/// <param name="Sent">What was mailed for this ticket.</param>
/// <param name="WasRight">Whether it was the right code, which is now used up.</param>
/// <param name="TriesLeft">After a wrong one, how many more can be tried with this ticket.</param>
public sealed record WalletCodeTry(WalletCode Sent, bool WasRight, int TriesLeft);

/// <summary>Where the codes are kept that were mailed. Every method is atomic, across instances too.</summary>
public interface IWalletCodeStore
{
    /// <summary>
    /// Keeps a code, unless <paramref name="mostInAnHour"/> were mailed to its address for the same purpose in the hour before. False, keeping
    /// nothing, if so. Signing up and signing in are counted apart, so that a stranger who signs up with somebody's address over and over does
    /// not use up the codes they sign in with. Codes that stopped working more than a day before are forgotten.
    /// </summary>
    Task<bool> KeepAsync(WalletCode code, int mostInAnHour, CancellationToken cancellationToken);

    /// <summary>
    /// Tries a code. The right one works once. A wrong one is counted, and number <paramref name="mostWrong"/> ends the ticket. Null when
    /// there is no such ticket, or it no longer works.
    /// </summary>
    Task<WalletCodeTry?> TryAsync(string ticketSha256, string codeSha256, int mostWrong, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Makes tickets and codes, and what is kept of them.</summary>
public static class WalletCodes
{
    public const string TicketPrefix = "wct_";
    public const int CodeLength = 6;

    public static string NewCode() => RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>What is kept of a ticket, or of the secret on a phone that is remembered. Nobody can guess either, so a plain hash is enough.</summary>
    public static string HashSecret(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Made of the ticket and the code: without the ticket, which only the app has, the code cannot be worked out.</summary>
    public static string Hash(string ticket, string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ticket + "\n" + code)));
}
