using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Secrets;

public sealed class SecretsOptions
{
    public const string SectionName = "Gateway:Secrets";

    /// <summary>
    /// Encrypts the secrets the gateway has to read back, such as the key a merchant's authenticator app shares with it, and the PINs of
    /// people with a wallet: 32 random bytes in base64 (<c>openssl rand -base64 32</c>), from an environment variable or a secret store. Kept
    /// in the database only encrypted, those secrets are of no use to someone who has just a copy of the database, so keep this key away
    /// from the database and its backups. Needed once a merchant is invited to sign in or somebody chooses a PIN, unless everything is kept
    /// in memory.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Keys that can still be read but encrypt nothing new. To change the key, list the new one here on every instance first, then make it
    /// <see cref="Key"/> and list the old one here; what the old one encrypted is encrypted again when the gateway starts. Blank entries
    /// are ignored.
    /// </summary>
    public IList<string> PreviousKeys { get; } = [];

    internal IEnumerable<string> PreviousKeysSet => PreviousKeys.Where(key => !string.IsNullOrWhiteSpace(key));
}

/// <summary>Refuses to start with a key that would protect nothing, without ever repeating one in its message.</summary>
public sealed class SecretsOptionsValidator : IValidateOptions<SecretsOptions>
{
    // 32 random bytes have about 30 different values. A key typed by hand or made of one repeated byte has far fewer.
    private const int FewestDifferentBytes = 16;

    public ValidateOptionsResult Validate(string? name, SecretsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        var previous = options.PreviousKeysSet.ToList();
        if (string.IsNullOrWhiteSpace(options.Key))
        {
            if (previous.Count > 0)
            {
                failures.Add($"{SecretsOptions.SectionName}:PreviousKeys is set but Key is not; set Key to the key that encrypts from now on.");
            }
        }
        else if (!IsKey(options.Key))
        {
            failures.Add(Problem("Key"));
        }

        if (!previous.All(IsKey))
        {
            failures.Add(Problem("PreviousKeys"));
        }

        if (failures.Count == 0 && !string.IsNullOrWhiteSpace(options.Key))
        {
            var ids = previous.Append(options.Key).Select(key => new SecretsKey(Convert.FromBase64String(key)).Id).ToList();
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            {
                failures.Add($"{SecretsOptions.SectionName} lists the same key twice; PreviousKeys holds only keys other than Key.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Problem(string setting) =>
        $"{SecretsOptions.SectionName}:{setting} must hold {SecretsKey.Bytes} random bytes in base64, made for example with: openssl rand -base64 {SecretsKey.Bytes}";

    private static bool IsKey(string text)
    {
        Span<byte> bytes = stackalloc byte[SecretsKey.Bytes + 1];
        return Convert.TryFromBase64String(text, bytes, out var written) && written == SecretsKey.Bytes
            && bytes[..written].ToArray().Distinct().Count() >= FewestDifferentBytes;
    }
}
