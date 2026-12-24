using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>The merchants the gateway keeps, in a real PostgreSQL.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantTests(PostgresFixture fixture)
{
    private const string Why = "Agreement signed on 20 December.";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 30, 0, 123, 456, TimeSpan.Zero);

    [Fact]
    public async Task AMerchant_IsKeptWithEverythingAboutIt()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        var registry = first.GetRequiredService<MerchantRegistry>();
        var id = NewId();
        var fees = new MerchantFeeTerms(150, 2m, 5.50m);
        var schedule = new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(12, 30), 1);
        await registry.OpenAsync(id, "आचार्य Books", fees, schedule, "asha", Why, None);
        time.Advance(TimeSpan.FromMinutes(1));
        await first.GetRequiredService<BusinessVerification>().SendAsync(id, SandboxBusinesses.Clean, None);
        await registry.ActivateAsync(id, "asha", "Checked.", None);
        await registry.SetTierAsync(id, MerchantTier.Verified, "ravi", "Full checks.", None);
        var (site, _) = await registry.CreateKeyAsync(id, "Website", None);
        var (app, _) = await registry.CreateKeyAsync(id, null, None);
        time.Advance(TimeSpan.FromMinutes(1));
        await registry.RevokeKeyByReviewerAsync(id, site.KeyId, "asha", "Seen in a public place.", None);
        await registry.SuspendAsync(id, "asha", "Complaints.", None);

        // Another instance shares nothing with the first except the database.
        await using var second = fixture.BuildServices(time);
        var merchant = await second.GetRequiredService<MerchantRegistry>().GetAsync(id, None);

        Assert.Equal(new MerchantDetails(id, "आचार्य Books", MerchantStatus.Suspended, MerchantTier.Verified, fees, schedule, Start), merchant.Details);
        Assert.Equal("5.50", merchant.Details.Fees.MinimumFee!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)); // as it was written
        Assert.Equal(8, merchant.Version);
        Assert.Equal([site with { RevokedAt = Start.AddMinutes(2), RevokedBy = "asha" }, app], merchant.Keys);
        Assert.Equal(
            [
                new(1, MerchantActionKind.Opened, "asha", Why, "आचार्य Books. Fees: 1.50%, fixed fee ₹2.00, minimum fee ₹5.50. Payouts: daily, cut-off 12:30 UTC, 1 day after the cut-off.", Start),
                new(2, MerchantActionKind.BusinessSent, id, null, "XXXX0001, registered as आचार्य Books: nothing to look at, so it is verified", Start.AddMinutes(1)),
                new(3, MerchantActionKind.Activated, "asha", "Checked.", null, Start.AddMinutes(1)),
                new(4, MerchantActionKind.TierChanged, "ravi", "Full checks.", "Verified", Start.AddMinutes(1)),
                new(5, MerchantActionKind.KeyCreated, id, null, $"Key ending {site.Hint} (Website)", Start.AddMinutes(1)),
                new(6, MerchantActionKind.KeyCreated, id, null, $"Key ending {app.Hint}", Start.AddMinutes(1)),
                new(7, MerchantActionKind.KeyRevoked, "asha", "Seen in a public place.", $"Key ending {site.Hint} (Website)", Start.AddMinutes(2)),
                new MerchantAction(8, MerchantActionKind.Suspended, "asha", "Complaints.", null, Start.AddMinutes(2)),
            ],
            merchant.History);
    }

    [Fact]
    public async Task EveryPartOfTheNameAndTheTerms_IsSavedWhenItChanges_AndTermsCanBeTakenAwayAgain()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var registry = services.GetRequiredService<MerchantRegistry>();
        var id = NewId();
        await registry.OpenAsync(id, "Plain", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        Assert.Equal(("Plain", MerchantFeeTerms.None, MerchantScheduleTerms.None), await SetUpAsync());

        await registry.RenameAsync(id, "Plain and Simple", "asha", Why, None);
        foreach (var (fees, schedule) in new[]
        {
            (new MerchantFeeTerms(FixedFee: 0m), new MerchantScheduleTerms(CutOff: TimeOnly.MinValue)),
            (new MerchantFeeTerms(75, 1m, 2m), new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(9, 0), 2)),
            (new MerchantFeeTerms(80, 3m, 4m), new MerchantScheduleTerms(SettlementMode.Immediate, new TimeOnly(9, 30), 3)),
            (MerchantFeeTerms.None, MerchantScheduleTerms.None),
        })
        {
            await registry.SetTermsAsync(id, fees, schedule, "asha", Why, None);
            Assert.Equal(("Plain and Simple", fees, schedule), await SetUpAsync());
        }

        async Task<(string, MerchantFeeTerms, MerchantScheduleTerms)> SetUpAsync()
        {
            var details = (await registry.GetAsync(id, None)).Details;
            return (details.Name, details.Fees, details.Schedule);
        }
    }

    [Fact]
    public async Task AnIdThatIsOrWasSomeones_IsNotGivenOut_WhateverItsCapitals()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var store = services.GetRequiredService<IMerchantStore>();
        var kept = NewId();
        Assert.True(await store.AddAsync(Open(kept), None));
        var old = NewId(); // once in the settings, written with capitals there
        await InitializeAsync(services, new ApiClientRecord(old.ToUpperInvariant(), HashOf(old), ApiClientRole.Merchant));

        var second = Open(kept, "Another");
        Assert.False(await store.AddAsync(second, None));
        Assert.Equal(0, second.Version);
        Assert.False(await store.AddAsync(Open(old), None));

        Assert.Equal("Acme", (await store.FindAsync(kept, None))!.Details.Name);
        Assert.Null(await store.FindAsync(old, None));
    }

    [Fact]
    public async Task TwoOpenings_OfOneId_AtTheSameMoment_KeepOne()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var store = services.GetRequiredService<IMerchantStore>();
        var id = NewId();

        var kept = await Task.WhenAll(Enumerable.Range(0, 8).Select(number => Task.Run(() => store.AddAsync(Open(id, $"Number {number}"), None))));

        Assert.Single(kept, added => added);
        Assert.Single((await store.FindAsync(id, None))!.History);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIdSomeoneElseIsJustBeingGiven_IsWaitedFor_WhateverItsCapitals(bool given)
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = NewId();
        await using var other = await GivingOutAsync(id.ToUpperInvariant(), inTheSettings: true);

        var opening = services.GetRequiredService<IMerchantStore>().AddAsync(Open(id), None);
        await UntilItWaitsOrEndsAsync(opening);
        await (given ? other.Transaction.CommitAsync(None) : other.Transaction.RollbackAsync(None));

        Assert.Equal(!given, await opening);
    }

    [Fact]
    public async Task StartingUp_WaitsForAMerchantJustBeingOpened_AndRefusesSettingsWithItsId()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = NewId();
        await using var opening = await GivingOutAsync(id, inTheSettings: false);

        var starting = InitializeAsync(services, new ApiClientRecord(id.ToUpperInvariant(), HashOf(id), ApiClientRole.Merchant));
        await UntilItWaitsOrEndsAsync(starting);
        await opening.Transaction.CommitAsync(None);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => starting);
        Assert.Contains("already keeps a merchant", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStaleCopy_CannotOverwriteANewerChange()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var store = services.GetRequiredService<IMerchantStore>();
        var id = NewId();
        var first = Open(id);
        await store.AddAsync(first, None); // which can be changed and saved without reading it back
        var second = (await store.FindAsync(id, None))!;
        first.SetTerms(new MerchantFeeTerms(80), MerchantScheduleTerms.None, "asha", Why, Start);
        second.Rename("Another", "asha", Why, Start);

        await store.SaveAsync(first, None);
        await Assert.ThrowsAsync<MerchantConcurrencyException>(() => store.SaveAsync(second, None));
        await Assert.ThrowsAsync<MerchantConcurrencyException>(() => store.SaveAsync(Open(NewId()), None)); // never kept

        var stored = (await store.FindAsync(id, None))!;
        Assert.Equal(("Acme", new MerchantFeeTerms(80), 2, 2), (stored.Details.Name, stored.Details.Fees, stored.Version, stored.History.Count));
        Assert.Equal((2, 1), (first.Version, second.Version));
    }

    [Fact]
    public async Task ChangesFromTwoInstancesAtOnce_AreAllKept()
    {
        await using var one = fixture.BuildServices(new ManualTimeProvider(Start));
        await using var two = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = NewId();
        await one.GetRequiredService<MerchantRegistry>().OpenAsync(id, "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);

        var made = await Task.WhenAll(Enumerable.Range(0, 7).Select(number => Task.Run(async () =>
        {
            try
            {
                return (await (number % 2 == 0 ? one : two).GetRequiredService<MerchantRegistry>().CreateKeyAsync(id, $"Key {number}", None)).Key;
            }
            catch (GatewayRuleException refusal) when (refusal.Code == "TOO_MANY_API_KEYS")
            {
                return null;
            }
        })));

        var merchant = await two.GetRequiredService<MerchantRegistry>().GetAsync(id, None);
        Assert.Equal(Merchant.MaxActiveKeys, made.Count(key => key is not null)); // seven at once cannot slip past the limit of five
        Assert.Equal(made.OfType<MerchantApiKey>().Select(key => key.KeyId).Order(), merchant.Keys.Select(key => key.KeyId).Order());
        Assert.Equal((6, 6), (merchant.Version, merchant.History.Count));
    }

    [Fact]
    public async Task AKey_SignsItsMerchantInOnEveryInstance_UntilItIsRevoked()
    {
        var time = new ManualTimeProvider(Start);
        await using var one = fixture.BuildServices(time);
        await using var two = fixture.BuildServices(time);
        var registry = one.GetRequiredService<MerchantRegistry>();
        var signIn = two.GetRequiredService<MerchantKeySignIn>();
        var id = NewId();
        await registry.OpenAsync(id, "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        var (key, secret) = await registry.CreateKeyAsync(id, null, None);
        var held = (await one.GetRequiredService<IMerchantStore>().FindAsync(id, None))!;

        Assert.Equal(id, await signIn.FindMerchantAsync(secret, None));
        Assert.Null(await signIn.FindMerchantAsync(MerchantApiKeys.New(), None));
        Assert.Equal(Start, await LastUseAsync());
        time.Advance(TimeSpan.FromSeconds(59));
        await signIn.FindMerchantAsync(secret, None);
        Assert.Equal(Start, await LastUseAsync());
        time.Advance(TimeSpan.FromSeconds(1));
        await signIn.FindMerchantAsync(secret, None);
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());

        var store = one.GetRequiredService<IMerchantStore>();
        held.Rename("Another", "asha", Why, time.GetUtcNow()); // read before the key was used, saved after: using a key is not a change to the merchant
        await store.SaveAsync(held, None);
        await store.RecordKeyUseAsync(key.KeyId, Start, None); // an instance whose note arrives late
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());

        await registry.RevokeKeyAsync(id, key.KeyId, None);
        Assert.Null(await signIn.FindMerchantAsync(secret, None));
        await store.RecordKeyUseAsync(key.KeyId, Start.AddHours(1), None);
        Assert.Equal(Start.AddMinutes(1), await LastUseAsync());

        async Task<DateTimeOffset?> LastUseAsync()
        {
            var owner = (await two.GetRequiredService<IMerchantStore>().FindKeyAsync(MerchantApiKeys.Hash(secret), None))!;
            Assert.Equal(id, owner.ClientId);
            return owner.Key.LastUsedAt;
        }
    }

    [Fact]
    public async Task MerchantsAreListedNewestFirst_AndDetailsLeaveOutTheOnesNotKept()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var store = services.GetRequiredService<IMerchantStore>();
        string[] ids = [NewId(), NewId(), NewId()];
        var twins = NewId(); // two opened at one moment, the later ID first
        string[] together = [twins + "-b", twins + "-a"];
        await store.AddAsync(Open(ids[0], at: Start.AddHours(1)), None);
        await store.AddAsync(Open(ids[1], at: Start.AddHours(3)), None);
        await store.AddAsync(Open(ids[2], at: Start.AddHours(2)), None);
        await store.AddAsync(Open(together[0], at: Start.AddHours(4)), None);
        await store.AddAsync(Open(together[1], at: Start.AddHours(4)), None);

        var listed = (await store.ListAsync(None))
            .Select(merchant => merchant.Details)
            .Where(merchant => ids.Concat(together).Contains(merchant.ClientId)).ToList(); // every test shares one database

        Assert.Equal([together[1], together[0], ids[1], ids[2], ids[0]], listed.Select(merchant => merchant.ClientId));
        Assert.Equal((await store.FindAsync(ids[1], None))!.Details, listed[2]);
        var found = await store.FindDetailsAsync([ids[2], "nobody-at-all", ids[0]], None);
        Assert.Equal(new[] { ids[0], ids[2] }.Order(StringComparer.Ordinal), found.Select(merchant => merchant.ClientId));
        Assert.Empty(await store.FindDetailsAsync([], None));
        Assert.Null(await store.FindAsync("nobody-at-all", None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsThatNameAMerchantTheGatewayKeeps_StopItFromStarting_AndChangeNothing(bool inOtherCapitals)
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var id = NewId();
        var other = NewId();
        await services.GetRequiredService<IMerchantStore>().AddAsync(Open(id), None);
        var named = inOtherCapitals ? id.ToUpperInvariant() : id;

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => InitializeAsync(
            services, new ApiClientRecord(other, HashOf(other), ApiClientRole.Merchant), new ApiClientRecord(named, HashOf(id), ApiClientRole.Merchant)));

        Assert.Contains($"'{named}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Gateway:ApiKeys", refusal.Message, StringComparison.Ordinal);
        Assert.Equal((0L, 1L), (await CountAsync(services, other, "SETTINGS"), await CountAsync(services, id, "GATEWAY")));
        Assert.Equal(0L, await CountAsync(services, named, "SETTINGS"));

        // Without the clash it starts, and starts again with another key.
        await InitializeAsync(services, new ApiClientRecord(other, HashOf(other), ApiClientRole.Merchant));
        await InitializeAsync(services, new ApiClientRecord(other, HashOf(other + "2"), ApiClientRole.Merchant));
        Assert.Equal(1L, await CountAsync(services, other, "SETTINGS"));
    }

    /// <summary>Someone else gives out this ID and has not finished.</summary>
    private async Task<UnfinishedWrite> GivingOutAsync(string id, bool inTheSettings)
    {
        var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        var transaction = await connection.BeginTransactionAsync(None);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role, source) VALUES (@id, @id, @hash, 'MERCHANT', @source)",
            connection,
            transaction);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("hash", inTheSettings ? HashOf(id) : DBNull.Value);
        insert.Parameters.AddWithValue("source", inTheSettings ? "SETTINGS" : "GATEWAY");
        await insert.ExecuteNonQueryAsync(None);
        return new UnfinishedWrite(connection, transaction);
    }

    /// <summary>Returns when the work waits for its turn to give out an ID, or when it ended without waiting for one.</summary>
    private async Task UntilItWaitsOrEndsAsync(Task work)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var waiting = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE relation = 'gateway.api_client'::regclass AND NOT granted)", connection);
        for (var look = 0; !work.IsCompleted && !(bool)(await waiting.ExecuteScalarAsync(None))!; look++)
        {
            Assert.True(look < 500, "It neither ended nor waited for its turn.");
            await Task.Delay(20, None);
        }
    }

    private sealed record UnfinishedWrite(NpgsqlConnection Connection, NpgsqlTransaction Transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static Task InitializeAsync(ServiceProvider services, params ApiClientRecord[] clients) =>
        services.GetRequiredService<IStorageInitializer>().InitializeAsync(services.GetRequiredService<AssetCatalog>().Assets, clients, None);

    private static async Task<long> CountAsync(ServiceProvider services, string clientId, string source)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM gateway.api_client WHERE client_id = @client AND source = @source", connection);
        command.Parameters.AddWithValue("client", clientId);
        command.Parameters.AddWithValue("source", source);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static Merchant Open(string id, string name = "Acme", DateTimeOffset? at = null) =>
        Merchant.Open(id, name, MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, at ?? Start);

    private static string NewId() => $"kept-{Guid.NewGuid():N}";

    private static string HashOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
