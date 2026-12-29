using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Wallets;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// Sign-in state in PostgreSQL. Counting failures, using an authenticator step and opening a session are each
/// one statement or one transaction, so instances never double-count a failure or accept the same code twice.
/// </summary>
/// <param name="dataSource">The database.</param>
/// <param name="tables">What the names of the three tables start with: <c>ops.reviewer</c> for <c>ops.reviewer_guard</c> and so on.</param>
/// <param name="account">The column that names the account in each of them.</param>
/// <param name="type">That column's type.</param>
public abstract class PostgresAccessStore(NpgsqlDataSource dataSource, string tables, string account, string type = "text") : IAccessStore
{
    private readonly string _readGuard = $"SELECT failed_attempts, locked_until, last_totp_step, wrong_passwords FROM {tables}_guard WHERE {account} = @account::{type}";

    // The row lock taken by the upsert serialises concurrent failures. A failure that reaches the limit starts a
    // pause and resets the count, so after it the count is 0; any other failure leaves it at 1 or more.
    private readonly string _countFailure =
        $"""
        INSERT INTO {tables}_guard AS guard ({account}, failed_attempts, locked_until)
        VALUES (@account::{type}, CASE WHEN @max <= 1 THEN 0 ELSE 1 END, CASE WHEN @max <= 1 THEN @locked_until END)
        ON CONFLICT ({account}) DO UPDATE SET
            failed_attempts = CASE WHEN guard.failed_attempts + 1 >= @max THEN 0 ELSE guard.failed_attempts + 1 END,
            locked_until = CASE WHEN guard.failed_attempts + 1 >= @max THEN @locked_until ELSE guard.locked_until END
        RETURNING failed_attempts = 0
        """;

    private readonly string _countWrongPassword =
        $"""
        INSERT INTO {tables}_guard AS guard ({account}, wrong_passwords) VALUES (@account::{type}, 1)
        ON CONFLICT ({account}) DO UPDATE SET wrong_passwords = guard.wrong_passwords + 1
        """;

    private readonly string _startAfresh =
        $"UPDATE {tables}_guard SET failed_attempts = 0, locked_until = NULL, last_totp_step = 0 WHERE {account} = @account::{type}";

    private readonly string _useStep =
        $"""
        INSERT INTO {tables}_guard AS guard ({account}, failed_attempts, locked_until, last_totp_step)
        VALUES (@account::{type}, 0, NULL, coalesce(@step::bigint, 0))
        ON CONFLICT ({account}) DO UPDATE SET
            failed_attempts = 0, locked_until = NULL, last_totp_step = coalesce(@step::bigint, guard.last_totp_step), wrong_passwords = 0
            WHERE (@step::bigint IS NULL OR guard.last_totp_step < @step::bigint) AND (guard.locked_until IS NULL OR guard.locked_until <= @now)
        RETURNING 1
        """;

    private readonly string _openSession =
        $"""
        INSERT INTO {tables}_session (session_id, token_sha256, {account}, credential_fingerprint, created_at, last_seen_at, expires_at)
        VALUES (@id, @token, @account::{type}, @fingerprint, @created, @created, @expires)
        """;

    private readonly string _findSession =
        $"""
        SELECT session_id, token_sha256, {account}::text, credential_fingerprint, created_at, last_seen_at, expires_at, ended_at
          FROM {tables}_session
         WHERE token_sha256 = @token
        """;

    private readonly string _touchSession =
        $"UPDATE {tables}_session SET last_seen_at = @now WHERE session_id = @id AND ended_at IS NULL AND last_seen_at < @now";

    private readonly string _endSession =
        $"UPDATE {tables}_session SET ended_at = @now WHERE session_id = @id AND ended_at IS NULL RETURNING {account}::text";

    private readonly string _readHistory =
        $"""
        WITH previous AS (
            SELECT event_id, occurred_at FROM {tables}_access_event
             WHERE {account} = @account::{type} AND kind = 'SIGNED_IN' ORDER BY event_id DESC LIMIT 1)
        SELECT (SELECT occurred_at FROM previous),
               (SELECT count(*)::int FROM {tables}_access_event
                 WHERE {account} = @account::{type} AND kind IN ('SIGN_IN_FAILED', 'SIGN_IN_BLOCKED')
                   AND event_id > coalesce((SELECT event_id FROM previous), 0)),
               coalesce((SELECT wrong_passwords FROM {tables}_guard WHERE {account} = @account::{type}), 0)
        """;

    private readonly string _listEvents =
        $"SELECT kind, occurred_at, session_id FROM {tables}_access_event WHERE {account} = @account::{type} ORDER BY event_id DESC LIMIT @limit";

    private readonly string _logEvent =
        $"INSERT INTO {tables}_access_event ({account}, kind, occurred_at, session_id) VALUES (@account::{type}, @kind, @at, @session)";

