using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Merchants;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The merchants the gateway keeps, in memory. Keeps copies, so a change is visible only once saved and a stale copy cannot overwrite
/// a newer one. When a key was last used is kept apart from the merchant, because it is not a change to it.
/// </summary>
public sealed class InMemoryMerchantStore : IMerchantStore
{
    private readonly Dictionary<string, Merchant> _merchants = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, DateTimeOffset> _keyUses = [];
    private readonly Lock _gate = new();

    public Task<Merchant?> FindAsync(string clientId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _merchants.TryGetValue(clientId, out var stored)
                    ? Merchant.Restore(
                        stored.Details, stored.Invitation, stored.SignIn, stored.Keys.Select(WithUse), stored.History, stored.Version)
                    : null);
        }
    }

    public Task<IReadOnlyList<MerchantDetails>> FindDetailsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        lock (_gate)
        {
            IReadOnlyList<MerchantDetails> found = _merchants.Values
                .Where(merchant => clientIds.Contains(merchant.ClientId))
                .Select(merchant => merchant.Details)
                .OrderBy(details => details.ClientId, StringComparer.Ordinal)
                .ToList()
                .AsReadOnly();
            return Task.FromResult(found);
        }
    }

    public Task<IReadOnlyList<MerchantDetails>> ListAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<MerchantDetails> all = _merchants.Values
                .Select(merchant => merchant.Details)
                .OrderByDescending(details => details.OpenedAt)
                .ThenBy(details => details.ClientId, StringComparer.Ordinal)
                .ToList()
                .AsReadOnly();
            return Task.FromResult(all);
        }
    }

    public Task<bool> AddAsync(Merchant merchant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(merchant);
        ArgumentOutOfRangeException.ThrowIfNotEqual(merchant.Version, 0);
        lock (_gate)
        {
            if (_merchants.ContainsKey(merchant.ClientId))
            {
                return Task.FromResult(false);
            }

            merchant.Version = 1;
            _merchants[merchant.ClientId] = merchant.Copy();
            return Task.FromResult(true);
        }
    }

    public Task SaveAsync(Merchant merchant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(merchant);
        lock (_gate)
        {
            if (!_merchants.TryGetValue(merchant.ClientId, out var stored) || stored.Version != merchant.Version)
            {
                throw new MerchantConcurrencyException();
            }

            merchant.Version++;
            _merchants[merchant.ClientId] = merchant.Copy();
        }

        return Task.CompletedTask;
    }

    public Task<MerchantSignInOwner?> FindSignInAsync(string clientId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _merchants.GetValueOrDefault(clientId) is { SignIn: { } signIn } merchant ? new MerchantSignInOwner(merchant.Details.Name, signIn) : null);
        }
    }

    public Task<string?> FindInvitedAsync(string tokenSha256, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_merchants.Values.FirstOrDefault(merchant => merchant.Invitation?.TokenSha256 == tokenSha256)?.ClientId);
        }
    }

    public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var secrets = new List<KeptSecret>();
            foreach (var merchant in _merchants.Values)
            {
                if (merchant.SignIn is { } signIn)
                {
                    secrets.Add(new KeptSecret(MerchantSecrets.Authenticator(merchant.ClientId), signIn.SignInId, signIn.AuthenticatorKey));
                }
            }

            return Task.FromResult<IReadOnlyList<KeptSecret>>(secrets.AsReadOnly());
        }
    }

    public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        lock (_gate)
        {
            var merchant = _merchants.Values.FirstOrDefault(
                merchant => merchant.SignIn?.SignInId == secret.RecordId && merchant.SignIn.AuthenticatorKey == secret.Text);
            if (merchant is null)
            {
                return Task.FromResult(false);
            }

            _merchants[merchant.ClientId] = Merchant.Restore(
                merchant.Details, merchant.Invitation, merchant.SignIn! with { AuthenticatorKey = text }, merchant.Keys, merchant.History, merchant.Version);
            return Task.FromResult(true);
        }
    }

    public Task<MerchantKeyOwner?> FindKeyAsync(string keySha256, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(
                (from merchant in _merchants.Values
                 from key in merchant.Keys
                 where key.KeySha256 == keySha256
                 select new MerchantKeyOwner(merchant.ClientId, WithUse(key))).FirstOrDefault());
        }
    }

    public Task RecordKeyUseAsync(Guid keyId, DateTimeOffset usedAt, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var key = _merchants.Values.SelectMany(merchant => merchant.Keys).FirstOrDefault(key => key.KeyId == keyId);
            if (key is { IsActive: true } && !(_keyUses.TryGetValue(keyId, out var noted) && noted >= usedAt))
            {
                _keyUses[keyId] = usedAt;
            }
        }

        return Task.CompletedTask;
    }

    private MerchantApiKey WithUse(MerchantApiKey key) => _keyUses.TryGetValue(key.KeyId, out var usedAt) ? key with { LastUsedAt = usedAt } : key;
}
