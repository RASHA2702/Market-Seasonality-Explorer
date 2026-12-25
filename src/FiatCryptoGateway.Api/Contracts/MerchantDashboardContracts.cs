using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// One row of a merchant's payments. <c>Kind</c> is <c>Order</c> (paid by card, UPI, netbanking or bank transfer) or <c>CryptoPayment</c>.
/// <c>Status</c> is the merchant's view, as everywhere: a payment being looked at is <c>OnHold</c>, and never why. <c>CustomerPays</c> is
/// the price itself or an amount of crypto, <c>MerchantGets</c> what the merchant gets for it before anything it owes is taken out.
/// <c>Refunded</c> is what the merchant has refunded, refunds not yet confirmed included (null for nothing), and <c>Dispute</c> where the
/// payment's dispute stands (null for none).
/// </summary>
public sealed record MerchantPaymentRowResponse(
    Guid PaymentId,
    string Kind,
    string Status,
    DateTimeOffset CreatedAt,
    string CustomerId,
    AmountResponse Price,
    AmountResponse CustomerPays,
    AmountResponse MerchantGets,
    AmountResponse? Refunded,
    string? Dispute)
{
    public static MerchantPaymentRowResponse From(MerchantPaymentSummary payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return new MerchantPaymentRowResponse(
            payment.PaymentId,
            payment.Status.Kind.ToString(),
            payment.Status.Name,
            payment.CreatedAt,
            payment.CustomerId,
            AmountResponse.From(payment.Price),
            AmountResponse.From(payment.CustomerPays),
            AmountResponse.From(payment.MerchantGets),
            payment.Refunded is { } refunded ? AmountResponse.From(refunded) : null,
            payment.Dispute?.ToString());
    }
}

/// <summary>Part of a merchant's payments, newest first. With <c>HasMore</c>, the ones after the last shown are asked for with <c>before</c>.</summary>
public sealed record MerchantPaymentPageResponse(IReadOnlyList<MerchantPaymentRowResponse> Payments, bool HasMore)
{
    public static MerchantPaymentPageResponse From(MerchantPaymentPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new MerchantPaymentPageResponse([.. page.Payments.Select(MerchantPaymentRowResponse.From)], page.HasMore);
    }
}

/// <summary>Part of a merchant's refunds of all its payments, newest first, continued like <see cref="MerchantPaymentPageResponse"/>.</summary>
public sealed record MerchantRefundPageResponse(IReadOnlyList<RefundResponse> Refunds, bool HasMore)
{
    public static MerchantRefundPageResponse From(MerchantRefundPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new MerchantRefundPageResponse([.. page.Refunds.Select(RefundResponse.From)], page.HasMore);
    }
}

/// <summary>How a customer paid: <c>Card</c>, <c>Upi</c>, <c>Netbanking</c> or <c>BankTransfer</c>, and as much of what they paid with as the merchant sees.</summary>
public sealed record PaidWithResponse(string Method, string Label);

/// <summary>
/// What of a payment can still be refunded now: <c>Left</c> of it, the <c>Most</c> one refund may be, and <c>Until</c> when. With
/// <c>Refusal</c> set it cannot be refunded now, for that reason, and the amounts are null when its merchant does not refund it at all.
/// </summary>
public sealed record RefundableResponse(AmountResponse? Left, AmountResponse? Most, DateTimeOffset? Until, ErrorDetail? Refusal)
{
    public static RefundableResponse From(RefundAllowanceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new RefundableResponse(
            view.Allowance is { } allowance ? AmountResponse.From(allowance.Left) : null,
            view.Allowance is { } most ? AmountResponse.From(most.Most) : null,
            view.Allowance?.Until,
            view.Refusal is { } refusal ? new ErrorDetail(refusal.Code, refusal.Message) : null);
    }
}

/// <summary>
/// One payment of a merchant in full. <c>Order</c> or <c>CryptoPayment</c>, whichever <c>Kind</c> says, is what the merchant's own server
/// reads of it. The rest belongs to an order: its <c>Quote</c> is the price it was made at, which a payment in crypto holds itself, and a
/// payment in crypto has no refunds by its merchant, no disputes, and nothing to refund.
/// </summary>
public sealed record MerchantPaymentResponse(
    string Kind,
    OrderResponse? Order,
    QuoteResponse? Quote,
    CryptoPaymentResponse? CryptoPayment,
    PaidWithResponse? PaidWith,
    IReadOnlyList<RefundResponse> Refunds,
    IReadOnlyList<DisputeResponse> Disputes,
    RefundableResponse? Refundable)
{
    public static MerchantPaymentResponse From(MerchantPaymentDetail detail, CheckoutLinks links) => detail switch
    {
        MerchantOrderDetail order => new MerchantPaymentResponse(
            nameof(MerchantPaymentKind.Order),
            OrderResponse.From(order.Order, links),
            QuoteResponse.From(order.Order.Quote),
            CryptoPayment: null,
            order.PaidWith is { } paid ? new PaidWithResponse(paid.Method.ToString(), paid.Label) : null,
            [.. order.Refunds.Select(RefundResponse.From)],
            [.. order.Disputes.Select(DisputeResponse.From)],
            RefundableResponse.From(order.Refundable)),
        MerchantCryptoPaymentDetail crypto => new MerchantPaymentResponse(
            nameof(MerchantPaymentKind.CryptoPayment),
            Order: null,
            Quote: null,
            CryptoPaymentResponse.From(crypto.Payment, links),
            PaidWith: null,
            Refunds: [],
            Disputes: [],
            Refundable: null),
        _ => throw new NotSupportedException("This kind of payment is not shown to a merchant."),
    };
}
