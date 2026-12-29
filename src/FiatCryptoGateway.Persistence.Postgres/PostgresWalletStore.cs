using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// People's wallets in PostgreSQL. A movement is saved in one transaction with the balance it makes and its entry in the books, and only
/// over the balance it was made from. The database itself refuses a balance below nothing, one that is not what its movements add up to,
/// a movement that is not in the books with its amount, and one of somebody whose money may not move.
/// </summary>
public sealed class PostgresWalletStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : IWalletStore
{
    private const string UniqueViolation = "23505";

    /// <summary>The database's own rule: papers that are not approved, a visa that has ended, or a wallet that is frozen.</summary>
    private const string MoneyMayNotMove = "WA007";

    private const string MovementColumns =
        "movement_id, wallet_id, number, kind, change, asset_key, balance_after, description, request_id, occurred_at";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task AddAsync(
        PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, WalletSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(balances);
        ArgumentNullException.ThrowIfNull(session);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WalletRows.InsertAsync(connection, transaction, wallet, balances, cancellationToken);
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO wallet.session (session_id, token_sha256, wallet_id, opened_at, expires_at, ended_at)
            VALUES (@session, @token, @wallet, @opened, @expires, @ended)
            """,
            connection,
            transaction))
        {
            await insert
                .With("session", session.SessionId)
                .With("token", Convert.FromHexString(session.TokenSha256))
                .With("wallet", session.WalletId)
                .With("opened", session.OpenedAt.Utc())
                .With("expires", session.ExpiresAt.Utc())
                .With("ended", session.EndedAt?.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        foreach (var balance in balances)
        {
            balance.Version = 1;
        }
    }

    public async Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT holder_name, opened_at FROM wallet.wallet WHERE wallet_id = @wallet");
        await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PersonalWallet(
                walletId, await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }

    public async Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT issuer, amount, asset_key, movement_count, row_version
              FROM wallet.balance
             WHERE wallet_id = @wallet
             ORDER BY asset_key COLLATE "C"
            """);
        await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
        var balances = new List<WalletBalance>();
        while (await reader.ReadAsync(cancellationToken))
        {
            balances.Add(WalletBalance.Restore(
                walletId, reader.GetString(0), _mapper.Money(reader.GetDecimal(1), reader.GetString(2)), reader.GetInt32(3), reader.GetInt32(4)));
        }

