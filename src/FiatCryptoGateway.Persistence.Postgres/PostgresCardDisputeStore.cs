using System.Data;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// Card disputes in PostgreSQL. A dispute is written with its history, the merchant's notification and the journal entry of
/// the money the network took in one transaction, and each change to it (the merchant's answer, the network's ruling) is
/// saved the same way, with the merchant's answer kept in its own append-only table. The database itself refuses a dispute
/// of a payment that is not a card payment the processor kept, of an order the merchant was not paid for, in another currency
/// or for more than was taken, a second dispute of one payment, and a change that disagrees with the dispute's history.
/// </summary>
public sealed class PostgresCardDisputeStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : ICardDisputeStore
{
    private const string UniqueViolation = "23505";

    private const string Columns =
        "dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by, " +
        "created_at, updated_at, row_version";

    private const string SelectColumns = Columns + ", decided_at";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        ArgumentNullException.ThrowIfNull(journalEntries);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var insert = new NpgsqlCommand(
                $"""
                INSERT INTO gateway.card_dispute ({Columns})
                VALUES (@dispute, @order, @attempt, @client, @case, @asset, @amount, @reason, @status, @opened, @respond_by, @created,
                        @updated, 1)
                """,
                connection,
                transaction))
            {
                await insert
                    .With("dispute", dispute.DisputeId)
                    .With("order", dispute.OrderId)
                    .With("attempt", dispute.AttemptId)
                    .With("client", dispute.ClientId)
                    .With("case", dispute.NetworkCaseId)
                    .With("asset", dispute.Amount.Asset.Id.ToString())
                    .With("amount", dispute.Amount.Amount)
                    .With("reason", DbNames.Of(dispute.Reason))
                    .With("status", DbNames.Of(dispute.Status))
                    .With("opened", dispute.OpenedAt.Utc())
                    .With("respond_by", dispute.RespondBy.Utc())
                    .With("created", dispute.CreatedAt.Utc())
                    .With("updated", dispute.UpdatedAt.Utc())
                    .ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var entry in dispute.Events)
            {
                await InsertEventAsync(connection, transaction, dispute.DisputeId, entry, cancellationToken);
            }

            await LedgerRows.InsertAsync(connection, transaction, journalEntries, cancellationToken);
            await OutboxRows.InsertAsync(connection, transaction, CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 0), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == UniqueViolation)
        {
            // The service records a payment's dispute once, under the merchant's lock, so a repeat here is a programming error.
            throw new InvalidOperationException($"Dispute {dispute.DisputeId}, its network case or its payment was already recorded.", exception);
        }

        dispute.Version = 1;
    }

    public async Task SaveAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        ArgumentNullException.ThrowIfNull(journalEntries);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int newVersion;
        await using (var update = new NpgsqlCommand(
            """
            UPDATE gateway.card_dispute
               SET status = @status, updated_at = @updated, decided_at = @decided, row_version = row_version + 1
             WHERE dispute_id = @dispute AND row_version = @version
             RETURNING row_version
            """,
            connection,
            transaction))
        {
            update
                .With("dispute", dispute.DisputeId)
                .With("status", DbNames.Of(dispute.Status))
                .With("updated", dispute.UpdatedAt.Utc())
                .With("decided", dispute.DecidedAt?.Utc())
                .With("version", dispute.Version);
            if (await update.ExecuteScalarAsync(cancellationToken) is not int version)
            {
                throw new CardDisputeConcurrencyException();
            }

            newVersion = version;
        }

        int storedEvents;
        await using (var count = new NpgsqlCommand(
            "SELECT coalesce(max(sequence), 0) FROM gateway.card_dispute_event WHERE dispute_id = @dispute", connection, transaction))
        {
            count.With("dispute", dispute.DisputeId);
            storedEvents = (int)(await count.ExecuteScalarAsync(cancellationToken))!;
        }

        var newEvents = dispute.Events.Where(entry => entry.Sequence > storedEvents).ToList();
        foreach (var entry in newEvents)
        {
            await InsertEventAsync(connection, transaction, dispute.DisputeId, entry, cancellationToken);
        }

        // The answer is kept once, when the step that records it is new; the table refuses a second.
        if (dispute.Evidence is { } evidence && newEvents.Exists(entry => entry.Reason == CardDisputeCauses.EvidenceSubmitted))
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (@dispute, @body, @submitted)",
                connection,
                transaction);
            await insert
                .With("dispute", dispute.DisputeId)
                .With("body", evidence.Text)
                .With("submitted", evidence.SubmittedAt.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        await LedgerRows.InsertAsync(connection, transaction, journalEntries, cancellationToken);
        await OutboxRows.InsertAsync(connection, transaction, CardDisputeNotifications.ForNewEvents(dispute, storedEvents), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        dispute.Version = newVersion;
    }

    public async Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync("WHERE dispute_id = @id", "dispute_id", int.MaxValue, command => command.With("id", disputeId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<CardDispute?> FindByNetworkCaseAsync(string networkCaseId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync("WHERE network_case_id = @case", "dispute_id", int.MaxValue, command => command.With("case", networkCaseId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public Task<IReadOnlyList<CardDispute>> ListOpenPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE status = 'OPEN' AND respond_by <= @now", "respond_by, dispute_id", limit, command => command.With("now", now.Utc()), cancellationToken);

    // Disputes are few (a small share of payments), so these two read the table in order and stop at the limit.
    public Task<IReadOnlyList<CardDispute>> ListOngoingAsync(int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE status IN ('OPEN', 'UNDER_REVIEW')", "respond_by, dispute_id", limit, _ => { }, cancellationToken);

    public Task<IReadOnlyList<CardDispute>> ListEndedAsync(int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE status IN ('WON', 'LOST')", "updated_at DESC, dispute_id DESC", limit, _ => { }, cancellationToken);

    public Task<IReadOnlyList<CardDispute>> ListDecidedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE decided_at >= @start AND decided_at < @end",
            "decided_at, dispute_id",
            int.MaxValue,
            command => command.With("start", windowStart.Utc()).With("end", windowEnd.Utc()),
            cancellationToken);

    public async Task<CardDispute?> FindForAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync("WHERE attempt_id = @attempt", "dispute_id", int.MaxValue, command => command.With("attempt", attemptId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public Task<IReadOnlyList<CardDispute>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        QueryAsync("WHERE order_id = @order", "created_at, dispute_id", int.MaxValue, command => command.With("order", orderId), cancellationToken);

    public Task<IReadOnlyList<CardDispute>> ListForMerchantAsync(string clientId, int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE client_id = @client", "created_at DESC, dispute_id DESC", limit, command => command.With("client", clientId), cancellationToken);

    public Task<IReadOnlyList<CardDispute>> ListOpenedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE opened_at >= @start AND opened_at < @end",
            "created_at, dispute_id",
            int.MaxValue,
            command => command.With("start", windowStart.Utc()).With("end", windowEnd.Utc()),
            cancellationToken);

    // The clauses are this class's own constants, never input; every value goes in as a parameter.
    private async Task<IReadOnlyList<CardDispute>> QueryAsync(
        string where, string orderBy, int limit, Action<NpgsqlCommand> parameters, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read: a dispute and its history are saved together, so a read that overlapped a save
        // statement by statement could see the row from before it and the history from after it.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var rows = new List<Row>();
        await using (var command = new NpgsqlCommand($"SELECT {SelectColumns} FROM gateway.card_dispute {where} ORDER BY {orderBy} LIMIT @limit", connection))
        {
            parameters(command);
            command.With("limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new Row(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetDecimal(6),
                    DbNames.Parse<CardDisputeReason>(reader.GetString(7)),
                    DbNames.Parse<CardDisputeStatus>(reader.GetString(8)),
                    reader.GetFieldValue<DateTimeOffset>(9),
                    reader.GetFieldValue<DateTimeOffset>(10),
                    reader.GetFieldValue<DateTimeOffset>(11),
                    reader.GetFieldValue<DateTimeOffset>(12),
                    reader.GetInt32(13),
                    await reader.IsDBNullAsync(14, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(14)));
            }
        }

        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(row => row.DisputeId).ToArray();
        var events = new Dictionary<Guid, List<CardDisputeEvent>>();
        await using (var command = new NpgsqlCommand(
            "SELECT dispute_id, sequence, from_status, to_status, occurred_at, reason FROM gateway.card_dispute_event WHERE dispute_id = ANY(@ids) ORDER BY dispute_id, sequence",
            connection))
        {
            command.With("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var disputeId = reader.GetGuid(0);
                if (!events.TryGetValue(disputeId, out var list))
                {
                    events[disputeId] = list = [];
                }

                list.Add(new CardDisputeEvent(
                    reader.GetInt32(1),
                    await reader.IsDBNullAsync(2, cancellationToken) ? null : DbNames.Parse<CardDisputeStatus>(reader.GetString(2)),
                    DbNames.Parse<CardDisputeStatus>(reader.GetString(3)),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetString(5)));
            }
        }

        var answers = new Dictionary<Guid, CardDisputeEvidence>();
        await using (var command = new NpgsqlCommand(
            "SELECT dispute_id, body, submitted_at FROM gateway.card_dispute_evidence WHERE dispute_id = ANY(@ids)", connection))
        {
            command.With("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                answers[reader.GetGuid(0)] = new CardDisputeEvidence(reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2));
            }
        }

        return [.. rows.Select(row => CardDispute.Restore(
            row.DisputeId,
            row.OrderId,
            row.AttemptId,
            row.ClientId,
            row.NetworkCaseId,
            _mapper.Money(row.Amount, row.AssetKey),
            row.Reason,
            row.Status,
            row.OpenedAt,
            row.RespondBy,
            row.CreatedAt,
            row.UpdatedAt,
            answers.GetValueOrDefault(row.DisputeId),
            row.DecidedAt,
            row.Version,
            events.GetValueOrDefault(row.DisputeId) ?? []))];
    }

    private static async Task InsertEventAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid disputeId, CardDisputeEvent entry, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
            VALUES (@dispute, @sequence, @from, @to, @at, @reason)
            """,
            connection,
            transaction);
        await insert
            .With("dispute", disputeId)
            .With("sequence", entry.Sequence)
            .With("from", entry.From is { } from ? DbNames.Of(from) : null)
            .With("to", DbNames.Of(entry.To))
            .With("at", entry.OccurredAt.Utc())
            .With("reason", entry.Reason)
            .ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record Row(
        Guid DisputeId,
        Guid OrderId,
        Guid AttemptId,
        string ClientId,
        string NetworkCaseId,
        string AssetKey,
        decimal Amount,
        CardDisputeReason Reason,
        CardDisputeStatus Status,
        DateTimeOffset OpenedAt,
        DateTimeOffset RespondBy,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version,
        DateTimeOffset? DecidedAt);
}
