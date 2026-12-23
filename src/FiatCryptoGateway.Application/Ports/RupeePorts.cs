using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;

namespace FiatCryptoGateway.Application.Ports;

/// <summary>
/// The exchange that buys a customer's stablecoin for rupees. The gateway never holds the crypto: the partner that holds it sells
/// it. A real adapter (an exchange, or the custody partner's own desk) implements this seam; the sandbox ships a simulation. An
/// exchange that does not answer in time is a <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface IExchangeProvider
{
    string Name { get; }

    /// <summary>
    /// Sells exactly what the customer paid (<c>payment.Quote.PayAmount</c>) for rupees, at the exchange's own rate. Idempotent per
    /// payment: asked again for the same payment, it returns the same sale instead of selling again.
    /// </summary>
    Task<CryptoSale> SellAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken);
}

/// <summary>
/// One instruction to pay a merchant: <see cref="Amount"/> to the beneficiary the payout partner holds as
/// <see cref="BeneficiaryReference"/>, over <see cref="Rail"/>. <see cref="Attempt"/> numbers the tries for this payment from one:
/// the same attempt asked twice is sent once, and a later attempt sends again.
/// </summary>
public sealed record PayoutRequest(Guid PaymentId, int Attempt, PayoutRail Rail, Money Amount, string BeneficiaryReference, string DestinationLabel);

/// <summary>
/// A payout the network accepted: its own reference for it (a UTR, for example), the beneficiary it pays, and what it charged for it.
/// <see cref="BeneficiaryReference"/> is the one the network holds the payout for. That is not the one just asked for when the network
/// had taken the same attempt before, for another.
/// </summary>
public sealed record PayoutSent(string Provider, string Reference, string BeneficiaryReference, Money NetworkFeePaid, DateTimeOffset InitiatedAt);

public enum PayoutOutcome
{
    /// <summary>The network has not finished: for NEFT, hours may pass.</summary>
    Pending,

    /// <summary>The merchant has the rupees.</summary>
    Completed,

    /// <summary>The payout did not go through (see <see cref="PayoutProgress.FailureCode"/>); the merchant does not have the rupees.</summary>
    Failed,
}

/// <summary>What the network says about a payout it accepted. <see cref="FailureCode"/> is the network's own code, set for a failure.</summary>
public sealed record PayoutProgress(PayoutOutcome Outcome, DateTimeOffset? At, string? FailureCode);

/// <summary>
/// The network a merchant's rupees are sent over (UPI, IMPS, NEFT, RTGS), reached through a payout partner. A real adapter
/// implements this seam; the sandbox ships a simulation with the rails' processing times and charges. A network that does not
/// answer in time is a <see cref="TimeoutException"/>, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface IPayoutNetwork
{
    string Name { get; }

    /// <summary>
    /// Sends the rupees. Idempotent per payment and attempt: the same <see cref="PayoutRequest.Attempt"/> asked again returns the
    /// payout already accepted, even when it is asked for another beneficiary this time; <see cref="PayoutSent.BeneficiaryReference"/>
    /// says whom it pays. Throws when the network cannot be reached or does not answer in time. It may have accepted the payout all the
    /// same, and asking again for the same attempt finds it.
    /// </summary>
    Task<PayoutSent> SendAsync(PayoutRequest request, CancellationToken cancellationToken);

    /// <summary>Where a payout stands, by the reference <see cref="SendAsync"/> returned.</summary>
    Task<PayoutProgress> GetProgressAsync(string reference, CancellationToken cancellationToken);
}
