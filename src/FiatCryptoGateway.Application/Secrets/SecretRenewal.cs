using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Secrets;

/// <summary>A secret as it is kept: what it is for, the record that holds it, and the encrypted text.</summary>
public sealed record KeptSecret(string Purpose, Guid RecordId, string Text);

/// <summary>Storage that holds secrets encrypted by <see cref="SecretProtector"/>.</summary>
public interface ISecretStore
{
    Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stores the same secret as other text. False, changing nothing, when the record no longer holds the text that was listed: someone
    /// set another secret, or another instance was here first.
    /// </summary>
    Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken);
}

/// <summary>
/// Goes through the kept secrets when the gateway starts. Those under a key that is no longer the current one are encrypted again, after
/// which that key can be taken out of the settings. One that cannot be read is reported, and stops nothing else.
/// </summary>
public sealed partial class SecretRenewal(IEnumerable<ISecretStore> stores, SecretProtector protector, ILogger<SecretRenewal> logger)
{
    /// <summary>How many were encrypted again, and how many cannot be read.</summary>
    public async Task<(int Renewed, int Unreadable)> RunAsync(CancellationToken cancellationToken)
    {
        var (renewed, unreadable) = (0, 0);
        foreach (var store in stores)
        {
            foreach (var secret in await store.ListSecretsAsync(cancellationToken))
            {
                try
                {
                    var value = protector.Reveal(secret.Text, secret.Purpose);
                    if (!protector.IsCurrent(secret.Text) &&
                        await store.ReplaceSecretAsync(secret, protector.Protect(value, secret.Purpose), cancellationToken))
                    {
                        renewed++;
                    }
                }
                catch (SecretUnreadableException exception)
                {
                    unreadable++;
                    LogUnreadable(logger, secret.Purpose, exception.Message);
                }
            }
        }

        if (renewed > 0)
        {
            LogRenewed(logger, renewed);
        }

        return (renewed, unreadable);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} kept secrets were encrypted again with the current Gateway:Secrets:Key.")]
    private static partial void LogRenewed(ILogger logger, int count);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "{Purpose}: {Problem} What it is for does not work until its key is back in Gateway:Secrets or it is set again.")]
    private static partial void LogUnreadable(ILogger logger, string purpose, string problem);
}
