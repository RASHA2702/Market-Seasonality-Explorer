using System.Security.Cryptography;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>A merchant's invitation, its sign-in and its sessions, in a real PostgreSQL.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantAccessTests(PostgresFixture fixture)
{
    private const string Why = "Agreement signed on 20 December.";
    private const string Password = "correct horse battery staple";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 30, 0, 123, 456, TimeSpan.Zero);

    // Made at run time, so no key-like text sits in the repository.
    private static readonly string FirstKey = SomeKey(1);
    private static readonly string SecondKey = SomeKey(101);

    [Fact]
    public async Task ASignIn_IsSetUpOnOneInstance_AndUsedOnAnother()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = Instance(time);
        await using var second = Instance(time);
        var id = await OpenMerchantAsync(first);

        var (invited, link) = await first.GetRequiredService<MerchantAccessService>().InviteAsync(id, "asha", Why, None);
        Assert.Equal(invited.Invitation, (await StoredAsync(second, id)).Invitation);
        Assert.Equal(new MerchantInvitation(invited.Invitation!.InvitationId, MerchantApiKeys.Hash(TokenIn(link)), Start, "asha", Start.AddDays(7)), invited.Invitation);

        time.Advance(TimeSpan.FromHours(1));
        var access = second.GetRequiredService<MerchantAccessService>();
        var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        Assert.Equal(id, await first.GetRequiredService<IMerchantStore>().FindInvitedAsync(MerchantApiKeys.Hash(TokenIn(link)), None));
        var signIn = await access.AcceptInvitationAsync(TokenIn(link), Password, key, CodeFor(key, time), None);

        Assert.Null(await first.GetRequiredService<IMerchantStore>().FindInvitedAsync(MerchantApiKeys.Hash(TokenIn(link)), None));
        Assert.Equal(signIn.Identity, await first.GetRequiredService<MerchantAccessService>().AuthenticateAsync(signIn.Token, None));
        var merchant = await StoredAsync(first, id);
        Assert.Null(merchant.Invitation);
        Assert.Equal(Start.AddHours(1), merchant.SignIn!.SetAt);
        Assert.True(PasswordHashing.Verify(Password, merchant.SignIn.PasswordHash));
        Assert.Equal(key, first.GetRequiredService<SecretProtector>().Reveal(merchant.SignIn.AuthenticatorKey, MerchantSecrets.Authenticator(id)));
        Assert.Equal(new MerchantSignInOwner("Acme", merchant.SignIn), await first.GetRequiredService<IMerchantStore>().FindSignInAsync(id, None));
        Assert.Equal(
            [MerchantActionKind.Opened, MerchantActionKind.Invited, MerchantActionKind.SignInSet], merchant.History.Select(action => action.Kind));

        time.Advance(TimeSpan.FromMinutes(1));
        var next = await first.GetRequiredService<MerchantAccessService>().SignInAsync(id, Password, CodeFor(key, time), None);
        Assert.Equal(Start.AddHours(1), next!.History.PreviousSignInAt);
    }

    [Fact]
    public async Task WhatIsReplacedOrTakenAway_IsClosed_AndItsSecretsAreWiped()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = Instance(time);
        var id = await OpenMerchantAsync(services);
        var access = services.GetRequiredService<MerchantAccessService>();
        await access.InviteAsync(id, "asha", Why, None); // never used: the next one replaces it
        time.Advance(TimeSpan.FromMinutes(1));
        await SetUpAsync(services, id, time);
        time.Advance(TimeSpan.FromMinutes(1));
        await SetUpAsync(services, id, time);
        Assert.Equal(["closed +1", "closed +1", "closed +2"], await RowsAsync("merchant_invitation", "created_at, invitation_id", "closed_at", id));
        Assert.Equal(["wiped +2", "kept"], await SignInsAsync(id));

        time.Advance(TimeSpan.FromMinutes(1));
        await access.InviteAsync(id, "asha", Why, None);
        Assert.Equal(["wiped +2", "kept"], await SignInsAsync(id)); // until the link is used
        await services.GetRequiredService<MerchantRegistry>().RemoveSignInAsync(id, "asha", "Left the company.", None);

        Assert.Equal(["closed +1", "closed +1", "closed +2", "closed +3"], await RowsAsync("merchant_invitation", "created_at, invitation_id", "closed_at", id));
        Assert.Equal(["wiped +2", "wiped +3"], await SignInsAsync(id));
        var merchant = await StoredAsync(services, id);
        Assert.Equal((null, null), (merchant.SignIn, merchant.Invitation));
        Assert.Null(await services.GetRequiredService<IMerchantStore>().FindSignInAsync(id, None));

        async Task<List<string>> SignInsAsync(string clientId)
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(None);
            await using var command = new NpgsqlCommand(
                "SELECT ended_at, password_hash IS NULL AND authenticator_key IS NULL FROM gateway.merchant_sign_in WHERE client_id = @client ORDER BY set_at", connection);
            command.Parameters.AddWithValue("client", clientId);
            await using var reader = await command.ExecuteReaderAsync(None);
            var rows = new List<string>();
            while (await reader.ReadAsync(None))
            {
                rows.Add((reader.IsDBNull(0), reader.GetBoolean(1)) switch
                {
                    (true, false) => "kept",
                    (false, true) => $"wiped +{(reader.GetFieldValue<DateTimeOffset>(0) - Start).TotalMinutes:0}",
                    _ => "neither one nor the other",
                });
            }

            return rows;
        }
    }

    [Fact]
    public async Task ChangingAnythingElse_KeepsTheInvitationAndTheSignIn()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = Instance(time);
        var id = await OpenMerchantAsync(services);
        await SetUpAsync(services, id, time);
        await services.GetRequiredService<MerchantAccessService>().InviteAsync(id, "asha", Why, None);
        var before = await StoredAsync(services, id);

        await services.GetRequiredService<BusinessVerification>().SendAsync(id, SandboxBusinesses.Clean, None);
        await services.GetRequiredService<MerchantRegistry>().ActivateAsync(id, "asha", Why, None);

        var after = await StoredAsync(services, id);
        Assert.Equal((MerchantStatus.Active, before.SignIn, before.Invitation), (after.Status, after.SignIn, after.Invitation));
    }

    [Fact]
    public async Task OneLink_UsedByTwoPeopleAtTheSameMoment_SetsOneSignIn()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = Instance(time);
        await using var second = Instance(time);
        var id = await OpenMerchantAsync(first);
        var (_, link) = await first.GetRequiredService<MerchantAccessService>().InviteAsync(id, "asha", Why, None);

        var outcomes = await Task.WhenAll(new[] { first, second }.Select(instance => Task.Run(async () =>
        {
            var access = instance.GetRequiredService<MerchantAccessService>();
            var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
            try
            {
                return (await access.AcceptInvitationAsync(TokenIn(link), Password, key, CodeFor(key, time), None)).Token;
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        })));

        Assert.Single(outcomes, "INVITATION_NOT_VALID");
        var token = Assert.Single(outcomes, outcome => outcome != "INVITATION_NOT_VALID");
        Assert.NotNull(await second.GetRequiredService<MerchantAccessService>().AuthenticateAsync(token, None));
        Assert.Single((await StoredAsync(first, id)).History, action => action.Kind == MerchantActionKind.SignInSet);
    }

    [Fact]
    public async Task WhatCannotBeAnId_FailsToSignInLikeAnyOther()
    {
        await using var services = Instance(new ManualTimeProvider(Start));

        // PostgreSQL refuses a text with a zero byte in it, so anyone could cause a server error if this were looked up.
        Assert.Null(await services.GetRequiredService<MerchantAccessService>().SignInAsync("acme\0books", Password, "123456", None));
    }

    [Fact]
    public async Task WrongPasswords_AreAllCounted_UntilTheNextSignIn()
    {
        await using var first = Instance(TimeProvider.System);
        await using var second = Instance(TimeProvider.System);
        var id = await OpenMerchantAsync(first);
        var (storeA, storeB) = (first.GetRequiredService<IMerchantAccessStore>(), second.GetRequiredService<IMerchantAccessStore>());
        Assert.Equal(new AccessHistory(null, 0, 0), await storeA.ReadHistoryAsync(id, None));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(guess => Task.Run(() => (guess % 2 == 0 ? storeA : storeB).CountWrongPasswordAsync(id, None))));

        Assert.Equal(new AccessGuard(0, null, 0, 20), await storeA.GetGuardAsync(id, None));
        Assert.Equal(new AccessHistory(null, 0, 20), await storeB.ReadHistoryAsync(id, None));
        Assert.Empty(await storeA.ListEventsAsync(id, 10, None));

        Assert.True(await storeA.OpenSessionAsync(Session(id, Start), Totp.StepAt(Start), None));
        Assert.Equal(new AccessHistory(Start, 0, 0), await storeA.ReadHistoryAsync(id, None));
    }

    [Fact]
    public async Task TheHistory_CountsWhatFailedSinceTheLastSignIn_HoweverMuchItIs()
    {
        await using var services = Instance(TimeProvider.System);
        var id = await OpenMerchantAsync(services);
        var store = services.GetRequiredService<IMerchantAccessStore>();
        await store.RecordFailureAsync(id, Start, 1000, Start.AddMinutes(15), None);
        Assert.True(await store.OpenSessionAsync(Session(id, Start), 1, None));
        for (var failure = 0; failure < 12; failure++)
        {
            await store.RecordFailureAsync(id, Start.AddMinutes(1), 1000, Start.AddMinutes(16), None);
        }

        await store.RecordBlockedAsync(id, Start.AddMinutes(2), None);

        Assert.Equal(new AccessHistory(Start, 13, 0), await store.ReadHistoryAsync(id, None));

        // The next sign-in starts both counts again, and is the last one from then on.
        Assert.Equal(12, (await store.GetGuardAsync(id, None)).FailedAttempts);
        Assert.True(await store.OpenSessionAsync(Session(id, Start.AddMinutes(3)), 2, None));
        Assert.Equal(new AccessGuard(0, null, 2, 0), await store.GetGuardAsync(id, None));
        Assert.Equal(new AccessHistory(Start.AddMinutes(3), 0, 0), await store.ReadHistoryAsync(id, None));
    }

    [Fact]
    public async Task WithALimitOfOne_TheVeryFirstFailurePausesSignIn()
    {
        await using var services = Instance(TimeProvider.System);
        var id = await OpenMerchantAsync(services);
        var store = services.GetRequiredService<IMerchantAccessStore>();

        Assert.True(await store.RecordFailureAsync(id, Start, 1, Start.AddMinutes(15), None));

        Assert.Equal(new AccessGuard(0, Start.AddMinutes(15), 0, 0), await store.GetGuardAsync(id, None));
    }

    [Fact]
    public async Task StartingAfresh_ForgetsThePauseTheFailuresAndTheUsedCodes_AndNothingElse()
    {
        await using var services = Instance(TimeProvider.System);
        var id = await OpenMerchantAsync(services);
        var other = await OpenMerchantAsync(services);
        var store = services.GetRequiredService<IMerchantAccessStore>();
        foreach (var client in new[] { id, other })
        {
            Assert.True(await store.OpenSessionAsync(Session(client, Start), 7, None));
            await store.CountWrongPasswordAsync(client, None);
            await store.RecordFailureAsync(client, Start, 1, Start.AddMinutes(15), None);
            await store.RecordFailureAsync(client, Start, 1000, Start.AddMinutes(15), None); // one that counts towards the next pause
        }

        await store.StartAfreshAsync(id, None);

        Assert.Equal(new AccessGuard(0, null, 0, 1), await store.GetGuardAsync(id, None));
        Assert.Equal(new AccessGuard(1, Start.AddMinutes(15), 7, 1), await store.GetGuardAsync(other, None));
        Assert.Equal(new AccessHistory(Start, 2, 1), await store.ReadHistoryAsync(id, None));
        Assert.True(await store.OpenSessionAsync(Session(id, Start), 7, None)); // the same half minute, with another key
    }

    [Fact]
    public async Task WithANewKey_TheKeptSecretsAreEncryptedAgain_AndNobodyIsSignedOut()
    {
        var time = new ManualTimeProvider(Start);
        string id, token;
        await using (var before = Instance(time))
        {
            id = await OpenMerchantAsync(before);
            token = await SetUpAsync(before, id, time);
        }

        await using (var changing = Instance(time, SecondKey, FirstKey))
        {
            var listed = Assert.Single(await ListedAsync(changing), secret => secret.Purpose == MerchantSecrets.Authenticator(id));
            var (renewed, _) = await changing.GetRequiredService<SecretRenewal>().RunAsync(None);
            Assert.True(renewed >= 1);
            Assert.False(await changing.GetRequiredService<IMerchantStore>().ReplaceSecretAsync(listed, listed.Text, None)); // it holds other text now
            Assert.Equal(0, (await changing.GetRequiredService<SecretRenewal>().RunAsync(None)).Renewed);
        }

        await using var after = Instance(time, SecondKey);
        Assert.NotNull(await after.GetRequiredService<MerchantAccessService>().AuthenticateAsync(token, None));
        await using var withTheOldKeyOnly = Instance(time);
        Assert.Null(await withTheOldKeyOnly.GetRequiredService<MerchantAccessService>().AuthenticateAsync(token, None));

        static Task<IReadOnlyList<KeptSecret>> ListedAsync(ServiceProvider services) => services.GetRequiredService<IMerchantStore>().ListSecretsAsync(None);
    }

    private static string SomeKey(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    private static string TokenIn(Uri link) => link.Fragment["#invitation=".Length..];

    private static string CodeFor(string key, TimeProvider time) => Totp.Code(Base32.TryDecode(key), Totp.StepAt(time.GetUtcNow()));

    private static AccessSession Session(string client, DateTimeOffset at) =>
        new(Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), client, RandomNumberGenerator.GetBytes(32), at, at, at.AddHours(12), EndedAt: null);

    private static async Task<string> OpenMerchantAsync(ServiceProvider services)
    {
        var id = $"pg-access-{Guid.NewGuid():N}";
        await services.GetRequiredService<MerchantRegistry>().OpenAsync(id, "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        return id;
    }

    /// <summary>Gives the merchant a new sign-in and returns the token of the session it opened.</summary>
    private static async Task<string> SetUpAsync(ServiceProvider services, string id, TimeProvider time)
    {
        var access = services.GetRequiredService<MerchantAccessService>();
        var (_, link) = await access.InviteAsync(id, "asha", Why, None);
        var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        return (await access.AcceptInvitationAsync(TokenIn(link), Password, key, CodeFor(key, time), None)).Token;
    }

    private static async Task<Merchant> StoredAsync(ServiceProvider services, string id) =>
        (await services.GetRequiredService<IMerchantStore>().FindAsync(id, None))!;

    /// <summary>For each row of the merchant's: whether it was closed, and how many minutes after the start.</summary>
    private async Task<List<string>> RowsAsync(string table, string order, string closed, string clientId)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var command = new NpgsqlCommand($"SELECT {closed} FROM gateway.{table} WHERE client_id = @client ORDER BY {closed} NULLS LAST, {order}", connection);
        command.Parameters.AddWithValue("client", clientId);
        await using var reader = await command.ExecuteReaderAsync(None);
        var rows = new List<string>();
        while (await reader.ReadAsync(None))
        {
            rows.Add(reader.IsDBNull(0) ? "open" : $"closed +{(reader.GetFieldValue<DateTimeOffset>(0) - Start).TotalMinutes:0}");
        }

        return rows;
    }

    private ServiceProvider Instance(TimeProvider time, string? key = null, string? previousKey = null) =>
        fixture.BuildServices(time, settings: new Dictionary<string, string?>
        {
            ["Gateway:Secrets:Key"] = key ?? FirstKey,
            ["Gateway:Secrets:PreviousKeys:0"] = previousKey,
        });
}
