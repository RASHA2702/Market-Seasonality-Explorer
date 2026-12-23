using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>The two kinds of payment a merchant has.</summary>
public enum MerchantPaymentKind
{
    /// <summary>An order its customer pays by card, UPI, netbanking or bank transfer.</summary>
    Order,

    /// <summary>A payment its customer makes in crypto.</summary>
    CryptoPayment,
}

/// <summary>
/// Where a payment stands, in the words its merchant may see. It is only ever made through the merchant's view of a status, so no list
/// of payments can show why one is on hold (which could tip the customer off).
/// </summary>
public sealed record MerchantPaymentStatus
{
    private MerchantPaymentStatus(MerchantPaymentKind kind, string name)
    {
        Kind = kind;
        Name = name;
    }

    public MerchantPaymentKind Kind { get; }

    public string Name { get; }

    public static MerchantPaymentStatus Of(OrderStatus status) => new(MerchantPaymentKind.Order, MerchantView.Status(status));

    public static MerchantPaymentStatus Of(CryptoPaymentStatus status) =>
        new(MerchantPaymentKind.CryptoPayment, CryptoPaymentMerchantView.Status(status));
}

/// <summary>
/// One row of a merchant's payments: the price, what the customer pays for it (the price itself, or an amount of crypto), what the merchant
/// gets for it (before anything it owes is taken out), what of it the merchant has refunded, refunds not yet confirmed included (null for
/// nothing), and where its dispute stands (null when the customer's bank has not disputed it).
/// </summary>
public sealed record MerchantPaymentSummary(
    Guid PaymentId,
    MerchantPaymentStatus Status,
    DateTimeOffset CreatedAt,
    string CustomerId,
    Money Price,
    Money CustomerPays,
    Money MerchantGets,
    Money? Refunded,
    CardDisputeStatus? Dispute);

/// <summary>What a merchant looks for among its payments: those of one customer, or the one payment with this ID.</summary>
public sealed record MerchantPaymentSearch
{
    /// <summary>As long as a customer ID may be.</summary>
    public const int MaxLength = 128;

    private MerchantPaymentSearch(string customerId, Guid? paymentId)
    {
        CustomerId = customerId;
        PaymentId = paymentId;
    }

    public string CustomerId { get; }

    /// <summary>Null when what was typed cannot be a payment's ID.</summary>
    public Guid? PaymentId { get; }

    /// <summary>The search for <paramref name="text"/>, which may be either kind of ID. Null, so no search, when it is blank.</summary>
    public static MerchantPaymentSearch? Of(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var typed = text.Trim();
        if (typed.Length > MaxLength || typed.Any(char.IsControl))
        {
            throw new GatewayRuleException("INVALID_REQUEST", $"find is the ID of a payment or of a customer, at most {MaxLength} characters long.");
        }

        return new MerchantPaymentSearch(typed, Guid.TryParse(typed, out var id) ? id : null);
    }

    public bool Matches(MerchantPaymentSummary payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return payment.PaymentId == PaymentId || string.Equals(payment.CustomerId, CustomerId, StringComparison.Ordinal);
    }
}

/// <summary>A merchant's orders and its payments in crypto as one list.</summary>
public interface IMerchantPaymentList
{
    /// <summary>
    /// The merchant's latest <paramref name="limit"/> payments, newest first: only those <paramref name="search"/> finds when it is given,
    /// and only those that come after <paramref name="after"/> when that is given.
    /// </summary>
    Task<IReadOnlyList<MerchantPaymentSummary>> ListAsync(
        string clientId, MerchantPaymentSearch? search, ListPosition? after, int limit, CancellationToken cancellationToken);
}

/// <summary>Part of a merchant's list of payments, and whether more follow it.</summary>
public sealed record MerchantPaymentPage(IReadOnlyList<MerchantPaymentSummary> Payments, bool HasMore);

/// <summary>How a customer paid an order, as its merchant may see it (<see cref="PaymentInstrument.MerchantLabel"/>).</summary>
public sealed record MerchantPaidWith(PaymentMethod Method, string Label);

/// <summary>One payment of a merchant with everything the merchant may see of it.</summary>
public abstract record MerchantPaymentDetail;

