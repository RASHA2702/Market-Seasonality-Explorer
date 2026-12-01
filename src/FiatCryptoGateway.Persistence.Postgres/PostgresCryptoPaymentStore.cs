using System.Data;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// Payments made in crypto with their history. <see cref="SaveAsync"/> locks the row (<c>SELECT … FOR UPDATE</c>), checks the
/// version loaded earlier, and writes the new state, the new history rows, the journal entries and the merchant notifications
/// the change caused in one transaction.
/// </summary>
public sealed class PostgresCryptoPaymentStore(NpgsqlDataSource dataSource, AssetCatalog catalog) : ICryptoPaymentStore
{
    private static readonly string[] WaitingOnTheGatewayOrTheNetwork =
    [
        DbNames.Of(CryptoPaymentStatus.AwaitingDeposit),
        DbNames.Of(CryptoPaymentStatus.Confirming),
        DbNames.Of(CryptoPaymentStatus.Received),
        DbNames.Of(CryptoPaymentStatus.ReadyToSettle),
        DbNames.Of(CryptoPaymentStatus.SettlementSent),
        DbNames.Of(CryptoPaymentStatus.RefundPending),
    ];

    private readonly RecordMapper _mapper = new(catalog);

    public async Task AddAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var quote = payment.Quote;
        var terms = quote.Settlement as StablecoinTerms
            ?? throw new NotSupportedException("Only payments settled in a stablecoin can be stored yet.");
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.crypto_payment (
                payment_id, client_id, customer_id, merchant_address, status,
                price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
                settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
                price_path, pricing_policy_version, quote_created_at, pay_by,
                deposit_provider, deposit_address, deposit, deposit_transaction_hash,
                settlement_transfer, settlement_transaction_hash, settlement_confirmations, refund,
                created_at, updated_at, row_version)
            VALUES (
                @id, @client, @customer, @merchant_address, @status,
                @price_asset, @price_amount, @pay_asset, @pay_amount, @market_rate,
                'STABLECOIN', @service_fee, @gst_amount, @network_fee, @settlement_amount, @pivot_amount, @pivot_asset,
                @price_path, @policy_version, @quote_created_at, @pay_by,
                @deposit_provider, @deposit_address, @deposit, @deposit_hash,
                @settlement_transfer, @settlement_hash, @settlement_confirmations, @refund,
                @created_at, @updated_at, 0)
            """,
            connection,
            transaction))
        {
            BindState(insert, payment)
                .With("client", payment.ClientId)
                .With("customer", payment.CustomerId)
                .With("merchant_address", payment.MerchantAddress)
                .With("price_asset", quote.Price.Asset.Id.ToString())
                .With("price_amount", quote.Price.Amount)
                .With("pay_asset", quote.PayAmount.Asset.Id.ToString())
                .With("pay_amount", quote.PayAmount.Amount)
                .With("market_rate", quote.MarketRate)
                .With("service_fee", terms.ServiceFee.Amount)
                .With("gst_amount", terms.Gst.Amount)
                .With("network_fee", terms.NetworkFee.Amount)
                .With("settlement_amount", terms.Amount.Amount)
                .With("pivot_amount", quote.PivotAmount.Amount)
                .With("pivot_asset", quote.PivotAmount.Asset.Id.ToString())
                .WithJson("price_path", RecordMapper.Serialize(quote.PricePath))
                .With("policy_version", quote.PricingPolicyVersion)
                .With("quote_created_at", quote.CreatedAt.Utc())
                .With("pay_by", quote.PayBy.Utc())
                .With("created_at", payment.CreatedAt.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertHistoryAsync(connection, transaction, payment, storedEvents: 0, storedDecisions: 0, storedReviews: 0, cancellationToken);
        await OutboxRows.InsertAsync(connection, transaction, CryptoPaymentNotifications.ForNewEvents(payment, storedEvents: 0), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        payment.Version = 0;
    }

    public async Task SaveAsync(CryptoPaymentOrder payment, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(journalEntries);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int storedVersion, storedEvents, storedDecisions, storedReviews;
        await using (var locked = new NpgsqlCommand(
            """
            SELECT row_version,
                   (SELECT coalesce(max(sequence), 0) FROM gateway.crypto_payment_event e WHERE e.payment_id = p.payment_id),
                   (SELECT coalesce(max(sequence), 0) FROM gateway.crypto_payment_compliance_decision d WHERE d.payment_id = p.payment_id),
                   (SELECT coalesce(max(sequence), 0) FROM gateway.crypto_payment_review_action r WHERE r.payment_id = p.payment_id)
              FROM gateway.crypto_payment p
             WHERE p.payment_id = @id
               FOR UPDATE
            """,
            connection,
            transaction))
        {
            locked.With("id", payment.PaymentId);
            await using var reader = await locked.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException($"Payment {payment.PaymentId} was never added.");
            }

            (storedVersion, storedEvents, storedDecisions, storedReviews) =
                (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
        }

        if (storedVersion != payment.Version)
        {
            throw new OrderConcurrencyException(
                $"Payment {payment.PaymentId} is at version {storedVersion} in the database but was loaded at version {payment.Version}.");
        }

        await using (var update = new NpgsqlCommand(
            """
            UPDATE gateway.crypto_payment
               SET status = @status, deposit_provider = @deposit_provider, deposit_address = @deposit_address,
                   deposit = @deposit, deposit_transaction_hash = @deposit_hash,
                   settlement_transfer = @settlement_transfer, settlement_transaction_hash = @settlement_hash,
                   settlement_confirmations = @settlement_confirmations, refund = @refund,
                   updated_at = @updated_at, row_version = row_version + 1
             WHERE payment_id = @id
            """,
            connection,
            transaction))
        {
            await BindState(update, payment).ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertHistoryAsync(connection, transaction, payment, storedEvents, storedDecisions, storedReviews, cancellationToken);
        await LedgerRows.InsertAsync(connection, transaction, journalEntries, cancellationToken);
        await OutboxRows.InsertAsync(connection, transaction, CryptoPaymentNotifications.ForNewEvents(payment, storedEvents), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        payment.Version = storedVersion + 1;
    }

    public async Task<CryptoPaymentOrder?> FindAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // One snapshot for the whole read. A payment and its histories are saved together in one transaction; read statement by statement, a read
        // that overlaps a save by another instance or a worker would see the payment's row from before the save and its history from after it.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);

        string clientId, customerId, merchantAddress, status, priceAsset, payAsset, pivotAsset, policyVersion, pricePath;
        string? depositProvider, depositAddress, deposit, transfer, refund;
        decimal priceAmount, payAmount, marketRate, serviceFee, gst, networkFee, settlementAmount, pivotAmount;
        DateTimeOffset quoteCreatedAt, payBy, createdAt, updatedAt;
        int settlementConfirmations, version;
        await using (var command = new NpgsqlCommand(
            """
            SELECT client_id, customer_id, merchant_address, status,
                   price_asset_key, trim_scale(price_amount), pay_asset_key, trim_scale(pay_amount), market_rate,
                   trim_scale(service_fee), trim_scale(gst_amount), trim_scale(network_fee), trim_scale(settlement_amount),
                   trim_scale(pivot_amount), pivot_asset_key, price_path::text, pricing_policy_version, quote_created_at, pay_by,
                   deposit_provider, deposit_address, deposit::text, settlement_transfer::text, settlement_confirmations, refund::text,
                   created_at, updated_at, row_version
              FROM gateway.crypto_payment
             WHERE payment_id = @id
            """,
            connection))
        {
            command.With("id", paymentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            clientId = reader.GetString(0);
            customerId = reader.GetString(1);
            merchantAddress = reader.GetString(2);
            status = reader.GetString(3);
            priceAsset = reader.GetString(4);
            priceAmount = reader.GetDecimal(5);
            payAsset = reader.GetString(6);
            payAmount = reader.GetDecimal(7);
            marketRate = reader.GetDecimal(8);
            serviceFee = reader.GetDecimal(9);
            gst = reader.GetDecimal(10);
            networkFee = reader.GetDecimal(11);
            settlementAmount = reader.GetDecimal(12);
            pivotAmount = reader.GetDecimal(13);
            pivotAsset = reader.GetString(14);
            pricePath = reader.GetString(15);
            policyVersion = reader.GetString(16);
            quoteCreatedAt = reader.GetFieldValue<DateTimeOffset>(17);
            payBy = reader.GetFieldValue<DateTimeOffset>(18);
            depositProvider = reader.IsDBNull(19) ? null : reader.GetString(19);
            depositAddress = reader.IsDBNull(20) ? null : reader.GetString(20);
            deposit = reader.IsDBNull(21) ? null : reader.GetString(21);
            transfer = reader.IsDBNull(22) ? null : reader.GetString(22);
            settlementConfirmations = reader.GetInt32(23);
            refund = reader.IsDBNull(24) ? null : reader.GetString(24);
            createdAt = reader.GetFieldValue<DateTimeOffset>(25);
            updatedAt = reader.GetFieldValue<DateTimeOffset>(26);
            version = reader.GetInt32(27);
        }

        var events = new List<CryptoPaymentEvent>();
        await using (var command = new NpgsqlCommand(
            "SELECT sequence, from_status, to_status, occurred_at, reason FROM gateway.crypto_payment_event WHERE payment_id = @id ORDER BY sequence",
            connection))
        {
            command.With("id", paymentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new CryptoPaymentEvent(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : DbNames.Parse<CryptoPaymentStatus>(reader.GetString(1)),
                    DbNames.Parse<CryptoPaymentStatus>(reader.GetString(2)),
                    reader.GetFieldValue<DateTimeOffset>(3),
                    reader.GetString(4)));
            }
        }

        var decisions = new List<ComplianceDecision>();
        await using (var command = new NpgsqlCommand(
            "SELECT outcome, reasons::text, screener, decided_at FROM gateway.crypto_payment_compliance_decision WHERE payment_id = @id ORDER BY sequence",
            connection))
        {
            command.With("id", paymentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                decisions.Add(ComplianceRows.Read(reader, paymentId));
            }
        }

        var reviews = new List<ReviewAction>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT sequence, action, reviewer, reason, report_reference, occurred_at
              FROM gateway.crypto_payment_review_action
             WHERE payment_id = @id
             ORDER BY sequence
            """,
            connection))
        {
            command.With("id", paymentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                reviews.Add(new ReviewAction(
                    reader.GetInt32(0),
                    DbNames.Parse<ReviewActionKind>(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        var quote = new CryptoPaymentQuote(
            clientId,
            _mapper.Money(priceAmount, priceAsset),
            _mapper.Money(payAmount, payAsset),
            marketRate,
            new StablecoinTerms(
                _mapper.Money(serviceFee, payAsset),
                _mapper.Money(gst, payAsset),
                _mapper.Money(networkFee, payAsset),
                _mapper.Money(settlementAmount, payAsset)),
            _mapper.Money(pivotAmount, pivotAsset),
            RecordMapper.PricePath(pricePath),
            policyVersion,
            quoteCreatedAt,
            payBy);

        var payment = CryptoPaymentOrder.Restore(
            paymentId,
            clientId,
            customerId,
            quote,
            merchantAddress,
            createdAt,
            updatedAt,
            depositProvider,
            depositAddress,
            _mapper.Deposit(deposit),
            _mapper.Transfer(transfer, paymentId),
            settlementConfirmations,
            _mapper.CryptoRefund(refund, paymentId),
            decisions,
            reviews,
            events,
            version);

        if (DbNames.Of(payment.Status) != status)
        {
            throw new InvalidOperationException($"Payment {paymentId} has status {status} but its history ends at {payment.Status}.");
        }

        return payment;
    }

    public async Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<CryptoPaymentStatus> statuses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT payment_id FROM gateway.crypto_payment WHERE status = ANY(@statuses) ORDER BY updated_at",
            connection);
        command.With("statuses", statuses.Select(DbNames.Of).ToArray());
        return await ReadIdsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> ListActionableAsync(DateTimeOffset expiredSince, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT payment_id
              FROM gateway.crypto_payment
             WHERE status = ANY(@waiting) OR (status = @expired AND pay_by >= @expired_since)
             ORDER BY updated_at
            """,
            connection);
        command
            .With("waiting", WaitingOnTheGatewayOrTheNetwork)
            .With("expired", DbNames.Of(CryptoPaymentStatus.Expired))
            .With("expired_since", expiredSince.Utc());
        return await ReadIdsAsync(command, cancellationToken);
    }

    public async Task<CustomerVolume> GetCustomerVolumeAsync(
        string clientId,
        string customerId,
        AssetId pivotCurrency,
        DateTimeOffset daySince,
        DateTimeOffset monthSince,
        Guid excludeOrderId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pivotCurrency);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(sum(pivot_amount) FILTER (WHERE created_at >= @day_since), 0),
                   coalesce(sum(pivot_amount) FILTER (WHERE created_at >= @month_since), 0)
              FROM gateway.crypto_payment
             WHERE client_id = @client
               AND customer_id = @customer
               AND payment_id <> @exclude
               AND status <> ALL(@uncounted)
               AND pivot_asset_key = @pivot
               AND created_at >= @month_since
            """,
            connection);
        command
            .With("day_since", daySince.Utc())
            .With("month_since", monthSince.Utc())
            .With("client", clientId)
            .With("customer", customerId)
            .With("exclude", excludeOrderId)
            .With("uncounted", new[] { DbNames.Of(CryptoPaymentStatus.Expired), DbNames.Of(CryptoPaymentStatus.Refunded) })
            .With("pivot", pivotCurrency.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new CustomerVolume(reader.GetDecimal(0), reader.GetDecimal(1));
    }

    private static async Task<IReadOnlyList<Guid>> ReadIdsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids.AsReadOnly();
    }

    private static NpgsqlCommand BindState(NpgsqlCommand command, CryptoPaymentOrder payment) =>
        command
            .With("id", payment.PaymentId)
            .With("status", DbNames.Of(payment.Status))
            .With("deposit_provider", payment.DepositProvider)
            .With("deposit_address", payment.DepositAddress)
            .WithJson("deposit", RecordMapper.Serialize(payment.Deposit))
            .With("deposit_hash", payment.Deposit?.TransactionHash)
            .WithJson("settlement_transfer", RecordMapper.Serialize(payment.SettlementTransfer))
            .With("settlement_hash", payment.SettlementTransfer?.TransactionHash)
            .With("settlement_confirmations", payment.SettlementConfirmations)
            .WithJson("refund", RecordMapper.Serialize(payment.Refund))
            .With("updated_at", payment.UpdatedAt.Utc());

    private static async Task InsertHistoryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CryptoPaymentOrder payment,
        int storedEvents,
        int storedDecisions,
        int storedReviews,
        CancellationToken cancellationToken)
    {
        foreach (var step in payment.Events.Where(e => e.Sequence > storedEvents))
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
                VALUES (@payment_id, @sequence, @from_status, @to_status, @occurred_at, @reason)
                """,
                connection,
                transaction);
            command
                .With("payment_id", payment.PaymentId)
                .With("sequence", step.Sequence)
                .With("from_status", step.From is { } from ? DbNames.Of(from) : null)
                .With("to_status", DbNames.Of(step.To))
                .With("occurred_at", step.OccurredAt.Utc())
                .With("reason", step.Reason);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        for (var index = storedDecisions; index < payment.ComplianceHistory.Count; index++)
        {
            var decision = payment.ComplianceHistory[index];
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO gateway.crypto_payment_compliance_decision (payment_id, sequence, outcome, reasons, screener, decided_at)
                VALUES (@payment_id, @sequence, @outcome, @reasons, @screener, @decided_at)
                """,
                connection,
                transaction);
            command
                .With("payment_id", payment.PaymentId)
                .With("sequence", index + 1)
                .With("outcome", DbNames.Of(decision.Outcome))
                .WithJson("reasons", RecordMapper.Serialize(decision.Reasons))
                .With("screener", decision.Screener)
                .With("decided_at", decision.DecidedAt.Utc());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var review in payment.ReviewActions.Where(action => action.Sequence > storedReviews))
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
                VALUES (@payment_id, @sequence, @action, @reviewer, @reason, @report_reference, @occurred_at)
                """,
                connection,
                transaction);
            command
                .With("payment_id", payment.PaymentId)
                .With("sequence", review.Sequence)
                .With("action", DbNames.Of(review.Kind))
                .With("reviewer", review.Reviewer)
                .With("reason", review.Reason)
                .With("report_reference", review.ReportReference)
                .With("occurred_at", review.OccurredAt.Utc());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
