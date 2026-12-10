using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Persistence.Postgres;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace FiatCryptoGateway.Persistence.Tests;

public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// One real PostgreSQL 17.6 server (in Docker) for the whole test run, migrated with the same embedded
/// migrations the API applies. Each test builds its own "API instance" (service provider) against it.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string ClientId = "client-a";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.6").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await using var services = BuildServices(TimeProvider.System);
        var keyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("test-only-key")));
        await services.GetRequiredService<IStorageInitializer>().InitializeAsync(
            services.GetRequiredService<AssetCatalog>().Assets,
            [new ApiClientRecord(ClientId, keyHash, ApiClientRole.Merchant)],
            CancellationToken.None);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>
    /// A separate gateway instance: its own connection pool and its own sandbox providers. Most tests pay by the simulated
    /// partner's webhook, so that is the default; processor tests ask for <c>Processor</c>. Without <paramref name="time"/>
    /// the instance has the clock the gateway registers for itself.
    /// </summary>
    public ServiceProvider BuildServices(
        TimeProvider? time, string fiatProvider = "SandboxPartner", IDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        // New settlement wallets are usable at once here; the cooling-off period has its own tests. Every test shares one
        // database and the sandbox accepts only a few test cards and UPI addresses, so the limit on tries with one card or
        // address (counted across all merchants) is lifted here; the risk tests set their own.
        var values = new Dictionary<string, string?>
        {
            ["Gateway:Settlement:CoolingOffHours"] = "0",
            ["Gateway:Fiat:Provider"] = fiatProvider,
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        if (time is not null)
        {
            services.AddSingleton(time);
        }

        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddPostgresStores(ConnectionString, applyMigrationsOnStartup: true);
        services.AddCryptoPayments(configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }
}

[CollectionDefinition(Name)]
public sealed class SharedPostgres : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
