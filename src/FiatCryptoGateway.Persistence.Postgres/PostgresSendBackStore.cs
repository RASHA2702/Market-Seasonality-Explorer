using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// The money that goes from wallets back to cards, in PostgreSQL. A step is saved only over the version it was made from, and all that somebody
/// agreed to leaves the wallet in one transaction, with its movements and their entries in the books. The database itself refuses a step that is
/// left out or taken back, a card that would get more than it paid, and books that say something else than what happened.
/// </summary>
public sealed class PostgresSendBackStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : ISendBackStore
{
    private const string Select =
        $"""
        SELECT back.send_back_id, back.offer_id, back.wallet_id, back.top_up_id, back.asset_key, back.amount, back.market_rate, back.rate,
               back.card_asset_key, back.returned, back.offered_at, back.held_until, back.status, back.since, back.movement_id, back.row_version,
               paid.rail_reference, {TopUpRows.CardColumns}
          FROM wallet.send_back AS back
          JOIN wallet.top_up AS paid ON paid.top_up_id = back.top_up_id
        """;

    /// <summary>The one that paid last first. Offers are read in the order in which they were made from the charges.</summary>
    private const string LastPaidFirst = "paid.since DESC, paid.top_up_id";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task<IReadOnlyList<CardCharge>> ListChargesAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT paid.top_up_id, paid.asset_key, paid.amount - coalesce(sent.amount, 0), paid.card_asset_key,
                   paid.charged - coalesce(sent.returned, 0), paid.rail_reference, {TopUpRows.CardColumns}
              FROM wallet.top_up AS paid
              LEFT JOIN LATERAL (
                  SELECT sum(amount) AS amount, sum(returned) AS returned
                    FROM wallet.send_back
                   WHERE top_up_id = paid.top_up_id AND status <> 'OFFERED') AS sent ON TRUE
             WHERE paid.wallet_id = @wallet AND paid.status = 'ADDED'
               AND paid.amount > coalesce(sent.amount, 0) AND paid.charged > coalesce(sent.returned, 0)
             ORDER BY {LastPaidFirst}
            """);
        await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
        var charges = new List<CardCharge>();
        while (await reader.ReadAsync(cancellationToken))
        {
            charges.Add(new CardCharge(
                reader.GetGuid(0),
                TopUpRows.ReadCard(reader, 6),
                reader.GetString(5),
                _mapper.Money(reader.GetDecimal(2), reader.GetString(1)),
                _mapper.Money(reader.GetDecimal(4), reader.GetString(3))));
        }

        return charges;
    }

    public async Task<IReadOnlyList<SendBack>> OfferAsync(IReadOnlyList<SendBack> parts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parts);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var forget = new NpgsqlCommand(
            "DELETE FROM wallet.send_back WHERE wallet_id = @wallet AND status = 'OFFERED'", connection, transaction))
        {
            await forget.With("wallet", parts[0].WalletId).ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var part in parts)
        {
            await InsertAsync(connection, transaction, part, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return [.. parts.Select(part => part with { Version = 1 })];
    }

    public async Task<IReadOnlyList<SendBack>> ListAsync(Guid offerId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"{Select} WHERE back.offer_id = @offer ORDER BY {LastPaidFirst}");
        return await ListAsync(command.With("offer", offerId), cancellationToken);
    }

    public async Task<SendBack?> FindAsync(Guid sendBackId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"{Select} WHERE back.send_back_id = @id");
        return (await ListAsync(command.With("id", sendBackId), cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<SendBack>> SaveTakenOutAsync(
        WalletBalance balance, IReadOnlyList<MoneyTakenOut> parts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(parts);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WalletRows.InsertMovementsAsync(
            connection, transaction, balance, [.. parts.Select(part => (part.Movement, part.Entry))], cancellationToken);
        var kept = new List<SendBack>();
        foreach (var part in parts)
        {
            kept.Add(await UpdateAsync(connection, transaction, part.SendBack, cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        balance.Version++;
        return kept;
    }

    public async Task<SendBack> SaveReturnedAsync(SendBack sendBack, JournalEntry entry, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var kept = await UpdateAsync(connection, transaction, sendBack, cancellationToken);
        await LedgerRows.InsertAsync(connection, transaction, [entry], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return kept;
    }

    public async Task<IReadOnlyList<SendBack>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"{Select} WHERE back.status = 'RETURNING' AND back.since <= @stuck_since ORDER BY back.since, back.send_back_id LIMIT @limit");
        return await ListAsync(command.With("stuck_since", stuckSince.Utc()).With("limit", limit), cancellationToken);
    }

    public async Task<IReadOnlyList<SendBack>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            {Select}
             WHERE back.wallet_id = @wallet AND back.status <> 'OFFERED'
             ORDER BY back.offered_at DESC, {LastPaidFirst}
             LIMIT @limit
            """);
        return await ListAsync(command.With("wallet", walletId).With("limit", limit), cancellationToken);
    }

    private static async Task InsertAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SendBack part, CancellationToken cancellationToken)
    {
        var cost = part.Cost;
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO wallet.send_back (
                send_back_id, offer_id, wallet_id, top_up_id, asset_key, amount, market_rate, rate, card_asset_key, returned, offered_at,
                held_until, status, since, row_version)
            VALUES (@id, @offer, @wallet, @top_up, @asset, @amount, @market, @rate, @card_asset, @returned, @offered, @held, @status, @since, 1)
            """,
            connection,
            transaction);
        insert
            .With("id", part.SendBackId)
            .With("offer", part.OfferId)
            .With("wallet", part.WalletId)
            .With("top_up", part.TopUpId)
            .With("asset", cost.Amount.Asset.Id.ToString())
            .With("amount", cost.Amount.Amount)
            .With("market", cost.MarketRate)
            .With("rate", cost.Rate)
            .With("card_asset", cost.Returned.Asset.Id.ToString())
            .With("returned", cost.Returned.Amount)
            .With("offered", part.OfferedAt.Utc())
            .With("held", part.HeldUntil.Utc())
            .With("status", DbNames.Of(part.Status))
            .With("since", part.Since.Utc());
        try
        {
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (
            exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_send_back_offer" })
        {
            // Another copy of the gateway was asked for the same wallet at the same moment, and was first.
            throw new WalletConcurrencyException("Something else was offered for this card in the meantime.", exception);
        }
    }

    /// <summary>Saves the step over the version it was made from. What was offered never changes, so only what can is written.</summary>
    private static async Task<SendBack> UpdateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SendBack sendBack, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sendBack);
        await using var update = new NpgsqlCommand(
            """
            UPDATE wallet.send_back
               SET status = @status, since = @since, movement_id = @movement, row_version = row_version + 1
             WHERE send_back_id = @id AND row_version = @version
            """,
            connection,
            transaction);
        update
            .With("status", DbNames.Of(sendBack.Status))
            .With("since", sendBack.Since.Utc())
            .With("movement", sendBack.MovementId)
            .With("id", sendBack.SendBackId)
            .With("version", sendBack.Version);
        return await update.ExecuteNonQueryAsync(cancellationToken) == 1
            ? sendBack with { Version = sendBack.Version + 1 }
            : throw new WalletConcurrencyException();
    }

    private async Task<IReadOnlyList<SendBack>> ListAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sendBacks = new List<SendBack>();
        while (await reader.ReadAsync(cancellationToken))
        {
            sendBacks.Add(new SendBack(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                TopUpRows.ReadCard(reader, 17),
                reader.GetString(16),
                new SendBackCost(
                    _mapper.Money(reader.GetDecimal(5), reader.GetString(4)),
                    reader.GetDecimal(6),
                    reader.GetDecimal(7),
                    _mapper.Money(reader.GetDecimal(9), reader.GetString(8))),
                reader.GetFieldValue<DateTimeOffset>(10),
                reader.GetFieldValue<DateTimeOffset>(11),
                DbNames.Parse<SendBackStatus>(reader.GetString(12)),
                reader.GetFieldValue<DateTimeOffset>(13),
                reader.GetFieldValue<Guid?>(14),
                reader.GetInt32(15)));
        }

        return sendBacks;
    }
}
