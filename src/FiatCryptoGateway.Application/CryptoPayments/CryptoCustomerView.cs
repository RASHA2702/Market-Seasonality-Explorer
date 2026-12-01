using FiatCryptoGateway.Domain.CryptoPayments;

namespace FiatCryptoGateway.Application.CryptoPayments;

public enum CryptoCustomerStatus
{
    /// <summary>Nothing has been seen at the address yet: the customer is asked to send the exact amount.</summary>
    AwaitingPayment,

    /// <summary>A transfer was seen and is waiting for enough confirmations.</summary>
    Confirming,

    Expired,
    PaymentReceived,
    RefundStarted,
    Refunded,
}

/// <summary>Why a customer's crypto is being sent back, when that is something to tell them.</summary>
public enum CryptoRefundReason
{
    /// <summary>Nothing to say beyond "your payment is being returned".</summary>
    None,

    /// <summary>The transfer was for another amount than the payment asked for.</summary>
    WrongAmount,

    /// <summary>The transfer was first seen after the time to pay ran out.</summary>
    TooLate,
}

/// <summary>
/// What the paying customer may see of a payment made in crypto. Review, rejection, freezing, the merchant's settlement (the
/// sale of the stablecoin and the payout of rupees included) and processing failures all appear as "payment received", so
/// nothing a customer sees reveals a compliance step (which could tip off someone under suspicion). A refund for the wrong
/// amount or a late transfer says so, because that is something the customer did and needs to know; a refund after a hold
/// does not.
/// </summary>
public static class CryptoCustomerView
{
    public static CryptoCustomerStatus Status(CryptoPaymentStatus status) => status switch
    {
        CryptoPaymentStatus.AwaitingDeposit => CryptoCustomerStatus.AwaitingPayment,
        CryptoPaymentStatus.Confirming => CryptoCustomerStatus.Confirming,
        CryptoPaymentStatus.Expired => CryptoCustomerStatus.Expired,
        CryptoPaymentStatus.RefundPending => CryptoCustomerStatus.RefundStarted,
        CryptoPaymentStatus.Refunded => CryptoCustomerStatus.Refunded,
        CryptoPaymentStatus.Received or CryptoPaymentStatus.ComplianceReview or CryptoPaymentStatus.ComplianceRejected
            or CryptoPaymentStatus.Frozen or CryptoPaymentStatus.ReadyToSettle or CryptoPaymentStatus.SettlementSent
            or CryptoPaymentStatus.Completed or CryptoPaymentStatus.Failed
            or CryptoPaymentStatus.Sold or CryptoPaymentStatus.PayoutInitiated or CryptoPaymentStatus.PayoutFailed => CryptoCustomerStatus.PaymentReceived,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Every payment status needs a customer view."),
    };

    /// <summary>The status as of <paramref name="now"/>: an unpaid payment past its deadline is shown as expired at once.</summary>
    public static CryptoCustomerStatus Status(CryptoPaymentOrder payment, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var status = Status(payment.Status);
        return status == CryptoCustomerStatus.AwaitingPayment && now > payment.PayBy ? CryptoCustomerStatus.Expired : status;
    }

    /// <summary>Why a refund started, if it was because of what the customer sent.</summary>
    public static CryptoRefundReason RefundReason(CryptoPaymentOrder payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var started = payment.Events.FirstOrDefault(step => step.To == CryptoPaymentStatus.RefundPending);
        return started?.Reason switch
        {
            "DEPOSIT_AMOUNT_MISMATCH" => CryptoRefundReason.WrongAmount,
            "DEPOSIT_AFTER_DEADLINE" => CryptoRefundReason.TooLate,
            _ => CryptoRefundReason.None,
        };
    }
}
