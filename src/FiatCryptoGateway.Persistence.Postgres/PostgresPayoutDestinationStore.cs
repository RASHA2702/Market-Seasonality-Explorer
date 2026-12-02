using System.Data;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Payouts;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// Saves a merchant's payout destinations in one transaction: the version row is locked and checked, new destinations are
/// inserted, changed ones updated (the database allows only status and retirement to change), new history rows appended, and
/// the merchant's notifications queued, so a change and its notification are saved together or not at all.
/// </summary>
public sealed class PostgresPayoutDestinationStore(NpgsqlDataSource dataSource) : IPayoutDestinationStore
{
    private const string Columns =
        "d.destination_id, d.client_id, d.kind, d.provider, d.reference, d.display, d.holder_name, d.name_match, d.risk, d.label, " +
        "d.status, d.registered_at, d.usable_from, d.retired_at";

    public async Task<MerchantPayouts> GetAsync(string clientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read. A merchant's destinations and their histories are saved together in one transaction; read
        // statement by statement, a read that overlaps a save by another instance or a worker would see a destination's row from
        // before the save and its history from after it.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        int version;
        await using (var command = new NpgsqlCommand("SELECT row_version FROM gateway.merchant_payouts WHERE client_id = @client", connection))
        {
            command.With("client", clientId);
            var stored = await command.ExecuteScalarAsync(cancellationToken);
            if (stored is null)
            {
                return MerchantPayouts.Empty(clientId);
            }

            version = (int)stored;
        }

        var destinations = await ReadDestinationsAsync(connection, "d.client_id = @client", command => command.With("client", clientId), cancellationToken);
        return MerchantPayouts.Restore(clientId, destinations, version);
    }

