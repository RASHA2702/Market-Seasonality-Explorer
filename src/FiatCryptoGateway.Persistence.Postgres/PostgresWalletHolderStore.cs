using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>The people with a wallet, in PostgreSQL. Someone who signs up is kept in one transaction with their wallet and its balances.</summary>
public sealed class PostgresWalletHolderStore(NpgsqlDataSource dataSource) : IWalletHolderStore
{
    private const string UniqueViolation = "23505";

    public Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken) =>
        FindAsync("wallet_id = @value", walletId, cancellationToken);

    public Task<WalletHolder?> FindByAddressAsync(string address, CancellationToken cancellationToken) =>
        FindAsync("address = @value", address, cancellationToken);

    public async Task<bool> AddAsync(
        WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(balances);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WalletRows.InsertAsync(connection, transaction, wallet, balances, cancellationToken);
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at) VALUES (@wallet, @address, @password, @at)",
            connection,
            transaction))
        {
            insert
                .With("wallet", holder.WalletId)
                .With("address", holder.Address)
                .With("password", holder.PasswordHash)
                .With("at", holder.SignedUpAt.Utc());
            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception is { SqlState: UniqueViolation, ConstraintName: "holder_address_key" })
            {
                return false; // the wallet is taken back with the transaction
            }
        }

        await transaction.CommitAsync(cancellationToken);
        foreach (var balance in balances)
        {
            balance.Version = 1;
        }

        return true;
    }

    private async Task<WalletHolder?> FindAsync(string condition, object value, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT wallet_id, address, password_hash, signed_up_at FROM wallet.holder WHERE {condition}");
        await using var reader = await command.With("value", value).ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new WalletHolder(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3))
            : null;
    }
}

/// <summary>
/// The codes that were mailed, in PostgreSQL. Trying one is a single statement, so two that come at the same moment are two tries, and the
/// right one is used once.
/// </summary>
public sealed class PostgresWalletCodeStore(NpgsqlDataSource dataSource) : IWalletCodeStore
{
    public async Task<bool> KeepAsync(WalletCode code, int mostInAnHour, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var turn = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('wallet-code:' || @address, 0))", connection, transaction))
        {
            // One at a time for an address, or two that come together would both count what was sent before either.
            await turn.With("address", code.Address).ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var forget = new NpgsqlCommand(
            """
            DELETE FROM wallet.mailed_code WHERE ticket_sha256 IN
                (SELECT ticket_sha256 FROM wallet.mailed_code WHERE expires_at < @before FOR UPDATE SKIP LOCKED)
            """,
            connection,
            transaction))
        {
            // What somebody else is forgetting at this moment is left to them.
            await forget.With("before", code.SentAt.AddDays(-1).Utc()).ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO wallet.mailed_code (ticket_sha256, purpose, address, wallet_id, password_hash, code_sha256, sent_at, expires_at)
            SELECT @ticket, @purpose, @address, @wallet::uuid, @password, @code, @sent, @expires
             WHERE (SELECT count(*) FROM wallet.mailed_code WHERE address = @address AND purpose = @purpose AND sent_at > @hour_ago) < @most
            """,
            connection,
            transaction);
        insert
            .With("ticket", Convert.FromHexString(code.TicketSha256))
            .With("purpose", DbNames.Of(code.Purpose))
            .With("address", code.Address)
            .With("wallet", code.WalletId)
            .With("password", code.PasswordHash)
            .With("code", Convert.FromHexString(code.CodeSha256))
            .With("sent", code.SentAt.Utc())
            .With("expires", code.ExpiresAt.Utc())
            .With("hour_ago", code.SentAt.AddHours(-1).Utc())
            .With("most", mostInAnHour);
        var kept = await insert.ExecuteNonQueryAsync(cancellationToken) == 1;
        await transaction.CommitAsync(cancellationToken);
        return kept;
    }

    public async Task<WalletCodeTry?> TryAsync(
        string ticketSha256, string codeSha256, int mostWrong, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE wallet.mailed_code
               SET wrong_tries = wrong_tries + CASE WHEN code_sha256 = @code THEN 0 ELSE 1 END,
                   closed_at = CASE WHEN code_sha256 = @code OR wrong_tries + 1 >= @most THEN @now END
             WHERE ticket_sha256 = @ticket AND closed_at IS NULL AND expires_at > @now
            RETURNING purpose, address, wallet_id, password_hash, code_sha256, sent_at, expires_at, code_sha256 = @code, wrong_tries
            """);
        command
            .With("ticket", Convert.FromHexString(ticketSha256))
            .With("code", Convert.FromHexString(codeSha256))
            .With("most", mostWrong)
            .With("now", now.Utc());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new WalletCodeTry(
                new WalletCode(
                    ticketSha256,
                    DbNames.Parse<WalletCodePurpose>(reader.GetString(0)),
                    reader.GetString(1),
                    await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetGuid(2),
                    await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3),
                    Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(4)),
                    reader.GetFieldValue<DateTimeOffset>(5),
                    reader.GetFieldValue<DateTimeOffset>(6)),
                reader.GetBoolean(7),
                mostWrong - reader.GetInt32(8))
            : null;
    }
}