    protected NpgsqlDataSource DataSource { get; } = dataSource;

    public async Task<AccessGuard> GetGuardAsync(string account, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_readGuard);
        command.With("account", account);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AccessGuard(
                reader.GetInt32(0),
                await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetInt64(2),
                reader.GetInt32(3))
            : AccessGuard.Fresh;
    }

    public async Task<bool> RecordFailureAsync(string account, DateTimeOffset now, int maxFailedAttempts, DateTimeOffset lockedUntil, CancellationToken cancellationToken)
    {
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        bool locks;
        await using (var count = new NpgsqlCommand(_countFailure, connection, transaction))
        {
            count.With("account", account).With("max", maxFailedAttempts).With("locked_until", lockedUntil.Utc());
            locks = (bool)(await count.ExecuteScalarAsync(cancellationToken))!;
        }

        await LogAsync(connection, transaction, account, AccessEventKind.SignInFailed, now, null, cancellationToken);
        if (locks)
        {
            await LogAsync(connection, transaction, account, AccessEventKind.LockedOut, now, null, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return locks;
    }

    public async Task CountWrongPasswordAsync(string account, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_countWrongPassword);
        await command.With("account", account).ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordBlockedAsync(string account, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await LogAsync(connection, null, account, AccessEventKind.SignInBlocked, now, null, cancellationToken);
    }

    public async Task StartAfreshAsync(string account, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_startAfresh);
        await command.With("account", account).ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> OpenSessionAsync(AccessSession session, long? totpStep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var useStep = new NpgsqlCommand(_useStep, connection, transaction))
        {
            useStep.With("account", session.Account).With("step", totpStep).With("now", session.CreatedAt.Utc());
            if (await useStep.ExecuteScalarAsync(cancellationToken) is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await using (var open = new NpgsqlCommand(_openSession, connection, transaction))
        {
            await open
                .With("id", session.SessionId)
                .With("token", session.TokenSha256)
                .With("account", session.Account)
                .With("fingerprint", session.CredentialFingerprint)
                .With("created", session.CreatedAt.Utc())
                .With("expires", session.ExpiresAt.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        await LogAsync(connection, transaction, session.Account, AccessEventKind.SignedIn, session.CreatedAt, session.SessionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<AccessSession?> FindSessionAsync(byte[] tokenSha256, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_findSession);
        command.With("token", tokenSha256);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AccessSession(
            reader.GetGuid(0),
            reader.GetFieldValue<byte[]>(1),
            reader.GetString(2),
            reader.GetFieldValue<byte[]>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetFieldValue<DateTimeOffset>(6),
            await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(7));
    }

    public async Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_touchSession);
        await command.With("id", sessionId).With("now", now.Utc()).ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> EndSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string account;
        await using (var end = new NpgsqlCommand(_endSession, connection, transaction))
        {
            end.With("id", sessionId).With("now", now.Utc());
            if (await end.ExecuteScalarAsync(cancellationToken) is not string ended)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            account = ended;
        }

        await LogAsync(connection, transaction, account, AccessEventKind.SignedOut, now, sessionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<AccessHistory> ReadHistoryAsync(string account, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_readHistory);
        command.With("account", account);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new AccessHistory(
            await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    public async Task<IReadOnlyList<AccessEvent>> ListEventsAsync(string account, int limit, CancellationToken cancellationToken)
    {
        await using var command = DataSource.CreateCommand(_listEvents);
        command.With("account", account).With("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var events = new List<AccessEvent>();
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new AccessEvent(
                account,
                DbNames.Parse<AccessEventKind>(reader.GetString(0)),
                reader.GetFieldValue<DateTimeOffset>(1),
                await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetGuid(2)));
        }

        return events;
    }

    private async Task LogAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string account,
        AccessEventKind kind,
        DateTimeOffset at,
        Guid? sessionId,
        CancellationToken cancellationToken)
    {
        await using var log = new NpgsqlCommand(_logEvent, connection, transaction);
        await log
            .With("account", account)
            .With("kind", DbNames.Of(kind))
            .With("at", at.Utc())
            .With("session", sessionId)
            .ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class PostgresReviewerAccessStore(NpgsqlDataSource dataSource)
    : PostgresAccessStore(dataSource, tables: "ops.reviewer", account: "username"), IReviewerAccessStore;

public sealed class PostgresMerchantAccessStore(NpgsqlDataSource dataSource)
    : PostgresAccessStore(dataSource, tables: "ops.merchant", account: "client_id"), IMerchantAccessStore;

public sealed class PostgresWalletAccessStore(NpgsqlDataSource dataSource)
    : PostgresAccessStore(dataSource, tables: "wallet.holder", account: "wallet_id", type: "uuid"), IWalletAccessStore;