    public async Task SaveAsync(MerchantPayouts payouts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payouts);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var ensure = new NpgsqlCommand(
            "INSERT INTO gateway.merchant_payouts (client_id) VALUES (@client) ON CONFLICT (client_id) DO NOTHING", connection, transaction))
        {
            ensure.With("client", payouts.ClientId);
            await ensure.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var check = new NpgsqlCommand(
            "SELECT row_version FROM gateway.merchant_payouts WHERE client_id = @client FOR UPDATE", connection, transaction))
        {
            check.With("client", payouts.ClientId);
            if ((int)(await check.ExecuteScalarAsync(cancellationToken))! != payouts.Version)
            {
                throw new PayoutDestinationConcurrencyException();
            }
        }

        var storedActions = new Dictionary<Guid, int>();
        await using (var existing = new NpgsqlCommand(
            """
            SELECT d.destination_id, coalesce(max(a.sequence), 0)
              FROM gateway.payout_destination d
              LEFT JOIN gateway.payout_destination_action a USING (destination_id)
             WHERE d.client_id = @client
             GROUP BY d.destination_id
            """,
            connection,
            transaction))
        {
            existing.With("client", payouts.ClientId);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                storedActions[reader.GetGuid(0)] = reader.GetInt32(1);
            }
        }

        foreach (var destination in payouts.Destinations)
        {
            if (storedActions.ContainsKey(destination.DestinationId))
            {
                await using var update = new NpgsqlCommand(
                    "UPDATE gateway.payout_destination SET status = @status, retired_at = @retired_at WHERE destination_id = @id",
                    connection,
                    transaction);
                update.With("status", DbNames.Of(destination.Status)).With("retired_at", destination.RetiredAt?.Utc()).With("id", destination.DestinationId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO gateway.payout_destination (
                        destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, label, status,
                        registered_at, usable_from, retired_at)
                    VALUES (@id, @client, @kind, @provider, @reference, @display, @holder, @name_match, @risk, @label, @status,
                            @registered_at, @usable_from, @retired_at)
                    """,
                    connection,
                    transaction);
                insert
                    .With("id", destination.DestinationId)
                    .With("client", destination.ClientId)
                    .With("kind", DbNames.Of(destination.Kind))
                    .With("provider", destination.Provider)
                    .With("reference", destination.Reference)
                    .With("display", destination.Display)
                    .With("holder", destination.HolderName)
                    .With("name_match", DbNames.Of(destination.NameMatch))
                    .With("risk", DbNames.Of(destination.Risk))
                    .With("label", destination.Label)
                    .With("status", DbNames.Of(destination.Status))
                    .With("registered_at", destination.RegisteredAt.Utc())
                    .With("usable_from", destination.UsableFrom.Utc())
                    .With("retired_at", destination.RetiredAt?.Utc());
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            var stored = storedActions.GetValueOrDefault(destination.DestinationId);
            foreach (var action in destination.History.Where(action => action.Sequence > stored))
            {
                await using var append = new NpgsqlCommand(
                    """
                    INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
                    VALUES (@id, @sequence, @action, @actor, @reason, @occurred_at)
                    """,
                    connection,
                    transaction);
                append
                    .With("id", destination.DestinationId)
                    .With("sequence", action.Sequence)
                    .With("action", DbNames.Of(action.Kind))
                    .With("actor", action.Actor)
                    .With("reason", action.Reason)
                    .With("occurred_at", action.OccurredAt.Utc());
                await append.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await OutboxRows.InsertAsync(connection, transaction, PayoutDestinationNotifications.ForNewActions(payouts, storedActions), cancellationToken);

        await using (var bump = new NpgsqlCommand(
            "UPDATE gateway.merchant_payouts SET row_version = row_version + 1 WHERE client_id = @client", connection, transaction))
        {
            bump.With("client", payouts.ClientId);
            await bump.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        payouts.Version++;
    }

    public async Task<string?> FindOwnerAsync(Guid destinationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT client_id FROM gateway.payout_destination WHERE destination_id = @id", connection);
        command.With("id", destinationId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<IReadOnlyList<PayoutDestination>> ListUnderReviewAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read: a destination and its history are saved together in one transaction.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        return await ReadDestinationsAsync(connection, "d.status = 'UNDER_REVIEW'", _ => { }, cancellationToken);
    }

    private static async Task<IReadOnlyList<PayoutDestination>> ReadDestinationsAsync(
        NpgsqlConnection connection,
        string filter,
        Action<NpgsqlCommand> bind,
        CancellationToken cancellationToken)
    {
        var rows = new List<(Guid Id, string Client, PayoutDestinationKind Kind, string Provider, string Reference, string Display, string Holder,
            NameMatch NameMatch, DestinationRisk Risk, string? Label, PayoutDestinationStatus Status, DateTimeOffset RegisteredAt,
            DateTimeOffset UsableFrom, DateTimeOffset? RetiredAt)>();
        await using (var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM gateway.payout_destination d WHERE {filter} ORDER BY d.registered_at, d.destination_number", connection))
        {
            bind(command);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetGuid(0),
                    reader.GetString(1),
                    DbNames.Parse<PayoutDestinationKind>(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    DbNames.Parse<NameMatch>(reader.GetString(7)),
                    DbNames.Parse<DestinationRisk>(reader.GetString(8)),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    DbNames.Parse<PayoutDestinationStatus>(reader.GetString(10)),
                    reader.GetFieldValue<DateTimeOffset>(11),
                    reader.GetFieldValue<DateTimeOffset>(12),
                    reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13)));
            }
        }

        var history = rows.ToDictionary(row => row.Id, _ => new List<PayoutDestinationAction>());
        if (rows.Count > 0)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT destination_id, sequence, action, actor, reason, occurred_at
                  FROM gateway.payout_destination_action
                 WHERE destination_id = ANY(@ids)
                 ORDER BY destination_id, sequence
                """,
                connection);
            command.With("ids", rows.Select(row => row.Id).ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                history[reader.GetGuid(0)].Add(new PayoutDestinationAction(
                    reader.GetInt32(1),
                    DbNames.Parse<PayoutDestinationActionKind>(reader.GetString(2)),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        return rows
            .Select(row => PayoutDestination.Restore(
                row.Id, row.Client, row.Kind, row.Provider, row.Reference, row.Display, row.Holder, row.NameMatch, row.Risk, row.Label,
                row.RegisteredAt, row.UsableFrom, row.Status, row.RetiredAt, history[row.Id]))
            .ToList()
            .AsReadOnly();
    }
}
