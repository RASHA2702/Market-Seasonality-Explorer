using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Opening and changing the merchants the gateway keeps, and signing in with the keys it makes for them.</summary>
public sealed class MerchantRegistryTests
{
    private const string Why = "Agreement signed on 20 December.";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly InMemoryMerchantStore _store = new();

    [Fact]
    public async Task AnOpenedMerchant_IsKept_AndListedNewestFirst()
    {
        var registry = Registry();
        await registry.OpenAsync(" acme ", " Acme Books ", new MerchantFeeTerms(100), MerchantScheduleTerms.None, "asha", Why, None);
        _time.Advance(TimeSpan.FromHours(1));
        await registry.OpenAsync("initech", "Initech", MerchantFeeTerms.None, MerchantScheduleTerms.None, "ravi", Why, None);
        await registry.OpenAsync("globex", "Globex", MerchantFeeTerms.None, MerchantScheduleTerms.None, "ravi", Why, None);

        var acme = await registry.GetAsync("acme", None);

        Assert.Equal(("Acme Books", MerchantStatus.Onboarding, 100, Start), (acme.Details.Name, acme.Status, acme.Details.Fees.ServiceFeeBasisPoints, acme.Details.OpenedAt));
        Assert.Equal(1, acme.Version);
        Assert.Equal(["globex", "initech", "acme"], (await registry.ListAsync(None)).Select(merchant => merchant.Details.ClientId)); // two at one moment: by ID
    }

    [Theory]
    [InlineData("from-settings")] // a merchant in the settings, in the same capitals
    [InlineData("mixed-case")]    // and in others
    [InlineData("asha")]          // a reviewer
    [InlineData("acme")]          // one the gateway keeps already
    public async Task AnIdSomeoneHas_IsNotGivenOut(string taken)
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(
            () => registry.OpenAsync(taken, "Another", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None));

