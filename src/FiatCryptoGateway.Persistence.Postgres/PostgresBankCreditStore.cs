using System.Data;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// Bank credits in PostgreSQL. A credit the bank reports is stored once, whatever number of times it is reported; each change to
/// it is saved with its history and the journal entries of that change in one transaction, and only over the version it was read
/// at. The database itself refuses a credit that pays a payment it was not sent to, for another amount, after it timed out or
/// for an order that can no longer be paid, a second credit for one payment, and a change that disagrees with the credit's
/// history.
/// </summary>
public sealed class PostgresBankCreditStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : IBankCreditStore
{
    private const string UniqueViolation = "23505";

    private const string Columns =
        "credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, sender_label, received_at, status, attempt_id, order_id, " +
        "client_id, return_reason, return_reference, returned_at, created_at, updated_at, row_version";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task<BankCreditAdded> AddIfNewAsync(BankCredit credit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credit);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        int inserted;
        try
        {
            await using var insert = new NpgsqlCommand(
                $"""
                INSERT INTO gateway.bank_credit ({Columns})
                VALUES (@credit, @bank_id, @account, @asset, @amount, @network, @sender, @received, @status, NULL, NULL, NULL, NULL, NULL, NULL,
                        @created, @updated, 1)
                ON CONFLICT (bank_credit_id) DO NOTHING
                """,
                connection,
                transaction);
            inserted = await insert
                .With("credit", credit.CreditId)
                .With("bank_id", credit.BankCreditId)
                .With("account", credit.AccountNumber)
                .With("asset", credit.Amount.Asset.Id.ToString())
                .With("amount", credit.Amount.Amount)
                .With("network", DbNames.Of(credit.Network))
                .With("sender", credit.SenderLabel)
                .With("received", credit.ReceivedAt.Utc())
                .With("status", DbNames.Of(credit.Status))
                .With("created", credit.CreatedAt.Utc())
                .With("updated", credit.UpdatedAt.Utc())
                .ExecuteNonQueryAsync(cancellationToken);

            if (inserted == 1)
            {
                foreach (var entry in credit.Events)
                {
                    await InsertEventAsync(connection, transaction, credit.CreditId, entry, cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == UniqueViolation)
        {
            // Only the gateway's own identifier can collide here (the bank's is handled above): reusing it is a programming error.
            throw new InvalidOperationException($"Bank credit {credit.CreditId} was already recorded under another bank identifier.", exception);
        }

        if (inserted == 1)
        {
            credit.Version = 1;
            return new BankCreditAdded(credit.Copy(), IsNew: true);
        }

        var earlier = await FindByBankIdAsync(credit.BankCreditId, cancellationToken)
            ?? throw new InvalidOperationException($"Bank credit {credit.BankCreditId} conflicted with one that is not there.");
        return new BankCreditAdded(earlier, IsNew: false);
    }

    public async Task SaveAsync(BankCredit credit, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credit);
        ArgumentNullException.ThrowIfNull(journalEntries);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int newVersion;
        try
        {
            await using (var update = new NpgsqlCommand(
                """
                UPDATE gateway.bank_credit
                   SET status = @status, attempt_id = @attempt, order_id = @order, client_id = @client, return_reason = @reason,
                       return_reference = @reference, returned_at = @returned, updated_at = @updated, row_version = row_version + 1
                 WHERE credit_id = @credit AND row_version = @version
                 RETURNING row_version
                """,
                connection,
                transaction))
            {
                update
                    .With("credit", credit.CreditId)
                    .With("status", DbNames.Of(credit.Status))
                    .With("attempt", credit.AttemptId)
                    .With("order", credit.OrderId)
                    .With("client", credit.ClientId)
                    .With("reason", credit.ReturnReason)
                    .With("reference", credit.ReturnReference)
                    .With("returned", credit.ReturnedAt?.Utc())
                    .With("updated", credit.UpdatedAt.Utc())
                    .With("version", credit.Version);
                if (await update.ExecuteScalarAsync(cancellationToken) is not int version)
                {
                    throw new BankCreditConcurrencyException();
                }

                newVersion = version;
            }

            int storedEvents;
            await using (var count = new NpgsqlCommand(
                "SELECT coalesce(max(sequence), 0) FROM gateway.bank_credit_event WHERE credit_id = @credit", connection, transaction))
            {
                count.With("credit", credit.CreditId);
                storedEvents = (int)(await count.ExecuteScalarAsync(cancellationToken))!;
            }

            foreach (var entry in credit.Events.Where(entry => entry.Sequence > storedEvents))
            {
                await InsertEventAsync(connection, transaction, credit.CreditId, entry, cancellationToken);
            }

            await LedgerRows.InsertAsync(connection, transaction, journalEntries, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == UniqueViolation)
        {
            // The processor decides one credit at a time under the payment's lock, so a second credit for one payment is a programming error.
            throw new InvalidOperationException($"Bank credit {credit.CreditId} could not be saved: its payment or a book entry was already recorded.", exception);
        }

        credit.Version = newVersion;
    }

    public async Task<BankCredit?> FindAsync(Guid creditId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync("WHERE credit_id = @id", "credit_id", int.MaxValue, command => command.With("id", creditId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<BankCredit?> FindByBankIdAsync(string bankCreditId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync("WHERE bank_credit_id = @id", "credit_id", int.MaxValue, command => command.With("id", bankCreditId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<BankCredit?> FindMatchedForAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync(
            "WHERE attempt_id = @attempt AND status = 'MATCHED'", "credit_id", int.MaxValue, command => command.With("attempt", attemptId), cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<BankCredit?> FindLatestHeldForOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync(
            "WHERE order_id = @order AND status IN ('TO_RETURN', 'RETURNED')",
            "received_at DESC, credit_id DESC",
            1,
            command => command.With("order", orderId),
            cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public Task<IReadOnlyList<BankCredit>> ListByStatusAsync(BankCreditStatus status, int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE status = @status", "received_at, credit_id", limit, command => command.With("status", DbNames.Of(status)), cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListUnfinishedAsync(int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE status IN ('RECEIVED', 'MATCHED', 'TO_RETURN')", "received_at, credit_id", limit, _ => { }, cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListLatestReturnedAsync(int limit, CancellationToken cancellationToken) =>
        QueryAsync("WHERE returned_at IS NOT NULL", "returned_at DESC, credit_id DESC", limit, _ => { }, cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListReceivedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE received_at >= @start AND received_at < @end",
            "received_at, credit_id",
            int.MaxValue,
            command => command.With("start", windowStart.Utc()).With("end", windowEnd.Utc()),
            cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListHeldBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE status IN ('TO_RETURN', 'RETURNED') AND received_at >= @start AND received_at < @end",
            "received_at, credit_id",
            int.MaxValue,
            command => command.With("start", windowStart.Utc()).With("end", windowEnd.Utc()),
            cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListReturnedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        QueryAsync(
            "WHERE returned_at >= @start AND returned_at < @end",
            "returned_at, credit_id",
            int.MaxValue,
            command => command.With("start", windowStart.Utc()).With("end", windowEnd.Utc()),
            cancellationToken);

    // The clauses are this class's own constants, never input; every value goes in as a parameter.
    private async Task<IReadOnlyList<BankCredit>> QueryAsync(
        string where, string orderBy, int limit, Action<NpgsqlCommand> parameters, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read: a credit and its history are saved together, so a read that overlapped a save
        // statement by statement could see the row from before it and the history from after it.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var rows = new List<Row>();
        await using (var command = new NpgsqlCommand($"SELECT {Columns} FROM gateway.bank_credit {where} ORDER BY {orderBy} LIMIT @limit", connection))
        {
            parameters(command);
            command.With("limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new Row(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetDecimal(4),
                    DbNames.Parse<TransferNetwork>(reader.GetString(5)),
                    await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6),
                    reader.GetFieldValue<DateTimeOffset>(7),
                    DbNames.Parse<BankCreditStatus>(reader.GetString(8)),
                    await reader.IsDBNullAsync(9, cancellationToken) ? null : reader.GetGuid(9),
                    await reader.IsDBNullAsync(10, cancellationToken) ? null : reader.GetGuid(10),
                    await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetString(11),
                    await reader.IsDBNullAsync(12, cancellationToken) ? null : reader.GetString(12),
                    await reader.IsDBNullAsync(13, cancellationToken) ? null : reader.GetString(13),
                    await reader.IsDBNullAsync(14, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(14),
                    reader.GetFieldValue<DateTimeOffset>(15),
                    reader.GetFieldValue<DateTimeOffset>(16),
                    reader.GetInt32(17)));
            }
        }

        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(row => row.CreditId).ToArray();
        var events = new Dictionary<Guid, List<BankCreditEvent>>();
        await using (var command = new NpgsqlCommand(
            "SELECT credit_id, sequence, from_status, to_status, occurred_at, reason FROM gateway.bank_credit_event WHERE credit_id = ANY(@ids) ORDER BY credit_id, sequence",
            connection))
        {
            command.With("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var creditId = reader.GetGuid(0);
                if (!events.TryGetValue(creditId, out var list))
                {
                    events[creditId] = list = [];
                }

                list.Add(new BankCreditEvent(
                    reader.GetInt32(1),
                    await reader.IsDBNullAsync(2, cancellationToken) ? null : DbNames.Parse<BankCreditStatus>(reader.GetString(2)),
                    DbNames.Parse<BankCreditStatus>(reader.GetString(3)),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetString(5)));
            }
        }

        return [.. rows.Select(row => BankCredit.Restore(
            row.CreditId,
            row.BankCreditId,
            row.AccountNumber,
            _mapper.Money(row.Amount, row.AssetKey),
            row.Network,
            row.SenderLabel,
            row.ReceivedAt,
            row.Status,
            row.AttemptId,
            row.OrderId,
            row.ClientId,
            row.ReturnReason,
            row.ReturnReference,
            row.ReturnedAt,
            row.CreatedAt,
            row.UpdatedAt,
            row.Version,
            events.GetValueOrDefault(row.CreditId) ?? []))];
    }

    private static async Task InsertEventAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid creditId, BankCreditEvent entry, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
            VALUES (@credit, @sequence, @from, @to, @at, @reason)
            """,
            connection,
            transaction);
        await insert
            .With("credit", creditId)
            .With("sequence", entry.Sequence)
            .With("from", entry.From is { } from ? DbNames.Of(from) : null)
            .With("to", DbNames.Of(entry.To))
            .With("at", entry.OccurredAt.Utc())
            .With("reason", entry.Reason)
            .ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record Row(
        Guid CreditId,
        string BankCreditId,
        string AccountNumber,
        string AssetKey,
        decimal Amount,
        TransferNetwork Network,
        string? SenderLabel,
        DateTimeOffset ReceivedAt,
        BankCreditStatus Status,
        Guid? AttemptId,
        Guid? OrderId,
        string? ClientId,
        string? ReturnReason,
        string? ReturnReference,
        DateTimeOffset? ReturnedAt,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version);
}
