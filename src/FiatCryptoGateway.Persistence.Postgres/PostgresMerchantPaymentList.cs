using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Postgres;

/// <summary>
/// A merchant's orders and its payments in crypto as one list, read in one statement. Each kind gives its own latest rows, which an index
/// by merchant and time serves, and the latest of the two together are the answer; refunds and disputes are only looked up for those.
/// </summary>
public sealed class PostgresMerchantPaymentList(NpgsqlDataSource dataSource, AssetCatalog catalog) : IMerchantPaymentList
{
    private const string Orders =
        """
        SELECT o.order_id AS id, 'ORDER' AS kind, o.status, o.created_at, o.customer_id,
               q.source_asset_key AS price_asset, q.source_amount AS price,
               q.source_asset_key AS pays_asset, q.source_amount AS pays,
               q.destination_asset_key AS gets_asset, q.destination_amount AS gets
          FROM gateway.payment_order o
          JOIN gateway.quote q ON q.quote_id = o.quote_id
         WHERE o.client_id = @client
        """;

    // A payment settled in the stablecoin pays the merchant in what the customer paid; one settled in rupees, in the currency of the price.
    private const string CryptoPayments =
        """
        SELECT p.payment_id, 'CRYPTO_PAYMENT', p.status, p.created_at, p.customer_id,
               p.price_asset_key, p.price_amount,
               p.pay_asset_key, p.pay_amount,
               CASE p.settlement_kind WHEN 'STABLECOIN' THEN p.pay_asset_key ELSE p.price_asset_key END, p.settlement_amount
          FROM gateway.crypto_payment p
         WHERE p.client_id = @client
        """;

    private readonly RecordMapper _mapper = new(catalog);

    public async Task<IReadOnlyList<MerchantPaymentSummary>> ListAsync(
        string clientId, MerchantPaymentSearch? search, ListPosition? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            WITH page AS (
                ({Orders} {Conditions("o.order_id", "o.customer_id", "o.created_at", search, after)}
                 ORDER BY o.created_at DESC, o.order_id DESC LIMIT @limit)
                UNION ALL
                ({CryptoPayments} {Conditions("p.payment_id", "p.customer_id", "p.created_at", search, after)}
                 ORDER BY p.created_at DESC, p.payment_id DESC LIMIT @limit)
                ORDER BY created_at DESC, id DESC LIMIT @limit
            )
            SELECT page.id, page.kind, page.status, page.created_at, page.customer_id,
                   page.price_asset, trim_scale(page.price), page.pays_asset, trim_scale(page.pays), page.gets_asset, trim_scale(page.gets),
                   (SELECT trim_scale(sum(r.amount)) FROM gateway.merchant_refund r WHERE r.order_id = page.id),
                   (SELECT d.status FROM gateway.card_dispute d WHERE d.order_id = page.id ORDER BY d.created_at DESC, d.dispute_id DESC LIMIT 1)
              FROM page
             ORDER BY page.created_at DESC, page.id DESC
            """,
            connection);
        command.With("client", clientId).With("limit", limit);
        if (search is not null)
        {
            command.With("find", search.CustomerId);
            if (search.PaymentId is { } paymentId)
            {
                command.With("find_id", paymentId);
            }
        }

        if (after is not null)
        {
            command.With("after_at", after.CreatedAt.Utc()).With("after_id", after.Id);
        }

        var rows = new List<MerchantPaymentSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var status = reader.GetString(2);
            var priceAsset = reader.GetString(5);
            rows.Add(new MerchantPaymentSummary(
                reader.GetGuid(0),
                reader.GetString(1) == "ORDER"
                    ? MerchantPaymentStatus.Of(DbNames.Parse<OrderStatus>(status))
                    : MerchantPaymentStatus.Of(DbNames.Parse<CryptoPaymentStatus>(status)),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetString(4),
                _mapper.Money(reader.GetDecimal(6), priceAsset),
                _mapper.Money(reader.GetDecimal(8), reader.GetString(7)),
                _mapper.Money(reader.GetDecimal(10), reader.GetString(9)),
                await reader.IsDBNullAsync(11, cancellationToken) ? null : _mapper.Money(reader.GetDecimal(11), priceAsset),
                await reader.IsDBNullAsync(12, cancellationToken) ? null : DbNames.Parse<CardDisputeStatus>(reader.GetString(12))));
        }

        return rows.AsReadOnly();
    }

    /// <summary>What narrows one kind's rows. Only column names are put into the statement; what is looked for is always a parameter.</summary>
    private static string Conditions(string id, string customer, string createdAt, MerchantPaymentSearch? search, ListPosition? after)
    {
        var found = search switch
        {
            null => string.Empty,
            { PaymentId: null } => $"AND {customer} = @find",
            _ => $"AND ({customer} = @find OR {id} = @find_id)",
        };
        return after is null ? found : $"{found} AND ({createdAt}, {id}) < (@after_at, @after_id)";
    }
}
