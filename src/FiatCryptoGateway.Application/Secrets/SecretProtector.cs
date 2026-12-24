using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Domain;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Secrets;

/// <summary>
/// The key of a gateway that keeps everything in memory and has none in its settings: made at start-up, and gone with everything it
/// encrypted. Storage that outlives the gateway does not register one, so there the key must be set.
/// </summary>
public sealed class TemporarySecretsKey
{
    internal byte[] Value { get; } = RandomNumberGenerator.GetBytes(SecretsKey.Bytes);
}

/// <summary>A kept secret that cannot be read: its key is not in the settings, or it is not what the gateway wrote there.</summary>
public sealed class SecretUnreadableException(string why) : Exception($"A kept secret cannot be read: {why}.");

/// <summary>One encryption key, named by the start of its SHA-256 so that a secret can say which key it needs.</summary>
internal sealed record SecretsKey(byte[] Value)
{
    public const int Bytes = 32;
    public const int IdLength = 8;

    public string Id { get; } = Convert.ToHexStringLower(SHA256.HashData(Value))[..IdLength];
}

/// <summary>
/// Encrypts the secrets the gateway has to read back (AES-256-GCM), for storing. What a secret is for, such as one merchant's
/// authenticator, is bound to it: text copied to another merchant's row, or used as another kind of secret, does not open. The text says
/// which key it needs, so a key can be changed while secrets under the one before stay readable.
/// </summary>
public sealed class SecretProtector
{
    private const string Version = "v1";
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly SecretsKey? _current;
    private readonly Dictionary<string, SecretsKey> _keys;

    public SecretProtector(IOptions<SecretsOptions> options, IEnumerable<TemporarySecretsKey> temporary)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value;
        _current = !string.IsNullOrWhiteSpace(settings.Key)
            ? new SecretsKey(Convert.FromBase64String(settings.Key))
            : temporary.FirstOrDefault() is { } made ? new SecretsKey(made.Value) : null;
        _keys = settings.PreviousKeysSet.Select(key => new SecretsKey(Convert.FromBase64String(key))).ToDictionary(key => key.Id, StringComparer.Ordinal);
        if (_current is not null)
        {
            _keys[_current.Id] = _current;
        }
    }

    /// <summary>Refuses with <c>SECRETS_KEY_NOT_SET</c> when there is no key, so nobody starts what could not be finished.</summary>
    public void RequireKey() => _ = Current;

    /// <summary>The text to store for <paramref name="secret"/>. It differs each time, even for the same secret.</summary>
    public string Protect(string secret, string purpose)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var key = Current;
        var plain = Encoding.UTF8.GetBytes(secret);
        var body = new byte[NonceBytes + TagBytes + plain.Length];
        RandomNumberGenerator.Fill(body.AsSpan(0, NonceBytes));
        using (var aes = new AesGcm(key.Value, TagBytes))
        {
            aes.Encrypt(
                body.AsSpan(0, NonceBytes), plain, body.AsSpan(NonceBytes + TagBytes), body.AsSpan(NonceBytes, TagBytes), Context(key, purpose));
        }

        CryptographicOperations.ZeroMemory(plain);
        return $"{Version}.{key.Id}.{Base64Url.EncodeToString(body)}";
    }

    /// <summary>The secret in <paramref name="text"/>, which must have been stored for the same purpose.</summary>
    /// <exception cref="SecretUnreadableException">The text cannot be read. The message never repeats it.</exception>
    public string Reveal(string text, string purpose)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Split('.') is not [Version, { Length: SecretsKey.IdLength } keyId, var encoded] || !keyId.All(char.IsAsciiHexDigitLower) ||
            !Base64Url.IsValid(encoded, out var length) || length < NonceBytes + TagBytes)
        {
            throw new SecretUnreadableException("it is not in the form the gateway writes");
        }

        if (!_keys.TryGetValue(keyId, out var key))
        {
            throw new SecretUnreadableException($"it needs the key {keyId}, which is not in {SecretsOptions.SectionName}");
        }

        var body = Base64Url.DecodeFromChars(encoded);
        var plain = new byte[body.Length - NonceBytes - TagBytes];
        try
        {
            using var aes = new AesGcm(key.Value, TagBytes);
            aes.Decrypt(
                body.AsSpan(0, NonceBytes), body.AsSpan(NonceBytes + TagBytes), body.AsSpan(NonceBytes, TagBytes), plain, Context(key, purpose));
            return Encoding.UTF8.GetString(plain);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new SecretUnreadableException("it was changed, or it belongs to something else");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Whether <paramref name="text"/> is encrypted with the key in use now; otherwise it is due to be encrypted again.</summary>
    public bool IsCurrent(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _current is { } key && text.StartsWith($"{Version}.{key.Id}.", StringComparison.Ordinal);
    }

    private SecretsKey Current =>
        _current ?? throw new GatewayRuleException(
            "SECRETS_KEY_NOT_SET",
            $"The gateway has no key to keep secrets with. Set {SecretsOptions.SectionName}:Key to {SecretsKey.Bytes} random bytes in base64 (README, \"Merchant accounts\").");

    private static byte[] Context(SecretsKey key, string purpose) => Encoding.UTF8.GetBytes($"{Version}\n{key.Id}\n{purpose}");
}
