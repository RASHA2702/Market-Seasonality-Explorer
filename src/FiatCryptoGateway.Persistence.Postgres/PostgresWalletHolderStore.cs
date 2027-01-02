using System.Data;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// The people with a wallet, in PostgreSQL. Someone who signs up is kept in one transaction with their wallet and its balances. So is a
/// change: the person's row is changed unless somebody else changed it since it was read, new papers are added, those that staff decided
/// about are moved on, phones are added and forgotten, and what is new in the history is appended. The database itself refuses to move money
/// that may not be moved.
/// </summary>
public sealed class PostgresWalletHolderStore(NpgsqlDataSource dataSource) : IWalletHolderStore
{
    private const string UniqueViolation = "23505";

    private const string SignInColumns = "wallet_id, address, password_hash, sign_outs";

    private const string OverviewColumns =
        "holder.wallet_id, holder.address, holder.signed_up_at, holder.frozen_by_holder_at, holder.frozen_by_staff_at, " +
        "wallet.money_may_go_back(holder.wallet_id), " + PapersColumns;

    /// <summary>Where the columns of the papers begin in <see cref="OverviewColumns"/>.</summary>
    private const int PapersInOverview = 6;

    private const string PapersColumns =
        "papers.check_id, papers.status, papers.passport, papers.visa, papers.provider, papers.reference, papers.person_reference, " +
        "papers.person_name, papers.nationality, papers.visa_until, papers.findings, papers.sent_at, papers.since";

