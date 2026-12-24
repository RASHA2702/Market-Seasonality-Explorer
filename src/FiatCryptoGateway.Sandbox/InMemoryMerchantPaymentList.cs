using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Sandbox;

/// <summary>A merchant's payments from the stores in process memory: its orders and its payments in crypto in one list.</summary>
public sealed class InMemoryMerchantPaymentList(
    InMemoryOrderStore orders, InMemoryCryptoPaymentStore cryptoPayments, IMerchantRefundStore refunds, ICardDisputeStore disputes) : IMerchantPaymentList
{
    public async Task<IReadOnlyList<MerchantPaymentSummary>> ListAsync(
        string clientId, MerchantPaymentSearch? search, ListPosition? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var page = orders.OfMerchant(clientId).Select(Row)
            .Concat(cryptoPayments.OfMerchant(clientId).Select(Row))
            .Where(payment => search is null || search.Matches(payment))
            .Where(payment => after is null || after.IsFollowedBy(payment.CreatedAt, payment.PaymentId))
            .OrderByDescending(payment => payment.CreatedAt)
            .ThenByDescending(payment => payment.PaymentId)
            .Take(limit)
            .ToList();
        for (var index = 0; index < page.Count; index++)
        {
            var refunded = await refunds.ListForOrderAsync(page[index].PaymentId, cancellationToken);
            var disputed = await disputes.ListForOrderAsync(page[index].PaymentId, cancellationToken);
            page[index] = page[index] with
            {
                Refunded = refunded.Count == 0 ? null : new Money(refunded.Sum(refund => refund.Amount.Amount), page[index].Price.Asset),
                Dispute = disputed.Count == 0 ? null : disputed[^1].Status,
            };
        }

        return page;
    }

    private static MerchantPaymentSummary Row(PaymentOrder order) => new(
        order.OrderId,
        MerchantPaymentStatus.Of(order.Status),
        order.CreatedAt,
        order.CustomerId,
        order.Quote.SourceAmount,
        order.Quote.SourceAmount,
        order.Quote.DestinationAmount,
        Refunded: null,
        Dispute: null);

    private static MerchantPaymentSummary Row(CryptoPaymentOrder payment) => new(
        payment.PaymentId,
        MerchantPaymentStatus.Of(payment.Status),
        payment.CreatedAt,
        payment.CustomerId,
        payment.Quote.Price,
        payment.Quote.PayAmount,
        payment.Quote.Settlement.Amount,
        Refunded: null,
        Dispute: null);
}
