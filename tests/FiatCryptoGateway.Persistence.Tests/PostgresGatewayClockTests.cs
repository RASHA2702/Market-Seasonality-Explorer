using System.Text.Json;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The clock the gateway registers for itself, on the real database: a time handed out when a record is written, in the
/// answer or in its notification, is the time read back later. The database keeps microseconds; the clock takes no finer.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresGatewayClockTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task TheGatewaysOwnClock_TakesTimesTheDatabaseKeepsExactly()
    {
        await using var services = fixture.BuildServices(time: null);
        var clock = services.GetRequiredService<TimeProvider>();
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();

        for (var reading = 0; reading < 100; reading++)
        {
            var taken = clock.GetUtcNow();
            await using var command = new NpgsqlCommand("SELECT @at::timestamptz", connection);
            command.Parameters.AddWithValue("at", taken);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(taken, reader.GetFieldValue<DateTimeOffset>(0));
        }
    }

    [Fact]
    public async Task TheTimesGivenWhenACardPaymentAndItsDisputeAreRecorded_AreTheTimesReadBack_AndTheOnesNotified()
    {
        await using var services = fixture.BuildServices(time: null, Processor);
        var created = await PostgresOrders.CreateAsync(services);
        var started = await services.GetRequiredService<PaymentProcessor>().StartAsync(
            created.OrderId, new CardInput("4111 1111 1111 1111", 12, DateTimeOffset.UtcNow.Year + 2, "737", "Asha Verma"), None);
        Assert.True(started.IsPaid);
        var sent = (await services.GetRequiredService<IOrderStore>().FindAsync(created.OrderId, None))!;
        var completed = await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(
            created.ClientId, created.OrderId, sent.Transfer!.TransactionHash, 100, None);
        var disputed = await services.GetRequiredService<SandboxDisputeSimulator>().OpenAsync(
            created.ClientId, created.OrderId, null, CardDisputeReason.Fraud, None);

        // Another instance reads them back, as a later request would.
        await using var other = fixture.BuildServices(time: null, Processor);
        var order = (await other.GetRequiredService<IOrderStore>().FindAsync(created.OrderId, None))!;
        Assert.Equal((created.CreatedAt, created.PaymentDeadline), (order.CreatedAt, order.PaymentDeadline));
        Assert.Equal(completed.UpdatedAt, order.UpdatedAt);
        Assert.Equal(
            completed.Events.Select(change => (change.Sequence, change.OccurredAt)),
            order.Events.Select(change => (change.Sequence, change.OccurredAt)));
        Assert.Equal(started.ExpiresAt, (await other.GetRequiredService<IPaymentAttemptStore>().FindAsync(started.AttemptId, None))!.ExpiresAt);

        var dispute = (await other.GetRequiredService<ICardDisputeStore>().FindAsync(disputed.DisputeId, None))!;
        Assert.Equal(
            (disputed.OpenedAt, disputed.RespondBy, disputed.CreatedAt, disputed.UpdatedAt),
            (dispute.OpenedAt, dispute.RespondBy, dispute.CreatedAt, dispute.UpdatedAt));
        var opened = Assert.Single(dispute.Events);
        Assert.Equal(Assert.Single(disputed.Events).OccurredAt, opened.OccurredAt);

        using var notification = await NotificationAsync(other, dispute.DisputeId);
        var data = notification.RootElement.GetProperty("data");
        Assert.Equal(
            (opened.OccurredAt, dispute.RespondBy, opened.OccurredAt),
            (notification.RootElement.GetProperty("createdAt").GetDateTimeOffset(),
                data.GetProperty("respondBy").GetDateTimeOffset(),
                data.GetProperty("occurredAt").GetDateTimeOffset()));
    }

    /// <summary>The dispute's notification as it waits to be sent: written when the dispute was recorded.</summary>
    private static async Task<JsonDocument> NotificationAsync(ServiceProvider services, Guid disputeId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT payload::text FROM ops.outbox_message WHERE aggregate_type = @type AND aggregate_id = @id", connection);
        command.Parameters.AddWithValue("type", CardDisputeNotifications.DisputeAggregate);
        command.Parameters.AddWithValue("id", disputeId);
        return JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
    }
}