    public async Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read: a person, their papers and their history are saved together in one transaction.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        WalletSignIn signIn;
        DateTimeOffset signedUpAt;
        DateTimeOffset? frozenByHolderAt, frozenByStaffAt;
        WalletPin? pin;
        int version;
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT {SignInColumns}, signed_up_at, frozen_by_holder_at, frozen_by_staff_at, row_version, pin, pin_chosen_at, wrong_pins, pin_blocked_at
              FROM wallet.holder WHERE wallet_id = @wallet
            """,
            connection))
        {
            await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            signIn = ReadSignIn(reader);
            signedUpAt = reader.GetFieldValue<DateTimeOffset>(4);
            (frozenByHolderAt, frozenByStaffAt) = (reader.GetFieldValue<DateTimeOffset?>(5), reader.GetFieldValue<DateTimeOffset?>(6));
            version = reader.GetInt32(7);
            pin = await reader.IsDBNullAsync(8, cancellationToken)
                ? null
                : new WalletPin(
                    reader.GetString(8), reader.GetFieldValue<DateTimeOffset>(9), reader.GetInt32(10), reader.GetFieldValue<DateTimeOffset?>(11));
        }

        var phones = new List<RememberedPhone>();
        await using (var command = new NpgsqlCommand(
            "SELECT phone_id, secret_sha256, remembered_at FROM wallet.phone WHERE wallet_id = @wallet ORDER BY phone_number", connection))
        {
            await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                phones.Add(new RememberedPhone(
                    reader.GetGuid(0), Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(1)), reader.GetFieldValue<DateTimeOffset>(2)));
            }
        }

        var papers = new List<PersonCheck>();
        await using (var command = new NpgsqlCommand(
            $"SELECT {PapersColumns} FROM wallet.person_check AS papers WHERE wallet_id = @wallet ORDER BY check_number", connection))
        {
            await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                papers.Add(ReadPapers(reader, 0));
            }
        }

        var history = new List<WalletHolderAction>();
        await using (var command = new NpgsqlCommand(
            "SELECT sequence, action, reviewer, reason, check_id, occurred_at FROM wallet.holder_action WHERE wallet_id = @wallet ORDER BY sequence",
            connection))
        {
            await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                history.Add(new WalletHolderAction(
                    reader.GetInt32(0),
                    DbNames.Parse<WalletHolderActionKind>(reader.GetString(1)),
                    await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2),
                    await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3),
                    reader.GetFieldValue<Guid?>(4),
                    reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        return WalletHolder.Restore(signIn, signedUpAt, frozenByHolderAt, frozenByStaffAt, pin, phones, papers, history, version);
    }

    public Task<WalletSignIn?> FindSignInAsync(Guid walletId, CancellationToken cancellationToken) =>
        FindSignInAsync("wallet_id = @value", walletId, cancellationToken);

    public Task<WalletSignIn?> FindSignInAsync(string address, CancellationToken cancellationToken) =>
        FindSignInAsync("address = @value", address, cancellationToken);

    public Task<WalletSignIn?> FindSignInByPhoneAsync(string secretSha256, CancellationToken cancellationToken) =>
        FindSignInAsync(
            "wallet_id = (SELECT wallet_id FROM wallet.phone WHERE secret_sha256 = @value)", Convert.FromHexString(secretSha256), cancellationToken);

    public async Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT wallet_id, pin FROM wallet.holder WHERE pin IS NOT NULL ORDER BY wallet_id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var secrets = new List<KeptSecret>();
        while (await reader.ReadAsync(cancellationToken))
        {
            secrets.Add(new KeptSecret(WalletSecrets.Pin(reader.GetGuid(0)), reader.GetGuid(0), reader.GetString(1)));
        }

        return secrets.AsReadOnly();
    }

    public async Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        await using var command = dataSource.CreateCommand(
            "UPDATE wallet.holder SET pin = @text, row_version = row_version + 1 WHERE wallet_id = @wallet AND pin = @listed");
        command.With("text", text).With("wallet", secret.RecordId).With("listed", secret.Text);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<WalletStanding?> FindStandingAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT papers.visa_until, holder.frozen_by_holder_at, holder.frozen_by_staff_at, wallet.money_may_go_back(holder.wallet_id)
              FROM wallet.holder AS holder
              LEFT JOIN wallet.person_check AS papers ON papers.wallet_id = holder.wallet_id AND papers.status = 'APPROVED'
             WHERE holder.wallet_id = @wallet
            """);
        await using var reader = await command.With("wallet", walletId).ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new WalletStanding(
                reader.GetFieldValue<DateOnly?>(0),
                reader.GetFieldValue<DateTimeOffset?>(1),
                reader.GetFieldValue<DateTimeOffset?>(2),
                reader.GetBoolean(3))
            : null;
    }

    public Task<IReadOnlyList<WalletHolderOverview>> ListWaitingAsync(CancellationToken cancellationToken) =>
        ListAsync(
            $"""
            SELECT {OverviewColumns}
              FROM wallet.holder AS holder
              JOIN wallet.person_check AS papers ON papers.wallet_id = holder.wallet_id AND papers.status = 'UNDER_REVIEW'
             ORDER BY papers.sent_at, holder.wallet_id
            """,
            limit: null,
            cancellationToken);

    public Task<IReadOnlyList<WalletHolderOverview>> ListLatestAsync(int limit, CancellationToken cancellationToken) =>
        ListAsync(
            $"""
            SELECT {OverviewColumns}
              FROM (SELECT * FROM wallet.holder ORDER BY signed_up_at DESC, wallet_id LIMIT @limit) AS holder
              LEFT JOIN LATERAL (
                  SELECT * FROM wallet.person_check WHERE wallet_id = holder.wallet_id ORDER BY check_number DESC LIMIT 1) AS papers ON TRUE
             ORDER BY holder.signed_up_at DESC, holder.wallet_id
            """,
            limit,
            cancellationToken);

    public async Task<bool> AddAsync(
        WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(balances);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WalletRows.InsertAsync(connection, transaction, wallet, balances, cancellationToken);
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO wallet.holder (
                wallet_id, address, password_hash, signed_up_at, frozen_by_holder_at, frozen_by_staff_at, sign_outs, pin, pin_chosen_at, wrong_pins,
                pin_blocked_at, row_version)
            VALUES (@wallet, @address, @password, @at, @by_holder, @by_staff, @sign_outs, @pin, @pin_chosen, @wrong_pins, @pin_blocked, 1)
            """,
            connection,
            transaction))
        {
            BindWhatChanges(insert, holder)
                .With("address", holder.SignIn.Address)
                .With("password", holder.SignIn.PasswordHash)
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

        await WriteTheRestAsync(connection, transaction, holder, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        holder.Version = 1;
        foreach (var balance in balances)
        {
            balance.Version = 1;
        }

        return true;
    }

    public async Task<Guid?> SaveAsync(WalletHolder holder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            // This row first, so that a movement that is being saved is finished before anything changes, and the next one sees the change.
            await using (var update = new NpgsqlCommand(
                """
                UPDATE wallet.holder
                   SET frozen_by_holder_at = @by_holder, frozen_by_staff_at = @by_staff, sign_outs = @sign_outs, pin = @pin,
                       pin_chosen_at = @pin_chosen, wrong_pins = @wrong_pins, pin_blocked_at = @pin_blocked, row_version = row_version + 1
                 WHERE wallet_id = @wallet AND row_version = @version
                """,
                connection,
                transaction))
            {
                BindWhatChanges(update, holder).With("version", holder.Version);
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    throw new WalletConcurrencyException();
                }
            }

            try
            {
                await WriteTheRestAsync(connection, transaction, holder, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                holder.Version++;
                return null;
            }
            catch (PostgresException exception) when (exception is { SqlState: UniqueViolation, ConstraintName: "uq_person_check_person" })
            {
                // The person has another approved wallet. Everything written here goes with the transaction.
            }
        }

        await using var find = new NpgsqlCommand(
            "SELECT wallet_id FROM wallet.person_check WHERE provider = @provider AND person_reference = @person AND status = 'APPROVED'", connection);
        find.With("provider", holder.LatestPapers!.Provider).With("person", holder.LatestPapers.PersonReference);
        return (Guid?)await find.ExecuteScalarAsync(cancellationToken) ?? throw new WalletConcurrencyException(); // it was taken back since
    }

    private static NpgsqlCommand BindWhatChanges(NpgsqlCommand command, WalletHolder holder) =>
        command
            .With("wallet", holder.WalletId)
            .With("by_holder", holder.FrozenByHolderAt?.Utc())
            .With("by_staff", holder.FrozenByStaffAt?.Utc())
            .With("sign_outs", holder.SignIn.SignOuts)
            .With("pin", holder.Pin?.Kept)
            .With("pin_chosen", holder.Pin?.ChosenAt.Utc())
            .With("wrong_pins", holder.Pin?.WrongTries ?? 0)
            .With("pin_blocked", holder.Pin?.BlockedAt?.Utc());

    /// <summary>
    /// The phones, the papers and the history. Oldest papers first: those whose visa has ended have to make way before others can wait. Nothing of
    /// the history is ever written again.
    /// </summary>
    private static async Task WriteTheRestAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, WalletHolder holder, CancellationToken cancellationToken)
    {
        await using (var forget = new NpgsqlCommand(
            "DELETE FROM wallet.phone WHERE wallet_id = @wallet AND phone_id <> ALL (@remembered)", connection, transaction))
        {
            await forget
                .With("wallet", holder.WalletId)
                .With("remembered", holder.Phones.Select(phone => phone.PhoneId).ToArray())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var phone in holder.Phones)
        {
            await using var remember = new NpgsqlCommand(
                """
                INSERT INTO wallet.phone (phone_id, wallet_id, secret_sha256, remembered_at)
                SELECT @phone, @wallet, @secret, @at WHERE NOT EXISTS (SELECT 1 FROM wallet.phone WHERE phone_id = @phone)
                """,
                connection,
                transaction);
            await remember
                .With("phone", phone.PhoneId)
                .With("wallet", holder.WalletId)
                .With("secret", Convert.FromHexString(phone.SecretSha256))
                .With("at", phone.RememberedAt.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var papers in holder.Papers)
        {
            await using var write = new NpgsqlCommand(
                """
                UPDATE wallet.person_check SET status = @status, since = @since WHERE check_id = @check AND status <> @status;
                INSERT INTO wallet.person_check (
                    check_id, wallet_id, status, passport, visa, provider, reference, person_reference, person_name, nationality, visa_until,
                    findings, sent_at, since)
                SELECT @check, @wallet, @status, @passport, @visa, @provider, @reference, @person, @name, @nationality, @until, @findings, @sent, @since
                 WHERE NOT EXISTS (SELECT 1 FROM wallet.person_check WHERE check_id = @check);
                """,
                connection,
                transaction);
            await write
                .With("check", papers.CheckId)
                .With("wallet", holder.WalletId)
                .With("status", DbNames.Of(papers.Status))
                .With("passport", papers.Passport)
                .With("visa", papers.Visa)
                .With("provider", papers.Provider)
                .With("reference", papers.Reference)
                .With("person", papers.PersonReference)
                .With("name", papers.Name)
                .With("nationality", papers.Nationality)
                .With("until", papers.VisaUntil)
                .With("findings", papers.Findings.Select(DbNames.Of).ToArray())
                .With("sent", papers.SentAt.Utc())
                .With("since", papers.Since.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }

        await using var count = new NpgsqlCommand(
            "SELECT count(*)::int FROM wallet.holder_action WHERE wallet_id = @wallet", connection, transaction);
        var written = (int)(await count.With("wallet", holder.WalletId).ExecuteScalarAsync(cancellationToken))!;
        foreach (var action in holder.History.Skip(written))
        {
            await using var append = new NpgsqlCommand(
                """
                INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
                VALUES (@wallet, @sequence, @action, @reviewer, @reason, @check, @at)
                """,
                connection,
                transaction);
            await append
                .With("wallet", holder.WalletId)
                .With("sequence", action.Sequence)
                .With("action", DbNames.Of(action.Kind))
                .With("reviewer", action.Reviewer)
                .With("reason", action.Reason)
                .With("check", action.CheckId)
                .With("at", action.OccurredAt.Utc())
                .ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static WalletSignIn ReadSignIn(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3));

    private static PersonCheck ReadPapers(NpgsqlDataReader reader, int first) =>
        new(
            reader.GetGuid(first),
            DbNames.Parse<PersonCheckStatus>(reader.GetString(first + 1)),
            reader.GetString(first + 2),
            reader.GetString(first + 3),
            reader.GetString(first + 4),
            reader.GetString(first + 5),
            reader.GetString(first + 6),
            reader.GetString(first + 7),
            reader.GetString(first + 8),
            reader.GetFieldValue<DateOnly>(first + 9),
            [.. reader.GetFieldValue<string[]>(first + 10).Select(DbNames.Parse<PersonFinding>)],
            reader.GetFieldValue<DateTimeOffset>(first + 11),
            reader.GetFieldValue<DateTimeOffset>(first + 12));

    private async Task<WalletSignIn?> FindSignInAsync(string condition, object value, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"SELECT {SignInColumns} FROM wallet.holder WHERE {condition}");
        await using var reader = await command.With("value", value).ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSignIn(reader) : null;
    }

    private async Task<IReadOnlyList<WalletHolderOverview>> ListAsync(string query, int? limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(query);
        if (limit is not null)
        {
            command.With("limit", limit);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var people = new List<WalletHolderOverview>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var papers = await reader.IsDBNullAsync(PapersInOverview, cancellationToken) ? null : ReadPapers(reader, PapersInOverview);
            people.Add(new WalletHolderOverview(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                new WalletStanding(
                    papers is { Status: PersonCheckStatus.Approved } ? papers.VisaUntil : null,
                    reader.GetFieldValue<DateTimeOffset?>(3),
                    reader.GetFieldValue<DateTimeOffset?>(4),
                    reader.GetBoolean(5)),
                papers));
        }

        return people.AsReadOnly();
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
