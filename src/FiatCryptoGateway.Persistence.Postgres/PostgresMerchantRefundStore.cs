using System.Data;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// Merchants' refunds in PostgreSQL. A refund is written with its new history, the merchant's notifications and the journal
/// entries of the change in one transaction, and a save is refused if the refund changed since it was loaded. The database
/// itself refuses a refund of a payment the processor did not keep, of an order the merchant was not paid for, in another
/// currency, or one that would take the payment's refunds past what was taken.
/// </summary>
public sealed class PostgresMerchantRefundStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : IMerchantRefundStore
{
    private const string UniqueViolation = "23505";

    private const string Columns =
        "refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, " +
        "updated_at, refunded_at, row_version";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task AddAsync(MerchantRefund refund, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var insert = new NpgsqlCommand(
                $"""
                INSERT INTO gateway.merchant_refund ({Columns})
                VALUES (@refund, @order, @attempt, @client, @asset, @amount, @reason, @provider_refund, @status, @created, @updated,
                        @refunded, 1)
                """,
                connection,
                transaction))
            {
                await Bind(insert, refund).ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertEventsAsync(connection, transaction, refund, afterSequence: 0, cancellationToken);
            await OutboxRows.InsertAsync(connection, transaction, MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 0), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == UniqueViolation)
        {
            // Identifiers are made fresh for every refund, so a reused one is a programming error, never a race to handle.
            throw new InvalidOperationException($"Refund {refund.RefundId} or its provider identifier was already used.", exception);
        }

