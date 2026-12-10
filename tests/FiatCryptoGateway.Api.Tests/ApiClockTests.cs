using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The clock the API registers for itself: the system's time to the whole microsecond, as the database keeps it.</summary>
public sealed class ApiClockTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public void TheApisOwnClock_ReadsTheSystemTimeToTheWholeMicrosecond()
    {
        // Every other test runs on a manual clock: set it aside to see the one the API host has without it.
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.Remove(
            services.Single(service => service.ServiceType == typeof(TimeProvider) && service.ImplementationInstance is ManualTimeProvider))));

        var clock = host.Services.GetRequiredService<TimeProvider>();
        List<DateTimeOffset> readings = [.. Enumerable.Range(0, 1_000).Select(_ => clock.GetUtcNow())];

        Assert.All(readings, reading => Assert.Equal(0, reading.UtcTicks % TimeSpan.TicksPerMicrosecond));
        Assert.InRange(readings[^1], DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow); // the system's time
    }
}
