using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Persistence.Postgres;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api;

public sealed class StorageOptions
{
    public const string SectionName = "Gateway:Storage";

    /// <summary><c>InMemory</c> (default; lost on restart, one instance only) or <c>Postgres</c>.</summary>
    public string Provider { get; set; } = "InMemory";

    /// <summary>Apply pending migrations at startup. Safe with several instances (they take turns).</summary>
    public bool ApplyMigrationsOnStartup { get; set; } = true;
}

public static class StorageServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayStorage(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();

        switch (options.Provider)
        {
            case "InMemory":
                services.AddInMemoryStores();
                break;
            case "Postgres":
                var connectionString = configuration.GetConnectionString("Gateway");
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    throw new InvalidOperationException(
                        "Gateway:Storage:Provider is Postgres, so ConnectionStrings:Gateway must be set " +
                        "(for example with the ConnectionStrings__Gateway environment variable).");
                }

                services.AddPostgresStores(connectionString, options.ApplyMigrationsOnStartup);
                break;
            default:
                throw new InvalidOperationException($"Gateway:Storage:Provider must be InMemory or Postgres, not '{options.Provider}'.");
        }

        // Registered before the order worker, so storage is ready before any processing starts.
        services.AddHostedService<StorageInitializationService>();
        return services;
    }
}

/// <summary>
/// Runs once at startup: migrations, then reference data the database needs, then the secrets kept there are put under the current key.
/// The gateway does not start when its settings give a merchant or a reviewer the name of a merchant it keeps itself, so that every name
/// in the books and the histories means one party.
/// </summary>
public sealed class StorageInitializationService(
    IStorageInitializer initializer,
    AssetCatalog catalog,
    IOptions<ApiKeyOptions> apiKeys,
    IOptions<ReviewerAccessOptions> reviewers,
    IMerchantStore merchants,
    SecretRenewal secrets) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await initializer.InitializeAsync(
            catalog.Assets,
            apiKeys.Value.Clients.Select(client => new ApiClientRecord(client.ClientId, client.KeySha256, Enum.Parse<ApiClientRole>(client.Role))),
            cancellationToken);

        // The initializer refuses a merchant in the settings with the name of one that is kept. Reviewers it does not know about.
        var usernames = reviewers.Value.Reviewers.Select(reviewer => reviewer.Username).ToList();
        if (await merchants.FindDetailsAsync(usernames, cancellationToken) is [var clash, ..])
        {
            throw new InvalidOperationException(
                $"The settings (Gateway:Review:Reviewers) name a reviewer '{clash.ClientId}', but the gateway keeps a merchant with that ID; " +
                "give the reviewer another username.");
        }

        await secrets.RunAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
