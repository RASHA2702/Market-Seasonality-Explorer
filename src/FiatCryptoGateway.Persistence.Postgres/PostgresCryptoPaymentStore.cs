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
/// version loaded earlier, and writes the new state, the new history rows (the payouts sent for a merchant paid in rupees
/// included), the journal entries and the merchant notifications the change caused in one transaction.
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
        DbNames.Of(CryptoPaymentStatus.Sold),
        DbNames.Of(CryptoPaymentStatus.PayoutInitiated),
        DbNames.Of(CryptoPaymentStatus.PayoutFailed),                // looked at again when its retry is due
    ];

    private const string Stablecoin = "STABLECOIN";
    private const string Rupees = "RUPEES";

    private readonly RecordMapper _mapper = new(catalog);

    public async Task AddAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var quote = payment.Quote;
        var terms = SettlementColumns.Of(quote.Settlement);
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO gateway.crypto_payment (
                payment_id, client_id, customer_id, merchant_address, status,
                price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
                settlement_kind, service_fee, gst_amount, network_fee, settlement_amount,
                spread, payout_fee, payout_rail, payout_destination_id, pivot_amount, pivot_asset_key,
                price_path, pricing_policy_version, quote_created_at, pay_by,
                deposit_provider, deposit_address, deposit, deposit_transaction_hash,
                settlement_transfer, settlement_transaction_hash, settlement_confirmations, refund,
                sale_provider, sale_execution_id, sale_proceeds, sale_rate, sold_at,
                created_at, updated_at, row_version)
            VALUES (
                @id, @client, @customer, @merchant_address, @status,
                @price_asset, @price_amount, @pay_asset, @pay_amount, @market_rate,
                @settlement_kind, @service_fee, @gst_amount, @network_fee, @settlement_amount,
                @spread, @payout_fee, @payout_rail, @payout_destination, @pivot_amount, @pivot_asset,
                @price_path, @policy_version, @quote_created_at, @pay_by,
                @deposit_provider, @deposit_address, @deposit, @deposit_hash,
                @settlement_transfer, @settlement_hash, @settlement_confirmations, @refund,
                @sale_provider, @sale_execution_id, @sale_proceeds, @sale_rate, @sold_at,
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
                .With("settlement_kind", terms.Kind)
                .With("service_fee", terms.ServiceFee)
                .With("gst_amount", terms.Gst)
                .With("network_fee", terms.NetworkFee)
                .With("settlement_amount", terms.Amount)
                .With("spread", terms.Spread)
                .With("payout_fee", terms.PayoutFee)
                .With("payout_rail", terms.Rail)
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
        await SavePayoutsAsync(connection, transaction, payment, storedPayouts: 0, cancellationToken);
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

        int storedVersion, storedEvents, storedDecisions, storedReviews, storedPayouts;
        await using (var locked = new NpgsqlCommand(
            """
            SELECT row_version,
                   (SELECT coalesce(max(sequence), 0) FROM gateway.crypto_payment_event e WHERE e.payment_id = p.payment_id),
                   (SELECT coalesce(max(sequence), 0) FROM gateway.crypto_payment_compliance_decision d WHERE d.payment_id = p.payment_id),
                   (SELECT coalesce(max(sequence), 0) FROM gateway.crypto_payment_review_action r WHERE r.payment_id = p.payment_id),
                   (SELECT count(*)::int FROM gateway.crypto_payment_payout o WHERE o.payment_id = p.payment_id)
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

            (storedVersion, storedEvents, storedDecisions, storedReviews, storedPayouts) =
                (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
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
                   sale_provider = @sale_provider, sale_execution_id = @sale_execution_id, sale_proceeds = @sale_proceeds,
                   sale_rate = @sale_rate, sold_at = @sold_at, payout_destination_id = @payout_destination,
                   settlement_due_at = @settlement_due_at, set_off = @set_off, updated_at = @updated_at, row_version = row_version + 1
             WHERE payment_id = @id
            """,
            connection,
            transaction))
        {
            await BindState(update, payment).ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertHistoryAsync(connection, transaction, payment, storedEvents, storedDecisions, storedReviews, cancellationToken);
        await SavePayoutsAsync(connection, transaction, payment, storedPayouts, cancellationToken);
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

        string clientId, customerId, merchantAddress, status, priceAsset, payAsset, pivotAsset, policyVersion, pricePath, settlementKind;
        string? depositProvider, depositAddress, deposit, transfer, refund, rail, saleProvider, saleExecutionId, setOff;
        decimal priceAmount, payAmount, marketRate, serviceFee, gst, networkFee, settlementAmount, pivotAmount;
        decimal? spread, payoutFee, saleProceeds, saleRate;
        DateTimeOffset quoteCreatedAt, payBy, createdAt, updatedAt;
        DateTimeOffset? soldAt, settlementDueAt;
        Guid? destinationId;
        int settlementConfirmations, version;
        await using (var command = new NpgsqlCommand(
            """
            SELECT client_id, customer_id, merchant_address, status,
                   price_asset_key, trim_scale(price_amount), pay_asset_key, trim_scale(pay_amount), market_rate,
                   trim_scale(service_fee), trim_scale(gst_amount), trim_scale(network_fee), trim_scale(settlement_amount),
                   trim_scale(pivot_amount), pivot_asset_key, price_path::text, pricing_policy_version, quote_created_at, pay_by,
                   deposit_provider, deposit_address, deposit::text, settlement_transfer::text, settlement_confirmations, refund::text,
                   created_at, updated_at, row_version,
                   settlement_kind, trim_scale(spread), trim_scale(payout_fee), payout_rail, payout_destination_id,
                   sale_provider, sale_execution_id, trim_scale(sale_proceeds), sale_rate, sold_at, settlement_due_at, set_off::text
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
            settlementKind = reader.GetString(28);
            spread = reader.IsDBNull(29) ? null : reader.GetDecimal(29);
            payoutFee = reader.IsDBNull(30) ? null : reader.GetDecimal(30);
            rail = reader.IsDBNull(31) ? null : reader.GetString(31);
            destinationId = reader.IsDBNull(32) ? null : reader.GetGuid(32);
            saleProvider = reader.IsDBNull(33) ? null : reader.GetString(33);
            saleExecutionId = reader.IsDBNull(34) ? null : reader.GetString(34);
            saleProceeds = reader.IsDBNull(35) ? null : reader.GetDecimal(35);
            saleRate = reader.IsDBNull(36) ? null : reader.GetDecimal(36);
            soldAt = reader.IsDBNull(37) ? null : reader.GetFieldValue<DateTimeOffset>(37);
            settlementDueAt = reader.IsDBNull(38) ? null : reader.GetFieldValue<DateTimeOffset>(38);
            setOff = reader.IsDBNull(39) ? null : reader.GetString(39);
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

        var payouts = new List<RupeePayout>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT attempt, provider, reference, rail, trim_scale(amount), trim_scale(network_fee_paid), destination_label, initiated_at, completed_at
              FROM gateway.crypto_payment_payout
             WHERE payment_id = @id
             ORDER BY attempt
            """,
            connection))
        {
            command.With("id", paymentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                payouts.Add(new RupeePayout(
                    reader.GetString(1),
                    reader.GetString(2),
                    paymentId,
                    DbNames.Parse<PayoutRail>(reader.GetString(3)),
                    _mapper.Money(reader.GetDecimal(4), priceAsset),
                    _mapper.Money(reader.GetDecimal(5), priceAsset),
                    reader.GetString(6),
                    reader.GetFieldValue<DateTimeOffset>(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }

        // A merchant paid in rupees is paid in the price's currency: every rupee figure is in it.
        SettlementTerms terms = settlementKind switch
        {
            Stablecoin => new StablecoinTerms(
                _mapper.Money(serviceFee, payAsset),
                _mapper.Money(gst, payAsset),
                _mapper.Money(networkFee, payAsset),
                _mapper.Money(settlementAmount, payAsset)),
            Rupees => new RupeeTerms(
                _mapper.Money(spread!.Value, priceAsset),
                _mapper.Money(serviceFee, priceAsset),
                _mapper.Money(gst, priceAsset),
                _mapper.Money(payoutFee!.Value, priceAsset),
                _mapper.Money(settlementAmount, priceAsset),
                DbNames.Parse<PayoutRail>(rail!)),
            _ => throw new InvalidOperationException($"Payment {paymentId} is settled in a way this gateway does not know: {settlementKind}."),
        };

        var quote = new CryptoPaymentQuote(
            clientId,
            _mapper.Money(priceAmount, priceAsset),
            _mapper.Money(payAmount, payAsset),
            marketRate,
            terms,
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
            version,
            _mapper.SetOff(setOff),
            destinationId,
            saleExecutionId is null
                ? null
                : new CryptoSale(saleProvider!, saleExecutionId, paymentId, quote.PayAmount, _mapper.Money(saleProceeds!.Value, priceAsset), saleRate!.Value, soldAt!.Value),
            payouts,
            settlementDueAt);

        if (DbNames.Of(payment.Status) != status)
        {
            throw new InvalidOperationException($"Payment {paymentId} has status {status} but its history ends at {payment.Status}.");
        }

        if (payment.PayoutAttempts != payouts.Count)
        {
            throw new InvalidOperationException($"Payment {paymentId} has {payouts.Count} payouts stored but its history sends {payment.PayoutAttempts}.");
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
            .With("sale_provider", payment.Sale?.Provider)
            .With("sale_execution_id", payment.Sale?.ExecutionId)
            .With("sale_proceeds", payment.Sale?.Proceeds.Amount)
            .With("sale_rate", payment.Sale?.Rate)
            .With("sold_at", payment.Sale?.ExecutedAt.Utc())
            .With("payout_destination", payment.PayoutDestinationId)          // changes only when a person sends a payout elsewhere
            .With("settlement_due_at", payment.SettlementDueAt?.Utc())        // set once, when the payment is first ready to be paid
            .WithJson("set_off", RecordMapper.Serialize(payment.SetOff))      // decided once, when the merchant falls due to be paid
            .With("updated_at", payment.UpdatedAt.Utc());

    /// <summary>
    /// Adds the payouts sent since the payment was loaded, and the confirmation of the latest stored one if it came since (a
    /// confirmation already stored is left as it is). A payout is never edited otherwise: the database refuses it.
    /// </summary>
    private static async Task SavePayoutsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CryptoPaymentOrder payment,
        int storedPayouts,
        CancellationToken cancellationToken)
    {
        if (storedPayouts > 0 && payment.Payouts[storedPayouts - 1].CompletedAt is { } completedAt)
        {
            await using var confirm = new NpgsqlCommand(
                """
                UPDATE gateway.crypto_payment_payout SET completed_at = @completed_at
                 WHERE payment_id = @payment_id AND attempt = @attempt AND completed_at IS NULL
                """,
                connection,
                transaction);
            confirm
                .With("payment_id", payment.PaymentId)
                .With("attempt", storedPayouts)
                .With("completed_at", completedAt.Utc());
            await confirm.ExecuteNonQueryAsync(cancellationToken);
        }

        for (var index = storedPayouts; index < payment.Payouts.Count; index++)
        {
            var payout = payment.Payouts[index];
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO gateway.crypto_payment_payout (
                    payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at, completed_at)
                VALUES (@payment_id, @attempt, @provider, @reference, @rail, @amount, @network_fee_paid, @label, @initiated_at, @completed_at)
                """,
                connection,
                transaction);
            insert
                .With("payment_id", payment.PaymentId)
                .With("attempt", index + 1)
                .With("provider", payout.Provider)
                .With("reference", payout.Reference)
                .With("rail", DbNames.Of(payout.Rail))
                .With("amount", payout.Amount.Amount)
                .With("network_fee_paid", payout.NetworkFeePaid.Amount)
                .With("label", payout.DestinationLabel)
                .With("initiated_at", payout.InitiatedAt.Utc())
                .With("completed_at", payout.CompletedAt?.Utc());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>How each kind of settlement is written: the stablecoin's figures, or the rupees' with their network.</summary>
    private sealed record SettlementColumns(
        string Kind, decimal ServiceFee, decimal Gst, decimal NetworkFee, decimal Amount, decimal? Spread, decimal? PayoutFee, string? Rail)
    {
        public static SettlementColumns Of(SettlementTerms settlement) => settlement switch
        {
            StablecoinTerms terms => new(Stablecoin, terms.ServiceFee.Amount, terms.Gst.Amount, terms.NetworkFee.Amount, terms.Amount.Amount, null, null, null),
            RupeeTerms terms => new(
                Rupees, terms.ServiceFee.Amount, terms.Gst.Amount, 0m, terms.Amount.Amount, terms.Spread.Amount, terms.PayoutFee.Amount, DbNames.Of(terms.Rail)),
            _ => throw new NotSupportedException("A payment settled this way cannot be stored."),
        };
    }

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
