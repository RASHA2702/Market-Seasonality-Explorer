using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What the secrets kept for wallets are for (<see cref="SecretProtector"/>).</summary>
public static class WalletSecrets
{
    public static string Pin(Guid walletId) => $"wallet-pin:{walletId}";
}

/// <summary>
/// The PINs people pay with. Of each the gateway keeps a hash, encrypted with its key for secrets (<see cref="SecretsOptions.Key"/>). Somebody who can
/// try the million PINs there are finds the right one however slow a hash makes each try, so what protects them is the key, which is not in the
/// database. The hash is there so that nobody reads a PIN who decrypts one.
/// </summary>
public sealed partial class WalletPins(
    WalletPeople people, SecretProtector secrets, IOptions<WalletAccessOptions> options, ILogger<WalletPins> logger)
{
    /// <summary>Few enough to check a PIN with every payment. Passwords, which have no key to protect them, take thirty times as many.</summary>
    private const int Iterations = PasswordHashing.Iterations / 30;

    /// <summary>The person's PIN is this one from now on.</summary>
    /// <param name="walletId">Whose PIN it is.</param>
    /// <param name="pin">What they chose, as <see cref="WalletPin.ReadChoice"/> has read it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<WalletHolder> ChooseAsync(Guid walletId, string pin, CancellationToken cancellationToken)
    {
        string kept;
        try
        {
            kept = secrets.Protect(PasswordHashing.Hash(pin, Iterations), WalletSecrets.Pin(walletId));
        }
        catch (GatewayRuleException noKey)
        {
            LogNoKey(logger, noKey.Message);
            throw new GatewayRuleException("PIN_UNAVAILABLE", "No PIN can be chosen just now. Try again later.");
        }

        return people.ChangeAsync(walletId, (holder, now) => holder.ChoosePin(kept, now), cancellationToken);
    }

    /// <summary>
    /// Refuses unless this is the person's PIN. A wrong one is counted before whoever entered it is told. Nothing cancels this, or somebody who hangs up in
    /// time could try one PIN after the other.
    /// </summary>
    public async Task CheckAsync(Guid walletId, string? typed)
    {
        var entered = WalletPin.Read(typed);
        GatewayRuleException? refusal = null;
        try
        {
            await people.ChangeAsync(
                walletId,
                (holder, now) => refusal = holder.TryPin(
                    kept => PasswordHashing.Verify(entered, secrets.Reveal(kept, WalletSecrets.Pin(walletId))), options.Value.MaxFailedAttempts, now),
                CancellationToken.None);
        }
        catch (SecretUnreadableException unreadable)
        {
            LogUnreadable(logger, walletId, unreadable.Message);
            throw new GatewayRuleException("PIN_UNAVAILABLE", "Your PIN cannot be checked just now. Try again later, or choose another one.");
        }

        if (refusal is not null)
        {
            throw refusal;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Nobody can choose a PIN for their wallet. {Problem}")]
    private static partial void LogNoKey(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Error, Message = "The PIN of wallet {WalletId} cannot be checked. {Problem}")]
    private static partial void LogUnreadable(ILogger logger, Guid walletId, string problem);
}