        Assert.Equal("MERCHANT_ID_TAKEN", refusal.Code);
        Assert.Equal("Acme", Assert.Single(await registry.ListAsync(None)).Details.Name);
    }

    [Fact]
    public async Task StaffTakeAMerchantThroughItsLife()
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        await _store.VerifyBusinessAsync("acme", Start);

        await registry.ActivateAsync("acme", "asha", "Checked.", None);
        await registry.SetTierAsync("acme", MerchantTier.Verified, "asha", "Full checks.", None);
        await registry.SetTermsAsync("acme", new MerchantFeeTerms(FixedFee: 3m), new MerchantScheduleTerms(DelayDays: 2), "asha", "Agreed.", None);
        await registry.RenameAsync("acme", " Acme Books ", "asha", "Typing mistake.", None);
        await registry.SuspendAsync("acme", "ravi", "Complaints.", None);
        var after = await registry.ResumeAsync("acme", "asha", "Settled.", None);

        Assert.Equal(
            new MerchantDetails("acme", "Acme Books", MerchantStatus.Active, MerchantTier.Verified, new MerchantFeeTerms(FixedFee: 3m), new MerchantScheduleTerms(DelayDays: 2), Start),
            after.Details);
        var stored = await registry.GetAsync("acme", None);
        Assert.Equal(after.Details, stored.Details);
        Assert.Equal(8, stored.Version);
        Assert.Equal(
            [
                (MerchantActionKind.Opened, "asha"), (MerchantActionKind.BusinessSent, "acme"), (MerchantActionKind.Activated, "asha"),
                (MerchantActionKind.TierChanged, "asha"), (MerchantActionKind.TermsChanged, "asha"), (MerchantActionKind.Renamed, "asha"),
                (MerchantActionKind.Suspended, "ravi"), (MerchantActionKind.Resumed, "asha"),
            ],
            stored.History.Select(action => (action.Kind, action.Actor)));
    }

    [Fact]
    public async Task AChangeThatChangesNothing_IsNotSaved()
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);

        await registry.SetTierAsync("acme", MerchantTier.Standard, "asha", Why, None);

        Assert.Equal(1, (await registry.GetAsync("acme", None)).Version);
    }

    [Fact]
    public async Task AMerchantInTheSettings_IsChangedThere_AndOneNobodyKnowsIsNotFound()
    {
        var registry = Registry();

        Assert.Equal(
            "MERCHANT_KEPT_IN_SETTINGS",
            (await Assert.ThrowsAsync<GatewayRuleException>(() => registry.SuspendAsync("from-settings", "asha", Why, None))).Code);
        Assert.Equal(
            "MERCHANT_NOT_FOUND", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => registry.SuspendAsync("nobody", "asha", Why, None))).Code);
        Assert.Equal("MERCHANT_NOT_FOUND", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => registry.GetAsync("nobody", None))).Code);
    }

    [Fact]
    public async Task AKey_IsGivenOutOnce_AndSignsItsMerchantIn()
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        await registry.OpenAsync("globex", "Globex", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);

        var (key, secret) = await registry.CreateKeyAsync("acme", " Website ", None);
        var (_, other) = await registry.CreateKeyAsync("globex", " ", None);

        Assert.StartsWith("gwk_test_", secret, StringComparison.Ordinal);
        Assert.Equal(52, secret.Length);
        Assert.NotEqual(secret, other);
        Assert.Equal((MerchantApiKeys.Hash(secret), secret[^4..], "Website", "acme"), (key.KeySha256, key.Hint, key.Label, key.CreatedBy));
        Assert.Null(Assert.Single((await registry.GetAsync("globex", None)).Keys).Label);
        var signIn = new MerchantKeySignIn(_store, _time);
        Assert.Equal("acme", await signIn.FindMerchantAsync(secret, None));
        Assert.Equal("globex", await signIn.FindMerchantAsync(other, None));
    }

    [Fact]
    public async Task ARevokedKey_SignsNobodyIn()
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        var (first, firstSecret) = await registry.CreateKeyAsync("acme", null, None);
        var (second, secondSecret) = await registry.CreateKeyAsync("acme", null, None);
        var signIn = new MerchantKeySignIn(_store, _time);

        var revoked = await registry.RevokeKeyAsync("acme", first.KeyId, None);
        Assert.Equal(("acme", Start), (revoked.RevokedBy, revoked.RevokedAt!.Value));
        Assert.Null(await signIn.FindMerchantAsync(firstSecret, None));
        Assert.Equal("acme", await signIn.FindMerchantAsync(secondSecret, None));

        var after = await registry.RevokeKeyByReviewerAsync("acme", second.KeyId, "asha", "Seen in a public place.", None);
        Assert.Equal(("asha", "Seen in a public place."), (after.FindKey(second.KeyId)!.RevokedBy, after.History[^1].Reason));
        Assert.Null(await signIn.FindMerchantAsync(secondSecret, None));
    }

    [Fact]
    public async Task StaffRevokeAKeyOnlyWithAReason_AndOnlyTheMerchantsOwnKeysAreFound()
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        await registry.OpenAsync("globex", "Globex", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        var (key, _) = await registry.CreateKeyAsync("acme", null, None);

        foreach (var missing in new[] { null, "", " " })
        {
            Assert.Equal(
                "REASON_REQUIRED",
                (await Assert.ThrowsAsync<GatewayRuleException>(() => registry.RevokeKeyByReviewerAsync("acme", key.KeyId, "asha", missing, None))).Code);
        }

        Assert.Equal(
            "API_KEY_NOT_FOUND", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => registry.RevokeKeyAsync("globex", key.KeyId, None))).Code);
        Assert.Equal(
            "API_KEY_NOT_FOUND",
            (await Assert.ThrowsAsync<ResourceNotFoundException>(() => registry.RevokeKeyByReviewerAsync("globex", key.KeyId, "asha", Why, None))).Code);
        Assert.True((await registry.GetAsync("acme", None)).FindKey(key.KeyId)!.IsActive);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gwk_test_")]
    [InlineData("gwk_test_short")]
    public async Task WhatCannotBeOneOfTheseKeys_IsNotLookedUp(string? key)
    {
        Assert.False(MerchantApiKeys.IsWellFormed(key));
        Assert.Null(await new MerchantKeySignIn(new NoStorage(), _time).FindMerchantAsync(key, None));
    }

    [Fact]
    public void AKeyWithAnotherBeginningOrAnotherAlphabet_IsNotOneOfThese()
    {
        var key = MerchantApiKeys.New();

        Assert.True(MerchantApiKeys.IsWellFormed(key));
        Assert.False(MerchantApiKeys.IsWellFormed("gwk_live_" + key[9..]));
        Assert.False(MerchantApiKeys.IsWellFormed(key[..^1] + "+"));
        Assert.False(MerchantApiKeys.IsWellFormed(key + "A"));
        Assert.False(MerchantApiKeys.IsWellFormed(key[..^1]));
    }

    [Fact]
    public async Task AKeysLastUse_IsNotedOnceAMinute_AndASaveDoesNotPutItBack()
    {
        var registry = Registry();
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        var (key, secret) = await registry.CreateKeyAsync("acme", null, None);
        var signIn = new MerchantKeySignIn(_store, _time);
        var held = await _store.FindAsync("acme", None);
        Assert.Null(held!.FindKey(key.KeyId)!.LastUsedAt);

        await signIn.FindMerchantAsync(secret, None);
        Assert.Equal(Start, await LastUseAsync());
        _time.Advance(TimeSpan.FromSeconds(59));
        await signIn.FindMerchantAsync(secret, None);
        Assert.Equal(Start, await LastUseAsync());
        _time.Advance(TimeSpan.FromSeconds(1));
        await signIn.FindMerchantAsync(secret, None);
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());

        held.Rename("Another", "asha", Why, _time.GetUtcNow()); // read before the key was used, saved after: using a key is not a change to the merchant
        await _store.SaveAsync(held, None);
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());

        await _store.RecordKeyUseAsync(key.KeyId, Start, None); // an instance whose note arrives late
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());
        await registry.RevokeKeyAsync("acme", key.KeyId, None);
        await _store.RecordKeyUseAsync(key.KeyId, Start.AddHours(1), None);
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());

        async Task<DateTimeOffset?> LastUseAsync()
        {
            var found = (await _store.FindKeyAsync(MerchantApiKeys.Hash(secret), None))!.Key;
            Assert.Equal(found, (await _store.FindAsync("acme", None))!.FindKey(key.KeyId)); // and the merchant's own list of keys agrees
            return found.LastUsedAt;
        }
    }

    [Fact]
    public async Task AStaleCopy_CannotOverwriteANewerChange_AndACopyIsNotTheStoredOne()
    {
        var opened = Merchant.Open("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Start).WithVerifiedBusiness(Start);
        Assert.True(await _store.AddAsync(opened, None));
        Assert.Equal(1, opened.Version);
        opened.Activate("asha", Why, Start);
        Assert.Equal(MerchantStatus.Onboarding, (await _store.FindAsync("acme", None))!.Status); // it was kept as it was then
        var first = (await _store.FindAsync("acme", None))!;
        var second = (await _store.FindAsync("acme", None))!;
        first.Activate("asha", Why, Start);
        Assert.Equal(MerchantStatus.Onboarding, (await _store.FindAsync("acme", None))!.Status); // not visible before it is saved
        await _store.SaveAsync(first, None);
        first.Suspend("asha", Why, Start);
        Assert.Equal(MerchantStatus.Active, (await _store.FindAsync("acme", None))!.Status);

        second.Rename("Another", "asha", Why, Start);

        await Assert.ThrowsAsync<MerchantConcurrencyException>(() => _store.SaveAsync(second, None));
        Assert.Equal("Acme", (await _store.FindAsync("acme", None))!.Details.Name);
        await Assert.ThrowsAsync<MerchantConcurrencyException>(
            () => _store.SaveAsync(Merchant.Open("never-added", "X", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Start), None));
    }

    [Fact]
    public async Task DetailsOfSeveralMerchants_LeaveOutTheOnesNotKept()
    {
        var registry = Registry();
        await registry.OpenAsync("globex", "Globex", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        await registry.OpenAsync("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        await registry.OpenAsync("initech", "Initech", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);

        Assert.Equal(["acme", "globex"], (await _store.FindDetailsAsync(["globex", "nobody", "acme"], None)).Select(merchant => merchant.ClientId));
        Assert.Empty(await _store.FindDetailsAsync([], None));
        Assert.Null(await _store.FindAsync("nobody", None));
        Assert.Null(await _store.FindKeyAsync(new string('0', 64), None));
    }

    private MerchantRegistry Registry()
    {
        var reviewers = new ReviewerAccessOptions();
        reviewers.Reviewers.Add(new ReviewerAccount { Username = "asha" });
        return new MerchantRegistry(_store, new Settings(), Options.Create(reviewers), new InMemoryOrderLocks(), _time);
    }

    private sealed class Settings : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All =>
            [new("from-settings", "From the settings", MerchantTier.Standard, MerchantTerms.Standard), new("Mixed-Case", "Mixed", MerchantTier.Standard, MerchantTerms.Standard)];

        public MerchantProfile? Find(string clientId) => All.FirstOrDefault(merchant => merchant.ClientId == clientId);

        public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
    }

    /// <summary>Fails if it is asked anything.</summary>
    private sealed class NoStorage : IMerchantStore
    {
        public Task<Merchant?> FindAsync(string clientId, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<IReadOnlyList<MerchantDetails>> FindDetailsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<IReadOnlyList<MerchantOverview>> ListAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<bool> AddAsync(Merchant merchant, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task SaveAsync(Merchant merchant, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<MerchantKeyOwner?> FindKeyAsync(string keySha256, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task RecordKeyUseAsync(Guid keyId, DateTimeOffset usedAt, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<MerchantSignInOwner?> FindSignInAsync(string clientId, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<string?> FindInvitedAsync(string tokenSha256, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<MerchantWebhook?> FindWebhookAsync(string clientId, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
