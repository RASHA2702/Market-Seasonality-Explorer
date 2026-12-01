using System.Globalization;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain.CryptoPayments;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>A payment for one of the merchant's customers: a price in a fiat currency, paid in one of the accepted stablecoins.</summary>
public sealed record CreateCryptoPaymentRequest(string? PriceCurrency, decimal? PriceAmount, string? PayAsset, string? CustomerId);

/// <summary>
/// A test customer's transfer to a payment's deposit address. All optional: the exact amount, from a made-up wallet, confirmed
/// at once.
/// </summary>
public sealed record SimulateCryptoDepositRequest(decimal? Amount, string? From, bool? Confirmed);

public sealed record SimulateBlocksRequest(int? Blocks);

/// <summary>How the customer's amount splits: the merchant is paid <c>SettlementAmount</c>, in the same asset.</summary>
public sealed record CryptoPaymentTermsResponse(
    string MarketRate, string ServiceFee, string Gst, string NetworkFee, string SettlementAmount, string SettlementAsset);

public sealed record CryptoDepositResponse(string TransactionHash, string Amount, int Confirmations, DateTimeOffset SeenAt);

public sealed record CryptoSettlementResponse(string TransactionHash, string Amount, string DestinationAddress, int Confirmations);

public sealed record CryptoRefundResponse(string TransactionHash, string Amount, string FeeKept);

/// <summary>
/// A payment made in crypto, as its merchant sees it: review, rejection and freezing all appear as <c>OnHold</c> (see
/// <see cref="CryptoPaymentMerchantView"/>), and the paying wallet is not shown. <c>CheckoutUrl</c> is the gateway's hosted
/// page the merchant sends its customer to: it shows what to send and where, and how the payment is getting on. A reviewer
/// gets the full view (<c>fullDetail</c>): the real status and every step, including review, rejection and freezing.
/// </summary>
public sealed record CryptoPaymentResponse(
    Guid PaymentId,
    string Status,
    string CustomerId,
    string PriceCurrency,
    string PriceAmount,
    string PayAsset,
    string PayAmount,
    string Network,
    string DepositAddress,
    DateTimeOffset PayBy,
    Uri CheckoutUrl,
    CryptoPaymentTermsResponse Terms,
    CryptoDepositResponse? Deposit,
    CryptoSettlementResponse? Settlement,
    CryptoRefundResponse? Refund,
    IReadOnlyList<OrderEventResponse> Events)
{
    public static CryptoPaymentResponse From(CryptoPaymentOrder payment, CheckoutLinks links, bool fullDetail = false)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(links);
        IEnumerable<OrderEventResponse> events = fullDetail
            ? payment.Events.Select(e => new OrderEventResponse(e.Sequence, e.From?.ToString(), e.To.ToString(), e.OccurredAt, e.Reason))
            : CryptoPaymentMerchantView.Events(payment).Select(e => new OrderEventResponse(e.Sequence, e.From, e.To, e.OccurredAt, e.Reason));
        var quote = payment.Quote;
        var terms = quote.Settlement as StablecoinTerms
            ?? throw new NotSupportedException("Only payments settled in a stablecoin can be shown yet.");
        return new CryptoPaymentResponse(
            payment.PaymentId,
            fullDetail ? payment.Status.ToString() : CryptoPaymentMerchantView.Status(payment.Status),
            payment.CustomerId,
            quote.Price.Asset.Id.ToString(),
            quote.Price.ToFixedString(),
            quote.PayAmount.Asset.Id.ToString(),
            quote.PayAmount.ToFixedString(),
            quote.PayAmount.Asset.Id.Network ?? string.Empty,
            payment.DepositAddress ?? string.Empty,
            payment.PayBy,
            links.CryptoUrl(payment.PaymentId),
            new CryptoPaymentTermsResponse(
                quote.MarketRate.ToString(CultureInfo.InvariantCulture),
                terms.ServiceFee.ToFixedString(),
                terms.Gst.ToFixedString(),
                terms.NetworkFee.ToFixedString(),
                terms.Amount.ToFixedString(),
                terms.Amount.Asset.Id.ToString()),
            payment.Deposit is { } deposit
                ? new CryptoDepositResponse(deposit.TransactionHash, deposit.Amount.ToFixedString(), deposit.Confirmations, deposit.SeenAt)
                : null,
            payment.SettlementTransfer is { } transfer
                ? new CryptoSettlementResponse(transfer.TransactionHash, transfer.Amount.ToFixedString(), transfer.DestinationAddress, payment.SettlementConfirmations)
                : null,
            payment.Refund is { } refund
                ? new CryptoRefundResponse(refund.TransactionHash, refund.Amount.ToFixedString(), refund.FeeKept.ToFixedString())
                : null,
            [.. events]);
    }
}

/// <summary>A payment in crypto held for a person, as the reviewer sees it, including what merchants never see: the screening reasons and the paying wallet.</summary>
public sealed record CryptoReviewQueueItemResponse(
    Guid PaymentId,
    string Merchant,
    string CustomerId,
    string Status,
    string PriceCurrency,
    string PriceAmount,
    string PayAsset,
    string PayAmount,
    string PivotAmount,
    string? PayingWallet,
    DateTimeOffset HeldSince,
    double WaitingHours,
    bool Overdue,
    IReadOnlyList<string> Reasons,
    string? ReportReference)
{
    public static CryptoReviewQueueItemResponse From(CryptoReviewQueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var payment = item.Payment;
        return new CryptoReviewQueueItemResponse(
            payment.PaymentId,
            payment.ClientId,
            payment.CustomerId,
            payment.Status.ToString(),
            payment.Quote.Price.Asset.Id.ToString(),
            payment.Quote.Price.ToFixedString(),
            payment.Quote.PayAmount.Asset.Id.ToString(),
            payment.Quote.PayAmount.ToFixedString(),
            payment.Quote.PivotAmount.ToString(),
            payment.Deposit?.FromAddress,
            item.HeldSince,
            Math.Round(item.Waiting.TotalHours, 1),
            item.Overdue,
            payment.Compliance?.Reasons ?? [],
            payment.ReportReference);
    }
}

/// <summary>One payment in crypto as the reviewer sees it: the full payment, the paying wallet, every screening decision and every review action.</summary>
public sealed record ReviewCryptoPaymentResponse(
    CryptoPaymentResponse Payment,
    string Merchant,
    string? PayingWallet,
    string? ReportReference,
    IReadOnlyList<ComplianceDecisionResponse> ComplianceHistory,
    IReadOnlyList<ReviewActionResponse> ReviewActions)
{
    public static ReviewCryptoPaymentResponse From(CryptoPaymentOrder payment, CheckoutLinks links)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return new ReviewCryptoPaymentResponse(
            CryptoPaymentResponse.From(payment, links, fullDetail: true),
            payment.ClientId,
            payment.Deposit?.FromAddress,
            payment.ReportReference,
            [.. payment.ComplianceHistory.Select(d => new ComplianceDecisionResponse(d.Outcome.ToString(), d.Reasons, d.Screener, d.DecidedAt))],
            [.. payment.ReviewActions.Select(a => new ReviewActionResponse(a.Sequence, a.Kind.ToString(), a.Reviewer, a.Reason, a.ReportReference, a.OccurredAt))]);
    }
}
