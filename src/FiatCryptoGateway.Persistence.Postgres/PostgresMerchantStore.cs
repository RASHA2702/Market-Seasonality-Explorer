using System.Data;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// The merchants the gateway keeps. A change is saved in one transaction: the account's row is locked and its version checked, the
/// account updated, its invitation, what it signs in with and where its notifications go replaced when they are others, the business it
/// sent inserted or moved on, new keys inserted and newly revoked ones marked, and new history rows appended.
/// </summary>
public sealed class PostgresMerchantStore(NpgsqlDataSource dataSource) : IMerchantStore
{
    private const string DetailColumns =
        "merchant.client_id, merchant.name, merchant.status, merchant.tier, merchant.fee_basis_points, merchant.fixed_fee, " +
        "merchant.minimum_fee, merchant.schedule_mode, merchant.schedule_cut_off, merchant.schedule_delay_days, merchant.opened_at, " +
        "merchant.return_url, merchant.row_version";

    /// <summary>How many columns <see cref="DetailColumns"/> has, for what is read after them.</summary>
    private const int DetailColumnCount = 13;

    private const string BusinessColumns =
        "business.check_id, business.status, business.registration, business.provider, business.reference, business.registered_name, " +
        "business.name_match, business.findings, business.sent_at, business.since";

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
            version = reader.GetInt32(12);
        }

        MerchantInvitation? invitation = null;
        await using (var command = new NpgsqlCommand(
            """
            SELECT invitation_id, token_sha256, created_at, created_by, expires_at
              FROM gateway.merchant_invitation WHERE client_id = @client AND closed_at IS NULL
            """,
            connection))
        {
            command.With("client", clientId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                invitation = new MerchantInvitation(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetFieldValue<DateTimeOffset>(2),
                    reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4));
            }
        }

        var signIn = (await ReadSignInAsync(connection, clientId, cancellationToken))?.SignIn;
        var webhook = await ReadWebhookAsync(connection, clientId, cancellationToken);
        BusinessCheck? business = null;
        await using (var command = new NpgsqlCommand(
            $"SELECT {BusinessColumns} FROM gateway.merchant_business_check AS business WHERE client_id = @client ORDER BY check_number DESC LIMIT 1",
            connection))
        {
            command.With("client", clientId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                business = ReadBusiness(reader, 0);
            }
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

        return Merchant.Restore(details, invitation, signIn, webhook, business, keys, history, version);
    }

    public async Task<IReadOnlyList<MerchantDetails>> FindDetailsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        if (clientIds.Count == 0)
        {
            return [];
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {DetailColumns} FROM gateway.merchant WHERE client_id = ANY(@clients) ORDER BY client_id COLLATE \"C\"", connection);
        command.With("clients", clientIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<MerchantDetails>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(ReadDetails(reader));
        }

        return found.AsReadOnly();
    }

    public async Task<IReadOnlyList<MerchantOverview>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {DetailColumns}, {BusinessColumns}
              FROM gateway.merchant
              LEFT JOIN LATERAL (
                   SELECT * FROM gateway.merchant_business_check AS sent
                    WHERE sent.client_id = merchant.client_id ORDER BY check_number DESC LIMIT 1) AS business ON TRUE
             ORDER BY merchant.opened_at DESC, merchant.client_id COLLATE "C"
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var all = new List<MerchantOverview>();
        while (await reader.ReadAsync(cancellationToken))
        {
            all.Add(new MerchantOverview(ReadDetails(reader), reader.IsDBNull(DetailColumnCount) ? null : ReadBusiness(reader, DetailColumnCount)));
        }

        return all.AsReadOnly();
    }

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
                return_url, opened_at, row_version)
            VALUES (
                @client, @name, @status, @tier, @basis_points, @fixed_fee, @minimum_fee, @mode, @cut_off, @delay_days,
                @return_url, @opened_at, 1)
            """,
            connection,
            transaction))
        {
            BindDetails(insert, merchant.Details).With("opened_at", merchant.Details.OpenedAt.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await WriteRestAsync(connection, transaction, merchant, cancellationToken);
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
                   return_url = @return_url, row_version = row_version + 1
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

        await WriteRestAsync(connection, transaction, merchant, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        merchant.Version++;
    }

    public async Task<MerchantSignInOwner?> FindSignInAsync(string clientId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadSignInAsync(connection, clientId, cancellationToken);
    }

    public async Task<string?> FindInvitedAsync(string tokenSha256, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT client_id FROM gateway.merchant_invitation WHERE token_sha256 = @hash AND closed_at IS NULL", connection);
        return (string?)await command.With("hash", tokenSha256).ExecuteScalarAsync(cancellationToken);
    }

    public async Task<MerchantWebhook?> FindWebhookAsync(string clientId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadWebhookAsync(connection, clientId, cancellationToken);
    }

    public async Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT client_id, FALSE AS of_webhook, sign_in_id, authenticator_key FROM gateway.merchant_sign_in WHERE ended_at IS NULL
            UNION ALL
            SELECT client_id, TRUE, webhook_id, secret FROM gateway.merchant_webhook WHERE ended_at IS NULL
            ORDER BY client_id, of_webhook
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var secrets = new List<KeptSecret>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var clientId = reader.GetString(0);
            var purpose = reader.GetBoolean(1) ? MerchantSecrets.Webhook(clientId) : MerchantSecrets.Authenticator(clientId);
            secrets.Add(new KeptSecret(purpose, reader.GetGuid(2), reader.GetString(3)));
        }

        return secrets.AsReadOnly();
    }

    public async Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // The record is a sign-in or a webhook; no two have the same ID.
        await using var command = new NpgsqlCommand(
            """
            WITH sign_in AS (
                UPDATE gateway.merchant_sign_in SET authenticator_key = @text
                 WHERE sign_in_id = @record AND authenticator_key = @listed RETURNING 1),
            webhook AS (
                UPDATE gateway.merchant_webhook SET secret = @text WHERE webhook_id = @record AND secret = @listed RETURNING 1)
            SELECT EXISTS (SELECT 1 FROM sign_in UNION ALL SELECT 1 FROM webhook)
            """,
            connection);
        command.With("text", text).With("record", secret.RecordId).With("listed", secret.Text);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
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

    private static async Task<MerchantSignInOwner?> ReadSignInAsync(NpgsqlConnection connection, string clientId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT merchant.name, sign_in_id, password_hash, authenticator_key, set_at
              FROM gateway.merchant_sign_in JOIN gateway.merchant USING (client_id)
             WHERE client_id = @client AND ended_at IS NULL
            """,
            connection);
        command.With("client", clientId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new MerchantSignInOwner(
                reader.GetString(0),
                new MerchantSignIn(reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4)))
            : null;
    }

    private static async Task<MerchantWebhook?> ReadWebhookAsync(NpgsqlConnection connection, string clientId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT webhook_id, url, secret, set_at, secret_set_at
              FROM gateway.merchant_webhook WHERE client_id = @client AND ended_at IS NULL
            """,
            connection);
        command.With("client", clientId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new MerchantWebhook(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetFieldValue<DateTimeOffset>(4))
            : null;
    }

    /// <summary>Everything about a merchant besides its account, whose row is already locked.</summary>
    private static async Task WriteRestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Merchant merchant, CancellationToken cancellationToken)
    {
        await ReplaceInvitationAsync(connection, transaction, merchant, cancellationToken);
        await ReplaceSignInAsync(connection, transaction, merchant, cancellationToken);
        await ReplaceWebhookAsync(connection, transaction, merchant, cancellationToken);
        await WriteBusinessAsync(connection, transaction, merchant, cancellationToken);
        await AppendAsync(connection, transaction, merchant, cancellationToken);
    }

    /// <summary>Closes the invitation that is open, unless it is the one the merchant still has, and stores that one if it is new.</summary>
    private static async Task ReplaceInvitationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Merchant merchant, CancellationToken cancellationToken)
    {
        await using (var close = new NpgsqlCommand(
            """
            UPDATE gateway.merchant_invitation SET closed_at = @at
             WHERE client_id = @client AND closed_at IS NULL AND invitation_id IS DISTINCT FROM @kept
            """,
            connection,
            transaction))
        {
            close.With("client", merchant.ClientId).With("kept", merchant.Invitation?.InvitationId).With("at", merchant.History[^1].OccurredAt.Utc());
            await close.ExecuteNonQueryAsync(cancellationToken);
        }

        if (merchant.Invitation is { } invitation)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO gateway.merchant_invitation (invitation_id, client_id, token_sha256, created_at, created_by, expires_at)
                VALUES (@invitation, @client, @hash, @created_at, @created_by, @expires_at)
                ON CONFLICT (invitation_id) DO NOTHING
                """,
                connection,
                transaction);
            insert
                .With("invitation", invitation.InvitationId)
                .With("client", merchant.ClientId)
                .With("hash", invitation.TokenSha256)
                .With("created_at", invitation.CreatedAt.Utc())
                .With("created_by", invitation.CreatedBy)
                .With("expires_at", invitation.ExpiresAt.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Ends what the merchant signed in with and wipes it, unless it still signs in with that, and stores what is new.</summary>
    private static async Task ReplaceSignInAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Merchant merchant, CancellationToken cancellationToken)
    {
        await using (var end = new NpgsqlCommand(
            """
            UPDATE gateway.merchant_sign_in SET ended_at = @at, password_hash = NULL, authenticator_key = NULL
             WHERE client_id = @client AND ended_at IS NULL AND sign_in_id IS DISTINCT FROM @kept
            """,
            connection,
            transaction))
        {
            end.With("client", merchant.ClientId).With("kept", merchant.SignIn?.SignInId).With("at", merchant.History[^1].OccurredAt.Utc());
            await end.ExecuteNonQueryAsync(cancellationToken);
        }

        if (merchant.SignIn is { } signIn)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO gateway.merchant_sign_in (sign_in_id, client_id, password_hash, authenticator_key, set_at)
                VALUES (@sign_in, @client, @password_hash, @authenticator_key, @set_at)
                ON CONFLICT (sign_in_id) DO NOTHING
                """,
                connection,
                transaction);
            insert
                .With("sign_in", signIn.SignInId)
                .With("client", merchant.ClientId)
                .With("password_hash", signIn.PasswordHash)
                .With("authenticator_key", signIn.AuthenticatorKey)
                .With("set_at", signIn.SetAt.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Ends the webhook in force and wipes it, unless it is the one the merchant still has, and stores what is new.</summary>
    private static async Task ReplaceWebhookAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Merchant merchant, CancellationToken cancellationToken)
    {
        await using (var end = new NpgsqlCommand(
            """
            UPDATE gateway.merchant_webhook SET ended_at = @at, url = NULL, secret = NULL
             WHERE client_id = @client AND ended_at IS NULL AND webhook_id IS DISTINCT FROM @kept
            """,
            connection,
            transaction))
        {
            end.With("client", merchant.ClientId).With("kept", merchant.Webhook?.WebhookId).With("at", merchant.History[^1].OccurredAt.Utc());
            await end.ExecuteNonQueryAsync(cancellationToken);
        }

        if (merchant.Webhook is { } webhook)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO gateway.merchant_webhook (webhook_id, client_id, url, secret, set_at, secret_set_at)
                VALUES (@webhook, @client, @url, @secret, @set_at, @secret_set_at)
                ON CONFLICT (webhook_id) DO NOTHING
                """,
                connection,
                transaction);
            insert
                .With("webhook", webhook.WebhookId)
                .With("client", merchant.ClientId)
                .With("url", webhook.Url)
                .With("secret", webhook.Secret)
                .With("set_at", webhook.SetAt.Utc())
                .With("secret_set_at", webhook.SecretSetAt.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Stores the business the merchant sent last if it is new, and otherwise where it stands now if that changed.</summary>
    private static async Task WriteBusinessAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Merchant merchant, CancellationToken cancellationToken)
    {
        if (merchant.Business is not { } business)
        {
            return;
        }

        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.merchant_business_check (
                check_id, client_id, status, registration, provider, reference, registered_name, name_match, findings, sent_at, since)
            SELECT @check, @client, @status, @registration, @provider, @reference, @registered_name, @name_match, @findings, @sent_at, @since
             WHERE NOT EXISTS (SELECT 1 FROM gateway.merchant_business_check WHERE check_id = @check)
            """,
            connection,
            transaction))
        {
            insert
                .With("check", business.CheckId)
                .With("client", merchant.ClientId)
                .With("status", DbNames.Of(business.Status))
                .With("registration", business.Registration)
                .With("provider", business.Provider)
                .With("reference", business.Reference)
                .With("registered_name", business.RegisteredName)
                .With("name_match", DbNames.Of(business.NameMatch))
                .With("findings", business.Findings.Select(DbNames.Of).ToArray())
                .With("sent_at", business.SentAt.Utc())
                .With("since", business.Since.Utc());
            if (await insert.ExecuteNonQueryAsync(cancellationToken) > 0)
            {
                return;
            }
        }

        await using var move = new NpgsqlCommand(
            "UPDATE gateway.merchant_business_check SET status = @status, since = @since WHERE check_id = @check AND status <> @status", connection, transaction);
        move.With("check", business.CheckId).With("status", DbNames.Of(business.Status)).With("since", business.Since.Utc());
        await move.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Inserts the keys and history rows that are not stored yet, and marks the keys revoked since.</summary>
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
            .With("delay_days", details.Schedule.DelayDays)
            .With("return_url", details.ReturnUrl);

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
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetString(11));

    private static BusinessCheck ReadBusiness(NpgsqlDataReader reader, int first) =>
        new(
            reader.GetGuid(first),
            DbNames.Parse<BusinessCheckStatus>(reader.GetString(first + 1)),
            reader.GetString(first + 2),
            reader.GetString(first + 3),
            reader.GetString(first + 4),
            reader.GetString(first + 5),
            DbNames.Parse<NameMatch>(reader.GetString(first + 6)),
            Array.AsReadOnly(Array.ConvertAll(reader.GetFieldValue<string[]>(first + 7), DbNames.Parse<BusinessFinding>)),
            reader.GetFieldValue<DateTimeOffset>(first + 8),
            reader.GetFieldValue<DateTimeOffset>(first + 9));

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
