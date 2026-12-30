using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// The money people add with cards, in PostgreSQL. A step is saved only over the version it was made from, in one transaction with its entry
/// in the books and, when the money goes into the wallet, with the movement that puts it there. The database itself refuses a step that is
/// left out or taken back, a second card under way for one wallet, and books that say something else than what happened.
/// </summary>
public sealed class PostgresTopUpStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : ITopUpStore
{
    private const string Columns =
        "top_up_id, wallet_id, asset_key, amount, fee, tax, market_rate, rate, card_asset_key, charged, offered_at, held_until, status, since, " +
        $"{TopUpRows.CardColumns}, started_at, answer_by, rail_reference, tries_left, taken_at, movement_id, reason, row_version";

    private const string UnderWay = "status IN ('STARTED', 'AWAITING_CODE', 'APPROVED', 'TAKEN')";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task<TopUp?> FindAsync(Guid topUpId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM wallet.top_up WHERE top_up_id = @id");
        return (await ListAsync(command.With("id", topUpId), cancellationToken)).SingleOrDefault();
    }

    public async Task<TopUp?> FindUnderWayAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM wallet.top_up WHERE wallet_id = @wallet AND {UnderWay}");
        return (await ListAsync(command.With("wallet", walletId), cancellationToken)).SingleOrDefault();
    }

    public async Task<TopUp> OfferAsync(TopUp offer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var cost = offer.Cost;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var forget = new NpgsqlCommand(
            "DELETE FROM wallet.top_up WHERE wallet_id = @wallet AND status = 'OFFERED'", connection, transaction))
        {
            await forget.With("wallet", offer.WalletId).ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO wallet.top_up (
                top_up_id, wallet_id, asset_key, amount, fee, tax, market_rate, rate, card_asset_key, charged, offered_at, held_until,
                status, since, row_version)
            VALUES (@id, @wallet, @asset, @amount, @fee, @tax, @market, @rate, @card_asset, @charged, @offered, @held, @status, @since, 1)
            """,
            connection,
            transaction))
        {
            insert
                .With("id", offer.TopUpId)
                .With("wallet", offer.WalletId)
                .With("asset", cost.Amount.Asset.Id.ToString())
                .With("amount", cost.Amount.Amount)
                .With("fee", cost.Fee.Amount)
                .With("tax", cost.Tax.Amount)
                .With("market", cost.MarketRate)
                .With("rate", cost.Rate)
                .With("card_asset", cost.Charged.Asset.Id.ToString())
                .With("charged", cost.Charged.Amount)
                .With("offered", offer.OfferedAt.Utc())
                .With("held", offer.HeldUntil.Utc())
                .With("status", DbNames.Of(offer.Status))
                .With("since", offer.Since.Utc());
            await ExecuteAsync(insert, "uq_top_up_offer", cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return offer with { Version = 1 };
    }

    public async Task<TopUp> SaveAsync(TopUp topUp, JournalEntry? entry, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var kept = await UpdateAsync(connection, transaction, topUp, cancellationToken);
        if (entry is not null)
        {
            await LedgerRows.InsertAsync(connection, transaction, [entry], cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return kept;
    }

    public async Task<TopUp> SaveAddedAsync(
        TopUp topUp, WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(balance);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WalletRows.InsertMovementsAsync(connection, transaction, balance, [(movement, entry)], cancellationToken);
        var kept = await UpdateAsync(connection, transaction, topUp, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        balance.Version++;
        return kept;
    }

    public async Task<TopUpActivity> ReadActivityAsync(
        Guid walletId, Asset currency, DateTimeOffset triesSince, DateTimeOffset addedSince, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currency);
        await using var command = dataSource.CreateCommand(
            """
            SELECT count(*) FILTER (WHERE started_at > @tries_since),
                   coalesce(sum(amount) FILTER (
                       WHERE started_at >= @added_since AND asset_key = @asset AND status IN ('APPROVED', 'TAKEN', 'ADDED')), 0)
              FROM wallet.top_up
             WHERE wallet_id = @wallet AND started_at >= least(@tries_since, @added_since)
            """);
        command
            .With("wallet", walletId)
            .With("asset", currency.Id.ToString())
            .With("tries_since", triesSince.Utc())
            .With("added_since", addedSince.Utc());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new TopUpActivity(checked((int)reader.GetInt64(0)), new Money(reader.GetDecimal(1), currency));
    }

    public async Task<IReadOnlyList<TopUp>> ListUnansweredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {Columns}
              FROM wallet.top_up
             WHERE status IN ('STARTED', 'AWAITING_CODE') AND answer_by <= @now
             ORDER BY since, top_up_id
             LIMIT @limit
            """);
        return await ListAsync(command.With("now", now.Utc()).With("limit", limit), cancellationToken);
    }

    public async Task<IReadOnlyList<TopUp>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {Columns}
              FROM wallet.top_up
             WHERE status IN ('APPROVED', 'TAKEN', 'RETURNING') AND since <= @stuck_since
             ORDER BY since, top_up_id
             LIMIT @limit
            """);
        return await ListAsync(command.With("stuck_since", stuckSince.Utc()).With("limit", limit), cancellationToken);
    }

    public async Task<IReadOnlyList<TopUp>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {Columns}
              FROM wallet.top_up
             WHERE wallet_id = @wallet AND started_at IS NOT NULL
             ORDER BY started_at DESC, top_up_id
             LIMIT @limit
            """);
        return await ListAsync(command.With("wallet", walletId).With("limit", limit), cancellationToken);
    }

    /// <summary>Saves the step over the version it was made from. What was offered never changes, so only what can is written.</summary>
    private static async Task<TopUp> UpdateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, TopUp topUp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        var card = topUp.Card;
        await using var update = new NpgsqlCommand(
            """
            UPDATE wallet.top_up
               SET status = @status, since = @since, card_label = @label, card_brand = @brand, card_last4 = @last4, card_country = @country,
                   started_at = @started, answer_by = @answer_by, rail_reference = @reference, tries_left = @tries, taken_at = @taken,
                   movement_id = @movement, reason = @reason, row_version = row_version + 1
             WHERE top_up_id = @id AND row_version = @version
            """,
            connection,
            transaction);
        update
            .With("status", DbNames.Of(topUp.Status))
            .With("since", topUp.Since.Utc())
            .With("label", card?.Instrument.Label)
            .With("brand", card?.Instrument.Brand)
            .With("last4", card?.Instrument.Last4)
            .With("country", card?.Instrument.IssuerCountry)
            .With("started", card?.StartedAt.Utc())
            .With("answer_by", card?.AnswerBy.Utc())
            .With("reference", card?.RailReference)
            .With("tries", card?.TriesLeft)
            .With("taken", card?.TakenAt?.Utc())
            .With("movement", topUp.MovementId)
            .With("reason", topUp.Reason)
            .With("id", topUp.TopUpId)
            .With("version", topUp.Version);
        return await ExecuteAsync(update, "uq_top_up_under_way", cancellationToken) == 1
            ? topUp with { Version = topUp.Version + 1 }
            : throw new WalletConcurrencyException();
    }

    /// <summary>Runs it. Another copy of the gateway may have been first with an offer, or a card, for the same wallet.</summary>
    private static async Task<int> ExecuteAsync(NpgsqlCommand command, string onePerWallet, CancellationToken cancellationToken)
    {
        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == onePerWallet)
        {
            throw new WalletConcurrencyException("Something else was done with a card for this wallet in the meantime.", exception);
        }
    }

    private async Task<IReadOnlyList<TopUp>> ListAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var topUps = new List<TopUp>();
        while (await reader.ReadAsync(cancellationToken))
        {
            topUps.Add(Read(reader));
        }

        return topUps;
    }

    private TopUp Read(NpgsqlDataReader reader)
    {
        var (own, cards) = (_mapper.Asset(reader.GetString(2)), _mapper.Asset(reader.GetString(8)));
        var cost = new TopUpCost(
            new Money(reader.GetDecimal(3), own),
            new Money(reader.GetDecimal(4), own),
            new Money(reader.GetDecimal(5), own),
            reader.GetDecimal(6),
            reader.GetDecimal(7),
            new Money(reader.GetDecimal(9), cards));
        var card = reader.IsDBNull(14)
            ? null
            : new TopUpCard(
                TopUpRows.ReadCard(reader, 14),
                At(18)!.Value,
                At(19)!.Value,
                Text(20),
                reader.IsDBNull(21) ? null : reader.GetInt32(21),
                At(22));
        return new TopUp(
            reader.GetGuid(0),
            reader.GetGuid(1),
            cost,
            At(10)!.Value,
            At(11)!.Value,
            DbNames.Parse<TopUpStatus>(reader.GetString(12)),
            At(13)!.Value,
            card,
            reader.IsDBNull(23) ? null : reader.GetGuid(23),
            Text(24),
            reader.GetInt32(25));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

        DateTimeOffset? At(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
    }
}

/// <summary>How the card that paid into a wallet is kept with what it paid: as it is shown to its owner, never its number.</summary>
internal static class TopUpRows
{
    public const string CardColumns = "card_label, card_brand, card_last4, card_country";

    /// <summary>The card in <see cref="CardColumns"/>, which begin at this column.</summary>
    public static PaymentInstrument ReadCard(NpgsqlDataReader reader, int first)
    {
        return new PaymentInstrument(PaymentMethod.Card, reader.GetString(first), Text(first + 1), Text(first + 2), Text(first + 3));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }
}