        refund.Version = 1;
    }

    public async Task SaveAsync(MerchantRefund refund, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);
        ArgumentNullException.ThrowIfNull(journalEntries);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int newVersion;
        await using (var update = new NpgsqlCommand(
            """
            UPDATE gateway.merchant_refund
               SET status = @status, updated_at = @updated, refunded_at = @refunded, row_version = row_version + 1
             WHERE refund_id = @refund AND row_version = @version
             RETURNING row_version
            """,
            connection,
            transaction))
        {
            update
                .With("refund", refund.RefundId)
                .With("status", DbNames.Of(refund.Status))
                .With("updated", refund.UpdatedAt.Utc())
                .With("refunded", refund.RefundedAt?.Utc())
                .With("version", refund.Version);
            if (await update.ExecuteScalarAsync(cancellationToken) is not int version)
            {
                throw new RefundConcurrencyException();
            }

            newVersion = version;
        }

        int storedEvents;
        await using (var count = new NpgsqlCommand(
            "SELECT coalesce(max(sequence), 0) FROM gateway.merchant_refund_event WHERE refund_id = @refund", connection, transaction))
        {
            count.With("refund", refund.RefundId);
            storedEvents = (int)(await count.ExecuteScalarAsync(cancellationToken))!;
        }

        await InsertEventsAsync(connection, transaction, refund, storedEvents, cancellationToken);
        await LedgerRows.InsertAsync(connection, transaction, journalEntries, cancellationToken);
        await OutboxRows.InsertAsync(connection, transaction, MerchantRefundNotifications.ForNewEvents(refund, storedEvents), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        refund.Version = newVersion;
    }

    public async Task<MerchantRefund?> FindAsync(Guid refundId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync("WHERE refund_id = @id", "refund_id", int.MaxValue, command => command.With("id", refundId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public Task<IReadOnlyList<MerchantRefund>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        QueryAsync("WHERE order_id = @order", "created_at, refund_id", int.MaxValue, command => command.With("order", orderId), cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListForMerchantAsync(string clientId, ListPosition? after, int limit, CancellationToken cancellationToken) =>
        after is null
            ? QueryAsync("WHERE client_id = @client", "created_at DESC, refund_id DESC", limit, command => command.With("client", clientId), cancellationToken)
            : QueryAsync(
                "WHERE client_id = @client AND (created_at, refund_id) < (@after_at, @after_id)",
                "created_at DESC, refund_id DESC",
                limit,
                command => command.With("client", clientId).With("after_at", after.CreatedAt.Utc()).With("after_id", after.Id),
                cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListPendingAsync(int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE status = 'PENDING'", "created_at, refund_id", limit, _ => { }, cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListRefundedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE refunded_at >= @start AND refunded_at < @end",
            "created_at, refund_id",
            int.MaxValue,
            command => command.With("start", windowStart.Utc()).With("end", windowEnd.Utc()),
            cancellationToken);

    public async Task<decimal> GetPendingAmountAsync(string clientId, AssetId asset, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT trim_scale(coalesce(sum(amount), 0)) FROM gateway.merchant_refund WHERE client_id = @client AND amount_asset_key = @asset AND status = 'PENDING'",
            connection);
        command.With("client", clientId).With("asset", asset.ToString());
        return (decimal)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static NpgsqlCommand Bind(NpgsqlCommand command, MerchantRefund refund) =>
        command
            .With("refund", refund.RefundId)
            .With("order", refund.OrderId)
            .With("attempt", refund.AttemptId)
            .With("client", refund.ClientId)
            .With("asset", refund.Amount.Asset.Id.ToString())
            .With("amount", refund.Amount.Amount)
            .With("reason", refund.Reason)
            .With("provider_refund", refund.ProviderRefundId)
            .With("status", DbNames.Of(refund.Status))
            .With("created", refund.CreatedAt.Utc())
            .With("updated", refund.UpdatedAt.Utc())
            .With("refunded", refund.RefundedAt?.Utc());

    private static async Task InsertEventsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, MerchantRefund refund, int afterSequence, CancellationToken cancellationToken)
    {
        foreach (var entry in refund.Events.Where(entry => entry.Sequence > afterSequence))
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
                VALUES (@refund, @sequence, @from, @to, @at, @reason)
                """,
                connection,
                transaction);
            await insert
                .With("refund", refund.RefundId)
                .With("sequence", entry.Sequence)
                .With("from", entry.From is { } from ? DbNames.Of(from) : null)
                .With("to", DbNames.Of(entry.To))
                .With("at", entry.OccurredAt.Utc())
                .With("reason", entry.Reason)
                .ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // The clauses are this class's own constants, never input; every value goes in as a parameter.
    private async Task<IReadOnlyList<MerchantRefund>> QueryAsync(
        string where, string orderBy, int limit, Action<NpgsqlCommand> parameters, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read: a refund and its history are saved together, so a read that overlapped a save
        // statement by statement could see the row from before it and the history from after it.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var rows = new List<Row>();
        await using (var command = new NpgsqlCommand($"SELECT {Columns} FROM gateway.merchant_refund {where} ORDER BY {orderBy} LIMIT @limit", connection))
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
                    reader.GetDecimal(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    DbNames.Parse<MerchantRefundStatus>(reader.GetString(8)),
                    reader.GetFieldValue<DateTimeOffset>(9),
                    reader.GetFieldValue<DateTimeOffset>(10),
                    await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(11),
                    reader.GetInt32(12)));
            }
        }

        if (rows.Count == 0)
        {
            return [];
        }

        var events = new Dictionary<Guid, List<MerchantRefundEvent>>();
        await using (var command = new NpgsqlCommand(
            "SELECT refund_id, sequence, from_status, to_status, occurred_at, reason FROM gateway.merchant_refund_event WHERE refund_id = ANY(@ids) ORDER BY refund_id, sequence",
            connection))
        {
            command.With("ids", rows.Select(row => row.RefundId).ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var refundId = reader.GetGuid(0);
                if (!events.TryGetValue(refundId, out var list))
                {
                    events[refundId] = list = [];
                }

                list.Add(new MerchantRefundEvent(
                    reader.GetInt32(1),
                    await reader.IsDBNullAsync(2, cancellationToken) ? null : DbNames.Parse<MerchantRefundStatus>(reader.GetString(2)),
                    DbNames.Parse<MerchantRefundStatus>(reader.GetString(3)),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetString(5)));
            }
        }

        return [.. rows.Select(row => MerchantRefund.Restore(
            row.RefundId,
            row.OrderId,
            row.AttemptId,
            row.ClientId,
            _mapper.Money(row.Amount, row.AssetKey),
            row.Reason,
            row.ProviderRefundId,
            row.Status,
            row.CreatedAt,
            row.UpdatedAt,
            row.RefundedAt,
            row.Version,
            events.GetValueOrDefault(row.RefundId) ?? []))];
    }

    private sealed record Row(
        Guid RefundId,
        Guid OrderId,
        Guid AttemptId,
        string ClientId,
        string AssetKey,
        decimal Amount,
        string Reason,
        string ProviderRefundId,
        MerchantRefundStatus Status,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? RefundedAt,
        int Version);
}