        return balances;
    }

    public async Task SaveMovementAsync(
        WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(movement);
        ArgumentNullException.ThrowIfNull(entry);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE wallet.balance
               SET amount = @amount, movement_count = @count, row_version = row_version + 1
             WHERE wallet_id = @wallet AND asset_key = @asset AND row_version = @version
            """,
            connection,
            transaction))
        {
            update
                .With("amount", balance.Amount.Amount)
                .With("count", balance.MovementCount)
                .With("wallet", balance.WalletId)
                .With("asset", balance.Amount.Asset.Id.ToString())
                .With("version", balance.Version);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                throw new WalletConcurrencyException();
            }
        }

        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO wallet.movement ({MovementColumns})
            VALUES (@movement, @wallet, @number, @kind, @change, @asset, @after, @description, @request, @at)
            """,
            connection,
            transaction))
        {
            insert
                .With("movement", movement.MovementId)
                .With("wallet", movement.WalletId)
                .With("number", movement.Number)
                .With("kind", DbNames.Of(movement.Kind))
                .With("change", movement.IsIn ? movement.Amount.Amount : -movement.Amount.Amount)
                .With("asset", movement.Amount.Asset.Id.ToString())
                .With("after", movement.BalanceAfter.Amount)
                .With("description", movement.Description)
                .With("request", movement.RequestId)
                .With("at", movement.At.Utc());
            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception is { SqlState: UniqueViolation, ConstraintName: "ux_movement_request" })
            {
                throw new WalletConcurrencyException("A movement was made for the same request in the meantime.", exception);
            }
            catch (PostgresException exception) when (exception.SqlState == MoneyMayNotMove)
            {
                throw new WalletConcurrencyException("The wallet was frozen in the meantime, or its owner's papers no longer let money move.", exception);
            }
        }

        await LedgerRows.InsertAsync(connection, transaction, [entry], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        balance.Version++;
    }

    public async Task<WalletMovement?> FindMovementAsync(Guid walletId, string requestId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {MovementColumns} FROM wallet.movement WHERE wallet_id = @wallet AND request_id = @request");
        await using var reader = await command.With("wallet", walletId).With("request", requestId).ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadMovement(reader) : null;
    }

    public async Task<IReadOnlyList<WalletMovement>> ListMovementsAsync(
        Guid walletId, AssetId currency, int? before, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currency);
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {MovementColumns}
              FROM wallet.movement
             WHERE wallet_id = @wallet AND asset_key = @asset AND number < @before
             ORDER BY number DESC
             LIMIT @limit
            """);
        command
            .With("wallet", walletId)
            .With("asset", currency.ToString())
            .With("before", before ?? int.MaxValue)
            .With("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var movements = new List<WalletMovement>();
        while (await reader.ReadAsync(cancellationToken))
        {
            movements.Add(ReadMovement(reader));
        }

        return movements;
    }

    public async Task<WalletSession?> FindSessionAsync(string tokenSha256, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT session_id, wallet_id, opened_at, expires_at, ended_at FROM wallet.session WHERE token_sha256 = @token");
        await using var reader = await command.With("token", Convert.FromHexString(tokenSha256)).ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new WalletSession(
                reader.GetGuid(0),
                tokenSha256,
                reader.GetGuid(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetFieldValue<DateTimeOffset>(3),
                await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(4))
            : null;
    }

    public async Task EndSessionAsync(Guid sessionId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE wallet.session SET ended_at = @at WHERE session_id = @session AND ended_at IS NULL");
        await command.With("at", at.Utc()).With("session", sessionId).ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken)
    {
        // The books first, by the wallet each line's movement belongs to: none for a line that is no movement's.
        await using var command = dataSource.CreateCommand(
            $"""
            WITH booked AS (
                SELECT m.wallet_id, l.asset_key, sum(CASE l.side WHEN 'CREDIT' THEN l.amount ELSE -l.amount END) AS amount
                  FROM ledger.journal_line l
                  JOIN ledger.journal_entry e USING (entry_id)
                  LEFT JOIN wallet.movement m ON m.movement_id = e.order_id
                 WHERE l.account_code = '{AccountCodes.WalletBalances}'
                 GROUP BY m.wallet_id, l.asset_key)
            SELECT b.wallet_id, b.asset_key, b.amount, coalesce(k.amount, 0), w.opened_at
              FROM wallet.balance b
              JOIN wallet.wallet w USING (wallet_id)
              LEFT JOIN booked k ON k.wallet_id = b.wallet_id AND k.asset_key = b.asset_key
             UNION ALL
            SELECT NULL, asset_key, 0, amount, NULL FROM booked WHERE wallet_id IS NULL AND amount <> 0
             ORDER BY 5 NULLS LAST, 1, 2
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lines = new List<WalletBooksLine>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new WalletBooksLine(
                await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetGuid(0),
                AssetId.Parse(reader.GetString(1)),
                reader.GetDecimal(2),
                reader.GetDecimal(3)));
        }

        return lines;
    }

    private WalletMovement ReadMovement(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            DbNames.Parse<WalletMovementKind>(reader.GetString(3)),
            _mapper.Money(Math.Abs(reader.GetDecimal(4)), reader.GetString(5)),
            _mapper.Money(reader.GetDecimal(6), reader.GetString(5)),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9));
}

/// <summary>Writes a wallet that has just been opened, with its empty balances, in the transaction of whoever opens it.</summary>
internal static class WalletRows
{
    public static async Task InsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PersonalWallet wallet,
        IReadOnlyList<WalletBalance> balances,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(balances);
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO wallet.wallet (wallet_id, holder_name, opened_at) VALUES (@wallet, @holder, @opened)", connection, transaction))
        {
            await insert
                .With("wallet", wallet.WalletId)
                .With("holder", wallet.HolderName)
                .With("opened", wallet.OpenedAt.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var balance in balances)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
                VALUES (@wallet, @asset, @issuer, @amount, @count, 1)
                """,
                connection,
                transaction);
            await insert
                .With("wallet", balance.WalletId)
                .With("asset", balance.Amount.Asset.Id.ToString())
                .With("issuer", balance.Issuer)
                .With("amount", balance.Amount.Amount)
                .With("count", balance.MovementCount)
                .ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
