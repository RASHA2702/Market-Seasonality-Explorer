using System.Data;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// The merchants the gateway keeps. A change is saved in one transaction: the account's row is locked and its version checked, the
/// account updated, new keys inserted and newly revoked ones marked, and new history rows appended.
/// </summary>
public sealed class PostgresMerchantStore(NpgsqlDataSource dataSource) : IMerchantStore
{
    private const string DetailColumns =
        "client_id, name, status, tier, fee_basis_points, fixed_fee, minimum_fee, schedule_mode, schedule_cut_off, schedule_delay_days, " +
        "opened_at, row_version";

    private const string KeyColumns = "key_id, key_sha256, hint, label, created_at, created_by, last_used_at, revoked_at, revoked_by";

    public async Task<Merchant?> FindAsync(string clientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read: an account, its keys and its history are saved together in one transaction.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        MerchantDetails details;
        int version;
        await using (var command = new NpgsqlCommand($"SELECT {DetailColumns} FROM gateway.merchant WHERE client_id = @client", connection))
        {
            command.With("client", clientId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            details = ReadDetails(reader);
            version = reader.GetInt32(11);
        }

        var keys = new List<MerchantApiKey>();
        await using (var command = new NpgsqlCommand(
            $"SELECT {KeyColumns} FROM gateway.merchant_api_key WHERE client_id = @client ORDER BY key_number", connection))
        {
            command.With("client", clientId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                keys.Add(ReadKey(reader, 0));
            }
        }

        var history = new List<MerchantAction>();
        await using (var command = new NpgsqlCommand(
            "SELECT sequence, action, actor, reason, detail, occurred_at FROM gateway.merchant_action WHERE client_id = @client ORDER BY sequence", connection))
        {
            command.With("client", clientId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                history.Add(new MerchantAction(
                    reader.GetInt32(0),
                    DbNames.Parse<MerchantActionKind>(reader.GetString(1)),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        return Merchant.Restore(details, keys, history, version);
    }

    public async Task<IReadOnlyList<MerchantDetails>> FindDetailsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        return clientIds.Count == 0
            ? []
            : await ReadAllDetailsAsync("WHERE client_id = ANY(@clients) ORDER BY client_id COLLATE \"C\"", command => command.With("clients", clientIds.ToArray()), cancellationToken);
    }

    public Task<IReadOnlyList<MerchantDetails>> ListAsync(CancellationToken cancellationToken) =>
        ReadAllDetailsAsync("ORDER BY opened_at DESC, client_id COLLATE \"C\"", _ => { }, cancellationToken);

    public async Task<bool> AddAsync(Merchant merchant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(merchant);
        ArgumentOutOfRangeException.ThrowIfNotEqual(merchant.Version, 0);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ApiClientIds.TakeTurnAsync(connection, transaction, cancellationToken);
        await using (var claim = new NpgsqlCommand(
            """
            INSERT INTO gateway.api_client (client_id, display_name, role, source)
            SELECT @client, @client, 'MERCHANT', 'GATEWAY'
             WHERE NOT EXISTS (SELECT 1 FROM gateway.api_client WHERE lower(client_id) = @client)
            """,
            connection,
            transaction))
        {
            claim.With("client", merchant.ClientId);
            if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.merchant (
                client_id, name, status, tier, fee_basis_points, fixed_fee, minimum_fee, schedule_mode, schedule_cut_off, schedule_delay_days,
                opened_at, row_version)
            VALUES (@client, @name, @status, @tier, @basis_points, @fixed_fee, @minimum_fee, @mode, @cut_off, @delay_days, @opened_at, 1)
            """,
            connection,
            transaction))
        {
            BindDetails(insert, merchant.Details).With("opened_at", merchant.Details.OpenedAt.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await AppendAsync(connection, transaction, merchant, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        merchant.Version = 1;
        return true;
    }

    public async Task SaveAsync(Merchant merchant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(merchant);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE gateway.merchant
               SET name = @name, status = @status, tier = @tier, fee_basis_points = @basis_points, fixed_fee = @fixed_fee,
                   minimum_fee = @minimum_fee, schedule_mode = @mode, schedule_cut_off = @cut_off, schedule_delay_days = @delay_days,
                   row_version = row_version + 1
             WHERE client_id = @client AND row_version = @version
            """,
            connection,
            transaction))
        {
            BindDetails(update, merchant.Details).With("version", merchant.Version);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                throw new MerchantConcurrencyException();
            }
        }

        await AppendAsync(connection, transaction, merchant, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        merchant.Version++;
    }

    public async Task<MerchantKeyOwner?> FindKeyAsync(string keySha256, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT client_id, {KeyColumns} FROM gateway.merchant_api_key WHERE key_sha256 = @hash", connection);
        command.With("hash", keySha256);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new MerchantKeyOwner(reader.GetString(0), ReadKey(reader, 1)) : null;
    }

    public async Task RecordKeyUseAsync(Guid keyId, DateTimeOffset usedAt, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE gateway.merchant_api_key SET last_used_at = @used_at
             WHERE key_id = @key AND revoked_at IS NULL AND (last_used_at IS NULL OR last_used_at < @used_at)
            """,
            connection);
        command.With("key", keyId).With("used_at", usedAt.Utc());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<MerchantDetails>> ReadAllDetailsAsync(string filter, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {DetailColumns} FROM gateway.merchant {filter}", connection);
        bind(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<MerchantDetails>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(ReadDetails(reader));
        }

        return found.AsReadOnly();
    }

    /// <summary>Inserts the keys and history rows that are not stored yet, and marks the keys revoked since. The account's row is already locked.</summary>
    private static async Task AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Merchant merchant, CancellationToken cancellationToken)
    {
        var storedKeys = new Dictionary<Guid, bool>();
        await using (var existing = new NpgsqlCommand(
            "SELECT key_id, revoked_at IS NOT NULL FROM gateway.merchant_api_key WHERE client_id = @client", connection, transaction))
        {
            existing.With("client", merchant.ClientId);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                storedKeys[reader.GetGuid(0)] = reader.GetBoolean(1);
            }
        }

        foreach (var key in merchant.Keys)
        {
            if (!storedKeys.TryGetValue(key.KeyId, out var storedAsRevoked))
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO gateway.merchant_api_key (key_id, client_id, key_sha256, hint, label, created_at, created_by, revoked_at, revoked_by)
                    VALUES (@key, @client, @hash, @hint, @label, @created_at, @created_by, @revoked_at, @revoked_by)
                    """,
                    connection,
                    transaction);
                insert
                    .With("key", key.KeyId)
                    .With("client", merchant.ClientId)
                    .With("hash", key.KeySha256)
                    .With("hint", key.Hint)
                    .With("label", key.Label)
                    .With("created_at", key.CreatedAt.Utc())
                    .With("created_by", key.CreatedBy)
                    .With("revoked_at", key.RevokedAt?.Utc())
                    .With("revoked_by", key.RevokedBy);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            else if (!key.IsActive && !storedAsRevoked)
            {
                await using var revoke = new NpgsqlCommand(
                    "UPDATE gateway.merchant_api_key SET revoked_at = @revoked_at, revoked_by = @revoked_by WHERE key_id = @key", connection, transaction);
                revoke.With("key", key.KeyId).With("revoked_at", key.RevokedAt?.Utc()).With("revoked_by", key.RevokedBy);
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        int storedActions;
        await using (var count = new NpgsqlCommand(
            "SELECT coalesce(max(sequence), 0) FROM gateway.merchant_action WHERE client_id = @client", connection, transaction))
        {
            storedActions = (int)(await count.With("client", merchant.ClientId).ExecuteScalarAsync(cancellationToken))!;
        }

        foreach (var action in merchant.History.Where(action => action.Sequence > storedActions))
        {
            await using var append = new NpgsqlCommand(
                """
                INSERT INTO gateway.merchant_action (client_id, sequence, action, actor, reason, detail, occurred_at)
                VALUES (@client, @sequence, @action, @actor, @reason, @detail, @occurred_at)
                """,
                connection,
                transaction);
            append
                .With("client", merchant.ClientId)
                .With("sequence", action.Sequence)
                .With("action", DbNames.Of(action.Kind))
                .With("actor", action.Actor)
                .With("reason", action.Reason)
                .With("detail", action.Detail)
                .With("occurred_at", action.OccurredAt.Utc());
            await append.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static NpgsqlCommand BindDetails(NpgsqlCommand command, MerchantDetails details) =>
        command
            .With("client", details.ClientId)
            .With("name", details.Name)
            .With("status", DbNames.Of(details.Status))
            .With("tier", DbNames.Of(details.Tier))
            .With("basis_points", details.Fees.ServiceFeeBasisPoints)
            .With("fixed_fee", details.Fees.FixedFee)
            .With("minimum_fee", details.Fees.MinimumFee)
            .With("mode", details.Schedule.Mode is { } mode ? DbNames.Of(mode) : null)
            .With("cut_off", details.Schedule.CutOff)
            .With("delay_days", details.Schedule.DelayDays);

    private static MerchantDetails ReadDetails(NpgsqlDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            DbNames.Parse<MerchantStatus>(reader.GetString(2)),
            DbNames.Parse<MerchantTier>(reader.GetString(3)),
            new MerchantFeeTerms(
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6)),
            new MerchantScheduleTerms(
                reader.IsDBNull(7) ? null : DbNames.Parse<SettlementMode>(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<TimeOnly>(8),
                reader.IsDBNull(9) ? null : reader.GetInt32(9)),
            reader.GetFieldValue<DateTimeOffset>(10));

    private static MerchantApiKey ReadKey(NpgsqlDataReader reader, int first) =>
        new(
            reader.GetGuid(first),
            reader.GetString(first + 1),
            reader.GetString(first + 2),
            reader.IsDBNull(first + 3) ? null : reader.GetString(first + 3),
            reader.GetFieldValue<DateTimeOffset>(first + 4),
            reader.GetString(first + 5),
            reader.IsDBNull(first + 6) ? null : reader.GetFieldValue<DateTimeOffset>(first + 6),
            reader.IsDBNull(first + 7) ? null : reader.GetFieldValue<DateTimeOffset>(first + 7),
            reader.IsDBNull(first + 8) ? null : reader.GetString(first + 8));
}
