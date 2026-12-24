using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>A key and the merchant it belongs to.</summary>
public sealed record MerchantKeyOwner(string ClientId, MerchantApiKey Key);

/// <summary>What a list of merchants shows of one: how it is set up, and the business it sent last (null when it has sent none).</summary>
public sealed record MerchantOverview(MerchantDetails Details, BusinessCheck? Business);

/// <summary>
/// The merchants the gateway keeps itself, with what they sign in with, where their notifications go, their businesses, their API keys and
/// their history.
/// </summary>
public interface IMerchantStore : ISecretStore
{
    /// <summary>The merchant with its keys and its history; null when the gateway keeps none with this ID.</summary>
    Task<Merchant?> FindAsync(string clientId, CancellationToken cancellationToken);

    /// <summary>How each of these merchants is set up. One the gateway does not keep is left out.</summary>
    Task<IReadOnlyList<MerchantDetails>> FindDetailsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken);

    /// <summary>Every merchant the gateway keeps, the newest first.</summary>
    Task<IReadOnlyList<MerchantOverview>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Keeps a merchant that has just been opened. False, keeping nothing, when the ID is or ever was a merchant's, whatever its
    /// capitals and wherever it was kept: the books still name it.
    /// </summary>
    Task<bool> AddAsync(Merchant merchant, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a change, with its history, or throws <see cref="MerchantConcurrencyException"/> when the merchant was changed since it
    /// was read. When its keys were last used is not part of a change, and is never put back by one.
    /// </summary>
    Task SaveAsync(Merchant merchant, CancellationToken cancellationToken);

    /// <summary>What this merchant signs in with; null when it has not set that up, or is not kept by the gateway.</summary>
    Task<MerchantSignInOwner?> FindSignInAsync(string clientId, CancellationToken cancellationToken);

    /// <summary>
    /// The ID of the merchant whose latest invitation has this SHA-256 (lowercase hex), whether or not it has expired; null when there is
    /// none, or when it was used, replaced or taken back.
    /// </summary>
    Task<string?> FindInvitedAsync(string tokenSha256, CancellationToken cancellationToken);

    /// <summary>Where this merchant's notifications go; null when it gets none, or is not kept by the gateway.</summary>
    Task<MerchantWebhook?> FindWebhookAsync(string clientId, CancellationToken cancellationToken);

    /// <summary>The key with this SHA-256 (lowercase hex), revoked or not, and whose it is; null when there is none.</summary>
    Task<MerchantKeyOwner?> FindKeyAsync(string keySha256, CancellationToken cancellationToken);

    /// <summary>Notes when a key was used, unless it is revoked or a later use is already noted.</summary>
    Task RecordKeyUseAsync(Guid keyId, DateTimeOffset usedAt, CancellationToken cancellationToken);
}

public sealed class MerchantConcurrencyException : Exception
{
    public MerchantConcurrencyException()
        : this("The merchant was changed by someone else; load it again.")
    {
    }

    public MerchantConcurrencyException(string message)
        : base(message)
    {
    }

    public MerchantConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The API keys the gateway makes for its merchants: 256 random bits behind a prefix that says what the key is and that it is for
/// testing. The gateway keeps the SHA-256 and shows the key once, to the merchant who made it.
/// </summary>
public static class MerchantApiKeys
{
    public const string Prefix = "gwk_test_";
    private const int RandomBytes = 32;
    private static readonly int Length = Prefix.Length + Base64Url.GetEncodedLength(RandomBytes);

    public static string New() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomBytes));

    /// <summary>Whether this can be such a key at all, so that storage is not asked about anything else.</summary>
    public static bool IsWellFormed(string? key) =>
        key is not null && key.Length == Length && key.StartsWith(Prefix, StringComparison.Ordinal) && Base64Url.IsValid(key.AsSpan(Prefix.Length));

    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

