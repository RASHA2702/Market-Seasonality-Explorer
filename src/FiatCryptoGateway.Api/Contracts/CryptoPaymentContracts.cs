using System.Globalization;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain.CryptoPayments;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// A payment for one of the merchant's customers: a price in a fiat currency, paid in one of the accepted stablecoins.
/// <c>SettleIn</c> says how the merchant is paid: left out, in that stablecoin, to its settlement wallet; <c>INR</c>, in rupees, to its
/// bank account or UPI address (the price must then be in rupees).
/// </summary>
public sealed record CreateCryptoPaymentRequest(string? PriceCurrency, decimal? PriceAmount, string? PayAsset, string? CustomerId, string? SettleIn = null);

/// <summary>
/// A test customer's transfer to a payment's deposit address. All optional: the exact amount, from a made-up wallet, confirmed
/// at once.
/// </summary>
public sealed record SimulateCryptoDepositRequest(decimal? Amount, string? From, bool? Confirmed);

public sealed record SimulateBlocksRequest(int? Blocks);

/// <summary>
/// How the payment splits, fixed when it was created. Paid in the stablecoin: what the customer sends is the fee, the GST on it, the
/// network fee and <c>SettlementAmount</c>, all in that stablecoin. Paid in rupees: the price is the spread, the fee, the GST on it,
/// the payout network's charge (<c>PayoutFee</c>) and <c>SettlementAmount</c>, all in rupees, paid out over <c>PayoutNetwork</c>
/// (<c>UPI</c>, <c>IMPS</c>, <c>NEFT</c> or <c>RTGS</c>); there is no network fee.
/// </summary>
public sealed record CryptoPaymentTermsResponse(
    string MarketRate,
    string ServiceFee,
    string Gst,
    string? NetworkFee,
    string SettlementAmount,
    string SettlementAsset,
    string? Spread = null,
    string? PayoutFee = null,
    string? PayoutNetwork = null)
{
    public static CryptoPaymentTermsResponse From(CryptoPaymentQuote quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        var rate = quote.MarketRate.ToString(CultureInfo.InvariantCulture);
        return quote.Settlement switch
        {
            StablecoinTerms terms => new(
                rate, terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.NetworkFee.ToFixedString(), terms.Amount.ToFixedString(),
                terms.Amount.Asset.Id.ToString()),
            RupeeTerms terms => new(
                rate, terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), null, terms.Amount.ToFixedString(), terms.Amount.Asset.Id.ToString(),
                terms.Spread.ToFixedString(), terms.PayoutFee.ToFixedString(), CryptoPayoutResponse.NetworkName(terms.Rail)),
            _ => throw new NotSupportedException("A payment settled this way cannot be shown."),
        };
    }
}

/// <summary>
/// The latest payout of a merchant paid in rupees: the network, the amount, where it went (masked, as the payout destination shows
/// it), the network's own reference for it (a UTR, for example, to find it on a bank statement), how many times it has been sent,
/// and when the network confirmed it. What the gateway's partners charged it is not the merchant's: its charge is in the terms.
/// </summary>
public sealed record CryptoPayoutResponse(
    string Network, string Amount, string Destination, string Reference, int Attempts, DateTimeOffset SentAt, DateTimeOffset? CompletedAt)
{
    public static CryptoPayoutResponse? From(CryptoPaymentOrder payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return payment.Payout is { } payout
            ? new CryptoPayoutResponse(
                NetworkName(payout.Rail), payout.Amount.ToFixedString(), payout.DestinationLabel, payout.Reference, payment.PayoutAttempts,
                payout.InitiatedAt, payout.CompletedAt)
            : null;
    }

    /// <summary>A payout network as banks write it: UPI, IMPS, NEFT or RTGS.</summary>
    public static string NetworkName(PayoutRail rail) => rail.ToString().ToUpperInvariant();
}

public sealed record CryptoDepositResponse(string TransactionHash, string Amount, int Confirmations, DateTimeOffset SeenAt);

public sealed record CryptoSettlementResponse(string TransactionHash, string Amount, string DestinationAddress, int Confirmations);

public sealed record CryptoRefundResponse(string TransactionHash, string Amount, string FeeKept);

/// <summary>
/// A payment made in crypto, as its merchant sees it: review, rejection and freezing all appear as <c>OnHold</c> (see
/// <see cref="CryptoPaymentMerchantView"/>), and the paying wallet is not shown. <c>CheckoutUrl</c> is the gateway's hosted
/// page the merchant sends its customer to: it shows what to send and where, and how the payment is getting on. A merchant paid
/// in rupees sees the payout destination the payment is paid into and, once sent, the payout; one paid in the stablecoin sees the
/// transfer to its wallet (<c>Settlement</c>). A reviewer gets the full view (<c>fullDetail</c>): the real status and every step,
/// including review, rejection and freezing.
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
    IReadOnlyList<OrderEventResponse> Events,
    Guid? PayoutDestinationId = null,
    CryptoPayoutResponse? Payout = null)
{
    public static CryptoPaymentResponse From(CryptoPaymentOrder payment, CheckoutLinks links, bool fullDetail = false)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(links);
        IEnumerable<OrderEventResponse> events = fullDetail
            ? payment.Events.Select(e => new OrderEventResponse(e.Sequence, e.From?.ToString(), e.To.ToString(), e.OccurredAt, e.Reason))
            : CryptoPaymentMerchantView.Events(payment).Select(e => new OrderEventResponse(e.Sequence, e.From, e.To, e.OccurredAt, e.Reason));
        var quote = payment.Quote;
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
            CryptoPaymentTermsResponse.From(quote),
            payment.Deposit is { } deposit
                ? new CryptoDepositResponse(deposit.TransactionHash, deposit.Amount.ToFixedString(), deposit.Confirmations, deposit.SeenAt)
                : null,
            payment.SettlementTransfer is { } transfer
                ? new CryptoSettlementResponse(transfer.TransactionHash, transfer.Amount.ToFixedString(), transfer.DestinationAddress, payment.SettlementConfirmations)
                : null,
            payment.Refund is { } refund
                ? new CryptoRefundResponse(refund.TransactionHash, refund.Amount.ToFixedString(), refund.FeeKept.ToFixedString())
                : null,
            [.. events],
            payment.PayoutDestinationId,
            CryptoPayoutResponse.From(payment));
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
