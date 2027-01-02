using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>Where a merchant's notifications go and its customers return to, in a real PostgreSQL.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantSettingsTests(PostgresFixture fixture)
{
    private const string Why = "Agreement signed on 20 December.";
    private const string Hooks = "https://shop.example.com/hooks?token=x";
    private const string Thanks = "https://shop.example.com/thanks";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 30, 0, 123, 456, TimeSpan.Zero);

    // Made at run time, so no key-like text sits in the repository.
    private static readonly string FirstKey = SomeKey(1);
    private static readonly string SecondKey = SomeKey(101);

    [Fact]
    public async Task WhatAMerchantSetsOnOneInstance_IsUsedByAnother()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = Instance(time);
        await using var second = Instance(time);
        var id = await OpenMerchantAsync(first);
        Assert.Null(await TargetAsync(second, id));
        Assert.Null(await ReturnUrlAsync(second, id));

        time.Advance(TimeSpan.FromMinutes(1));
        var (set, secret) = await Settings(first).SetWebhookAsync(id, Hooks, None);
        await Settings(first).SetReturnUrlAsync(id, Thanks, None);

        Assert.Equal(new MerchantWebhookTarget(new Uri(Hooks), secret!, OnTheInternetOnly: true), await TargetAsync(second, id));
        Assert.Equal(new Uri(Thanks), await ReturnUrlAsync(second, id));
        var stored = await StoredAsync(second, id);
        Assert.Equal(set.Webhook, stored.Webhook);
        Assert.Equal((Start.AddMinutes(1), Start.AddMinutes(1)), (stored.Webhook!.SetAt, stored.Webhook.SecretSetAt));
        Assert.Equal(
            [
                new(2, MerchantActionKind.WebhookSet, id, null, "https://shop.example.com", Start.AddMinutes(1)),
                new MerchantAction(3, MerchantActionKind.ReturnUrlSet, id, null, Thanks, Start.AddMinutes(1)),
            ],
            stored.History.Skip(1));

        time.Advance(TimeSpan.FromMinutes(1));
        await Settings(second).SetWebhookAsync(id, "https://new.example.com/hooks", None);
        await Settings(second).RemoveReturnUrlAsync(id, None);

        Assert.Equal(new MerchantWebhookTarget(new Uri("https://new.example.com/hooks"), secret!, OnTheInternetOnly: true), await TargetAsync(first, id));
        Assert.Null(await ReturnUrlAsync(first, id));
        stored = await StoredAsync(first, id);
        Assert.Equal((Start.AddMinutes(2), Start.AddMinutes(1)), (stored.Webhook!.SetAt, stored.Webhook.SecretSetAt));
        Assert.Equal([MerchantActionKind.WebhookSet, MerchantActionKind.ReturnUrlRemoved], stored.History.Skip(3).Select(action => action.Kind));
    }

    [Fact]
    public async Task WhatIsReplacedOrTakenAway_IsKeptWithoutItsUrlAndItsSecret()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = Instance(time);
        var id = await OpenMerchantAsync(services);
        var secrets = new List<string?> { (await Settings(services).SetWebhookAsync(id, Hooks, None)).Secret };
        time.Advance(TimeSpan.FromMinutes(1));
        secrets.Add((await Settings(services).SetWebhookAsync(id, "https://new.example.com/hooks", None)).Secret);
        time.Advance(TimeSpan.FromMinutes(1));
        secrets.Add((await Settings(services).ReplaceWebhookSecretAsync(id, None)).Secret);
        Assert.Equal((true, false, true), (secrets[0] is not null, secrets[1] is not null, secrets[2] is not null && secrets[2] != secrets[0]));
        Assert.Equal(secrets[2], (await TargetAsync(services, id))!.Secret);
        Assert.Equal(["wiped +1", "wiped +2", "kept"], await RowsAsync(id));

        time.Advance(TimeSpan.FromMinutes(1));
        await Registry(services).RemoveWebhookByReviewerAsync(id, "asha", "Not the merchant's site.", None);

        Assert.Equal(["wiped +1", "wiped +2", "wiped +3"], await RowsAsync(id));
        Assert.Null((await StoredAsync(services, id)).Webhook);
        Assert.Null(await TargetAsync(services, id));
        Assert.DoesNotContain(await SecretsAsync(services), secret => secret.Purpose == MerchantSecrets.Webhook(id));
    }

    [Fact]
    public async Task ChangingAnythingElse_KeepsTheWebhookAndTheReturnUrl()
    {
        await using var services = Instance(new ManualTimeProvider(Start));
        var id = await OpenMerchantAsync(services);
        await Settings(services).SetWebhookAsync(id, Hooks, None);
        await Settings(services).SetReturnUrlAsync(id, Thanks, None);
        var before = await StoredAsync(services, id);

        await services.GetRequiredService<BusinessVerification>().SendAsync(id, SandboxBusinesses.Clean, None);
        await Registry(services).ActivateAsync(id, "asha", Why, None);
        await Registry(services).CreateKeyAsync(id, null, None);

        var after = await StoredAsync(services, id);
        Assert.Equal((MerchantStatus.Active, before.Webhook, Thanks), (after.Status, after.Webhook, after.Details.ReturnUrl));
        Assert.Equal(["kept"], await RowsAsync(id));
    }

    [Fact]
    public async Task WithANewKey_TheSecretIsEncryptedAgain_AndNotificationsStaySignedWithIt()
    {
        var time = new ManualTimeProvider(Start);
        string id;
        string? secret;
        await using (var before = Instance(time))
        {
            id = await OpenMerchantAsync(before);
            secret = (await Settings(before).SetWebhookAsync(id, Hooks, None)).Secret;
        }

        await using (var changing = Instance(time, SecondKey, FirstKey))
        {
            var listed = Assert.Single(await SecretsAsync(changing), kept => kept.Purpose == MerchantSecrets.Webhook(id));
            Assert.Equal((await StoredAsync(changing, id)).Webhook!.WebhookId, listed.RecordId);
            Assert.True((await changing.GetRequiredService<SecretRenewal>().RunAsync(None)).Renewed >= 1);
            Assert.False(await changing.GetRequiredService<IMerchantStore>().ReplaceSecretAsync(listed, listed.Text, None)); // it holds other text now
            Assert.Equal(secret, (await TargetAsync(changing, id))!.Secret);
        }

        await using var after = Instance(time, SecondKey);
        Assert.Equal(secret, (await TargetAsync(after, id))!.Secret);
        Assert.Equal(2, (await StoredAsync(after, id)).Version); // nothing about the merchant changed
        await using var withTheOldKeyOnly = Instance(time);
        await Assert.ThrowsAsync<SecretUnreadableException>(() => TargetAsync(withTheOldKeyOnly, id));
    }

    [Fact]
    public async Task ChangesFromTwoInstancesAtOnce_LeaveOneWebhook_AndAllOfItsHistory()
    {
        var time = new ManualTimeProvider(Start);
        await using var one = Instance(time);
        await using var two = Instance(time);
        var id = await OpenMerchantAsync(one);

        var made = await Task.WhenAll(Enumerable.Range(0, 6).Select(number => Task.Run(
            async () => (await Settings(number % 2 == 0 ? one : two).SetWebhookAsync(id, $"https://shop.example.com/{number}", None)).Secret)));

        var secret = Assert.Single(made, made => made is not null); // the first one's; the others kept it
        Assert.Equal(secret, (await TargetAsync(two, id))!.Secret);
        Assert.Equal((7, 7), ((await StoredAsync(one, id)).History.Count, (await StoredAsync(one, id)).Version));
        Assert.Equal((5, 1), ((await RowsAsync(id)).Count(row => row == "wiped +0"), (await RowsAsync(id)).Count(row => row == "kept")));
    }

    private static string SomeKey(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    private static MerchantRegistry Registry(ServiceProvider services) => services.GetRequiredService<MerchantRegistry>();

    private static MerchantOwnSettings Settings(ServiceProvider services) => services.GetRequiredService<MerchantOwnSettings>();

    private static Task<IReadOnlyList<KeptSecret>> SecretsAsync(ServiceProvider services) => services.GetRequiredService<IMerchantStore>().ListSecretsAsync(None);

    private static Task<MerchantWebhookTarget?> TargetAsync(ServiceProvider services, string id) =>
        services.GetRequiredService<IMerchantWebhookTargets>().FindAsync(id, None);

    private static async Task<Uri?> ReturnUrlAsync(ServiceProvider services, string id) =>
        (await services.GetRequiredService<MerchantDirectory>().FindAsync(id, None))!.CheckoutReturnUrl;

    private static async Task<Merchant> StoredAsync(ServiceProvider services, string id) =>
        (await services.GetRequiredService<IMerchantStore>().FindAsync(id, None))!;

    private static async Task<string> OpenMerchantAsync(ServiceProvider services)
    {
        var id = $"pg-settings-{Guid.NewGuid():N}";
        await Registry(services).OpenAsync(id, "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        return id;
    }

    /// <summary>What is left of each webhook the merchant ever had, and how many minutes after the start it ended.</summary>
    private async Task<List<string>> RowsAsync(string clientId)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var command = new NpgsqlCommand(
            "SELECT ended_at, url IS NULL, secret IS NULL FROM gateway.merchant_webhook WHERE client_id = @client ORDER BY ended_at NULLS LAST", connection);
        command.Parameters.AddWithValue("client", clientId);
        await using var reader = await command.ExecuteReaderAsync(None);
        var rows = new List<string>();
        while (await reader.ReadAsync(None))
        {
            rows.Add((reader.IsDBNull(0), reader.GetBoolean(1), reader.GetBoolean(2)) switch
            {
                (true, false, false) => "kept",
                (false, true, true) => $"wiped +{(reader.GetFieldValue<DateTimeOffset>(0) - Start).TotalMinutes:0}",
                _ => "neither one nor the other",
            });
        }

        return rows;
    }

    private ServiceProvider Instance(TimeProvider time, string? key = null, string? previousKey = null) =>
        fixture.BuildServices(
            time,
            settings: new Dictionary<string, string?>
            {
                ["Gateway:Secrets:Key"] = key ?? FirstKey,
                ["Gateway:Secrets:PreviousKeys:0"] = previousKey,
            },
            configure: services => services.AddSingleton<IConfiguredMerchants, NobodyInTheSettings>());

    private sealed class NobodyInTheSettings : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All => [];

        public MerchantProfile? Find(string clientId) => null;

        public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
    }
}