/// <summary>
/// Opens and changes the merchants the gateway keeps. Staff (reviewers) open them, decide when they may take payments, and set their
/// limits and terms; a merchant makes and revokes its own API keys, and staff can revoke one but never make or see one. The same goes for
/// what a merchant signs in with (<see cref="MerchantAccessService"/>) and what it sets itself (<see cref="MerchantOwnSettings"/>). Its
/// business is checked by <see cref="BusinessVerification"/>. One change to a merchant runs at a time, on every instance.
/// </summary>
public sealed class MerchantRegistry(
    IMerchantStore store,
    IConfiguredMerchants configured,
    IOptions<ReviewerAccessOptions> reviewers,
    IOrderLocks locks,
    TimeProvider time)
{
    /// <summary>
    /// Opens an account under an ID nobody has: not a merchant in the settings, not a merchant that was ever kept, and not a
    /// reviewer, so that every name in the books, the histories and the logs means one party.
    /// </summary>
    public async Task<Merchant> OpenAsync(
        string? clientId,
        string? name,
        MerchantFeeTerms fees,
        MerchantScheduleTerms schedule,
        string reviewer,
        string? reason,
        CancellationToken cancellationToken)
    {
        var merchant = Merchant.Open(clientId?.Trim(), name?.Trim(), fees, schedule, reviewer, reason, time.GetUtcNow());
        var usedInSettings = configured.All.Select(other => other.ClientId)
            .Concat(reviewers.Value.Reviewers.Select(other => other.Username))
            .Contains(merchant.ClientId, StringComparer.OrdinalIgnoreCase);
        if (usedInSettings || !await store.AddAsync(merchant, cancellationToken))
        {
            throw new GatewayRuleException(
                "MERCHANT_ID_TAKEN", "Another merchant or a reviewer has that ID, or had it before; choose another merchant ID.");
        }

        return merchant;
    }

    public Task<IReadOnlyList<MerchantOverview>> ListAsync(CancellationToken cancellationToken) => store.ListAsync(cancellationToken);

    public async Task<Merchant> GetAsync(string clientId, CancellationToken cancellationToken) =>
        await store.FindAsync(clientId, cancellationToken) ?? throw NotKept(clientId);

    public Task<Merchant> ActivateAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.Activate(reviewer, reason, now), cancellationToken);

    public Task<Merchant> SuspendAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.Suspend(reviewer, reason, now), cancellationToken);

    public Task<Merchant> ResumeAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.Resume(reviewer, reason, now), cancellationToken);

    public Task<Merchant> RenameAsync(string clientId, string? name, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.Rename(name?.Trim(), reviewer, reason, now), cancellationToken);

    public Task<Merchant> SetTierAsync(string clientId, MerchantTier tier, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.SetTier(tier, reviewer, reason, now), cancellationToken);

    public Task<Merchant> SetTermsAsync(
        string clientId, MerchantFeeTerms fees, MerchantScheduleTerms schedule, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.SetTerms(fees, schedule, reviewer, reason, now), cancellationToken);

    /// <summary>The merchant makes a key for itself. <c>Secret</c> is the key: it is returned here and kept nowhere.</summary>
    public async Task<(MerchantApiKey Key, string Secret)> CreateKeyAsync(string clientId, string? label, CancellationToken cancellationToken)
    {
        var secret = MerchantApiKeys.New();
        var keyId = Guid.NewGuid();
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        var merchant = await ChangeAsync(
            clientId,
            (account, now) => account.AddKey(keyId, MerchantApiKeys.Hash(secret), secret[^4..], cleanLabel, now),
            cancellationToken);
        return (merchant.FindKey(keyId)!, secret);
    }

    /// <summary>The merchant revokes one of its own keys.</summary>
    public async Task<MerchantApiKey> RevokeKeyAsync(string clientId, Guid keyId, CancellationToken cancellationToken) =>
        (await ChangeAsync(clientId, (merchant, now) => Known(merchant, keyId).RevokeKey(keyId, clientId, null, now), cancellationToken)).FindKey(keyId)!;

    /// <summary>Staff revoke a merchant's key, for example one that was seen where it should not be. A reason is required.</summary>
    public Task<Merchant> RevokeKeyByReviewerAsync(string clientId, Guid keyId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => Known(merchant, keyId).RevokeKey(keyId, reviewer, reason, now), cancellationToken);

    /// <summary>Staff stop a merchant's notifications, for example when it was not the merchant who said where they go. A reason is required.</summary>
    public Task<Merchant> RemoveWebhookByReviewerAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.RemoveWebhook(reviewer, reason, now), cancellationToken);

    /// <summary>Staff take the way back to the merchant off its checkout pages, for example when it leads somewhere else. A reason is required.</summary>
    public Task<Merchant> RemoveReturnUrlByReviewerAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.RemoveReturnUrl(reviewer, reason, now), cancellationToken);

    /// <summary>Staff stop the merchant signing in, and a link that could still be used. A reason is required.</summary>
    public Task<Merchant> RemoveSignInAsync(string clientId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.RemoveSignIn(reviewer, reason, now), cancellationToken);

    internal Task<Merchant> InviteAsync(
        string clientId, string tokenSha256, TimeSpan lifetime, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.Invite(Guid.NewGuid(), tokenSha256, now + lifetime, reviewer, reason, now), cancellationToken);

    internal Task<Merchant> SetSignInAsync(
        string clientId, string tokenSha256, string passwordHash, string authenticatorKey, CancellationToken cancellationToken) =>
        ChangeAsync(clientId, (merchant, now) => merchant.SetSignIn(tokenSha256, Guid.NewGuid(), passwordHash, authenticatorKey, now), cancellationToken);

    /// <summary>Makes one change to a merchant while nobody else can, and saves it when the merchant recorded something.</summary>
    internal async Task<Merchant> ChangeAsync(string clientId, Action<Merchant, DateTimeOffset> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        await using (await locks.AcquireAsync(OrderLockKeys.Account(clientId), cancellationToken))
        {
            var merchant = await GetAsync(clientId, cancellationToken);
            var recorded = merchant.History.Count;
            change(merchant, time.GetUtcNow());
            if (merchant.History.Count > recorded)
            {
                await store.SaveAsync(merchant, cancellationToken);
            }

            return merchant;
        }
    }

    private static Merchant Known(Merchant merchant, Guid keyId) =>
        merchant.FindKey(keyId) is null ? throw new ResourceNotFoundException("API_KEY_NOT_FOUND", "The API key does not exist.") : merchant;

    private Exception NotKept(string clientId) =>
        configured.All.Any(merchant => string.Equals(merchant.ClientId, clientId, StringComparison.Ordinal))
            ? new GatewayRuleException(
                "MERCHANT_KEPT_IN_SETTINGS", "This merchant is written in the gateway's settings (Gateway:ApiKeys), so it is changed there and not here.")
            : new ResourceNotFoundException("MERCHANT_NOT_FOUND", "The merchant does not exist.");
}

/// <summary>Recognises the API keys the gateway made for its merchants.</summary>
public sealed class MerchantKeySignIn(IMerchantStore store, TimeProvider time)
{
    /// <summary>How exactly a key's last use is kept: a busy key is noted at most this often.</summary>
    public static readonly TimeSpan UseIsNotedEvery = TimeSpan.FromMinutes(1);

    /// <summary>The merchant whose key this is; null when it is not a key the gateway made, or a revoked one.</summary>
    public async Task<string?> FindMerchantAsync(string? key, CancellationToken cancellationToken)
    {
        if (!MerchantApiKeys.IsWellFormed(key) || await store.FindKeyAsync(MerchantApiKeys.Hash(key!), cancellationToken) is not { Key.IsActive: true } owner)
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (owner.Key.LastUsedAt is not { } noted || now - noted >= UseIsNotedEvery)
        {
            await store.RecordKeyUseAsync(owner.Key.KeyId, now, cancellationToken);
        }

        return owner.ClientId;
    }
}