/// <summary>
/// An order: how it was paid (null before it is, and when the gateway's own processor did not take the payment), its refunds and disputes,
/// and what of it can still be refunded.
/// </summary>
public sealed record MerchantOrderDetail(
    PaymentOrder Order,
    MerchantPaidWith? PaidWith,
    IReadOnlyList<MerchantRefund> Refunds,
    IReadOnlyList<CardDispute> Disputes,
    RefundAllowanceView Refundable) : MerchantPaymentDetail;

/// <summary>A payment in crypto. Its merchant does not refund it and no card network disputes it, so it has neither.</summary>
public sealed record MerchantCryptoPaymentDetail(CryptoPaymentOrder Payment) : MerchantPaymentDetail;

/// <summary>What a merchant reads about its payments on its own page: all of them in one list, and one of them in full.</summary>
public sealed class MerchantPaymentService(
    IMerchantPaymentList payments,
    IOrderStore orders,
    ICryptoPaymentStore cryptoPayments,
    IPaymentAttemptStore attempts,
    IMerchantRefundStore refunds,
    ICardDisputeStore disputes,
    MerchantRefundService refunding)
{
    public const int DefaultLimit = 25;

    public const int MaxLimit = 100;

    /// <summary>
    /// The merchant's payments, newest first, <paramref name="limit"/> at a time (25 unless asked, 1 to 100). <paramref name="find"/> is
    /// the ID of a payment or of a customer. <paramref name="before"/> is the ID of the last payment shown: the ones after it follow.
    /// </summary>
    public async Task<MerchantPaymentPage> ListAsync(string clientId, string? find, Guid? before, int? limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var search = MerchantPaymentSearch.Of(find);
        var after = before is { } shown
            ? await PositionOfAsync(clientId, shown, cancellationToken) ?? throw new GatewayRuleException("INVALID_REQUEST", "before is the ID of a payment of yours.")
            : null;
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var rows = await payments.ListAsync(clientId, search, after, size + 1, cancellationToken); // one more, to know whether any follow
        return new MerchantPaymentPage([.. rows.Take(size)], rows.Count > size);
    }

    /// <summary>One payment, whichever kind it is. Another merchant's is not found, like one that does not exist.</summary>
    public async Task<MerchantPaymentDetail> GetAsync(string clientId, Guid paymentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (await FindOrderAsync(clientId, paymentId, cancellationToken) is { } order)
        {
            var paid = await attempts.FindCapturedForOrderAsync(paymentId, cancellationToken);
            return new MerchantOrderDetail(
                order,
                paid is null ? null : new MerchantPaidWith(paid.Instrument.Method, paid.Instrument.MerchantLabel),
                await refunds.ListForOrderAsync(paymentId, cancellationToken),
                await disputes.ListForOrderAsync(paymentId, cancellationToken),
                await refunding.GetAllowanceAsync(clientId, paymentId, cancellationToken));
        }

        return await FindCryptoPaymentAsync(clientId, paymentId, cancellationToken) is { } payment
            ? new MerchantCryptoPaymentDetail(payment)
            : throw new ResourceNotFoundException("PAYMENT_NOT_FOUND", "The payment does not exist.");
    }

    private async Task<ListPosition?> PositionOfAsync(string clientId, Guid paymentId, CancellationToken cancellationToken) =>
        await FindOrderAsync(clientId, paymentId, cancellationToken) is { } order ? new ListPosition(order.CreatedAt, paymentId)
        : await FindCryptoPaymentAsync(clientId, paymentId, cancellationToken) is { } payment ? new ListPosition(payment.CreatedAt, paymentId)
        : null;

    private async Task<PaymentOrder?> FindOrderAsync(string clientId, Guid orderId, CancellationToken cancellationToken) =>
        await orders.FindAsync(orderId, cancellationToken) is { } order && string.Equals(order.ClientId, clientId, StringComparison.Ordinal) ? order : null;

    private async Task<CryptoPaymentOrder?> FindCryptoPaymentAsync(string clientId, Guid paymentId, CancellationToken cancellationToken) =>
        await cryptoPayments.FindAsync(paymentId, cancellationToken) is { } payment && string.Equals(payment.ClientId, clientId, StringComparison.Ordinal)
            ? payment
            : null;
}
