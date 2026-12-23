using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// What a customer typed to pay. It is passed to the payment network once and never stored, logged or put in an
/// address: <c>ToString</c> hides it, so even an accidental log line cannot print it.
/// </summary>
public abstract class PaymentInstrumentInput
{
    public abstract PaymentMethod Method { get; }

    public sealed override string ToString() => $"{GetType().Name} (details hidden)";
}

public sealed class CardInput(string number, int expiryMonth, int expiryYear, string securityCode, string? holderName) : PaymentInstrumentInput
{
    public override PaymentMethod Method => PaymentMethod.Card;

    public string Number { get; } = number;

    public int ExpiryMonth { get; } = expiryMonth;

    /// <summary>Four digits, for example 2029.</summary>
    public int ExpiryYear { get; } = expiryYear;

    public string SecurityCode { get; } = securityCode;

    public string? HolderName { get; } = holderName;
}

public sealed class UpiInput(string address) : PaymentInstrumentInput
{
    public override PaymentMethod Method => PaymentMethod.Upi;

    public string Address { get; } = address;
}

/// <summary>
/// The bank the customer chose to pay from, by its code in the list the rail publishes. Nothing else: the customer signs in at
/// their own bank, so no bank login ever passes through the gateway.
/// </summary>
public sealed class NetbankingInput(string bankCode) : PaymentInstrumentInput
{
    public override PaymentMethod Method => PaymentMethod.Netbanking;

    public string BankCode { get; } = bankCode;
}

/// <summary>A bank the customer can pay from by netbanking: the short code its rail knows it by, and the name the customer recognises.</summary>
public sealed record NetbankingBank(string Code, string Name);

/// <summary>A rail for netbanking. The checkout asks it which banks it offers, so the page lists exactly those.</summary>
public interface INetbankingRail : IPaymentRail
{
    IReadOnlyList<NetbankingBank> Banks { get; }
}

/// <summary>
/// What a customer gives to pay by bank transfer: nothing. The rail makes an account for the one payment, and the customer sends the
/// money to it from their own bank, so no bank login and no account of the customer's ever passes through the gateway.
/// </summary>
public sealed class BankTransferInput : PaymentInstrumentInput
{
    public override PaymentMethod Method => PaymentMethod.BankTransfer;
}

/// <summary>The customer's answer to an authentication step.</summary>
public abstract class AuthenticationResponse
{
    public sealed override string ToString() => $"{GetType().Name} (hidden)";
}

public sealed class OtpResponse(string code) : AuthenticationResponse
{
    public string Code { get; } = code;
}

public sealed class ApprovalResponse(bool approved) : AuthenticationResponse
{
    public bool Approved { get; } = approved;
}

/// <summary>Whether a rail accepts what the customer typed, before anything is stored or sent.</summary>
public sealed record InstrumentCheck(PaymentInstrument? Instrument, string? RefusalCode, string? RefusalMessage)
{
    public bool Accepted => Instrument is not null;

    public static InstrumentCheck Accept(PaymentInstrument instrument) => new(instrument, null, null);

    public static InstrumentCheck Refuse(string code, string message) => new(null, code, message);
}

public enum RailOutcome
{
    Approved,
    Declined,
    ChallengeRequired,

    /// <summary>The customer's answer was wrong; they may try again.</summary>
    AuthenticationRejected,

    /// <summary>The network failed or could not be reached. We cannot be sure the customer was not charged.</summary>
    Failed,
}

public sealed record RailResponse(RailOutcome Outcome, string? RailReference = null, string? Code = null, ChallengeKind? Challenge = null)
{
    public static RailResponse Approved(string railReference) => new(RailOutcome.Approved, railReference);

    public static RailResponse Declined(string code) => new(RailOutcome.Declined, Code: code);

    public static RailResponse ChallengeRequired(string railReference, ChallengeKind kind) => new(RailOutcome.ChallengeRequired, railReference, Challenge: kind);

    public static RailResponse Rejected() => new(RailOutcome.AuthenticationRejected);

    public static RailResponse Failed(string code) => new(RailOutcome.Failed, Code: code);
}

public sealed class RailPaymentRequest(Guid attemptId, Guid orderId, Money amount, PaymentInstrumentInput input)
{
    public Guid AttemptId { get; } = attemptId;

    public Guid OrderId { get; } = orderId;

    public Money Amount { get; } = amount;

    public PaymentInstrumentInput Input { get; } = input;
}

/// <summary>
/// One payment network the processor can use, for one payment method: a card network, UPI, a bank. The sandbox has a
/// simulated rail for each. Going live means writing a real adapter for this interface, and getting the agreements and
/// licences that need; the processor does not change.
/// A network that cannot be reached or does not answer in time is <see cref="RailOutcome.Failed"/> while the customer is paying
/// (<see cref="StartAsync"/>, <see cref="CompleteAuthenticationAsync"/>), so that they are told a charge could not be confirmed. The
/// other calls throw then: a <see cref="TimeoutException"/> for no answer in time, never an <see cref="OperationCanceledException"/>.
/// </summary>
public interface IPaymentRail
{
    string Name { get; }

    PaymentMethod Method { get; }

    /// <summary>
    /// True for a simulated rail. The API refuses to start if any rail is not a sandbox one, as it already refuses any
    /// mode but Sandbox.
    /// </summary>
    bool IsSandbox { get; }

    /// <summary>
    /// Whether this rail accepts what the customer typed, and how to describe it without keeping it. Called before
    /// anything is stored or sent. A sandbox rail accepts test instruments only.
    /// </summary>
    InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now);

    /// <summary>Begins the payment: approved, declined, or waiting for the customer to authenticate.</summary>
    Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken);

    Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken);

    /// <summary>Takes the authorised money. Idempotent per <paramref name="railReference"/>; returns when it was taken.</summary>
    Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken);

    /// <summary>Returns captured money. Idempotent per <paramref name="idempotencyKey"/>; returns when it was returned.</summary>
    Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken);
}

public sealed class PaymentAttemptConcurrencyException : Exception
{
    public PaymentAttemptConcurrencyException()
        : base("The payment attempt changed since it was loaded.")
    {
    }

    public PaymentAttemptConcurrencyException(string message)
        : base(message)
    {
    }

    public PaymentAttemptConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>How often a card or UPI address was tried since a time, and how many of those tries the bank or the customer ended.</summary>
public sealed record InstrumentActivity(int Tries, int Declines);

/// <summary>
/// A merchant's recent activity: the tries since one time, and the amount taken or in progress since another (in one
/// currency). An attempt is in progress from the moment it is saved, before the network has answered; declined, expired,
/// failed and refunded attempts are not counted.
/// </summary>
public sealed record MerchantActivity(int Tries, decimal Volume);

/// <summary>
/// The processor's own records: every attempt, with its history. Nothing here can hold a card number.
/// Saving fails in two different ways. <see cref="PaymentAttemptConcurrencyException"/> is a lost race (the attempt
/// changed since it was loaded, or the order already has a captured payment), which callers expect and handle. An
/// <see cref="InvalidOperationException"/> means an attempt, payment or refund identifier, or the account made for a bank
/// transfer, was already used by another attempt: a programming error, never retried and never treated as a race.
/// </summary>
public interface IPaymentAttemptStore
{
    /// <summary>Stores a new attempt with its history.</summary>
    Task AddAsync(PaymentAttempt attempt, CancellationToken cancellationToken);

    /// <summary>Saves a changed attempt with its new history. Throws <see cref="PaymentAttemptConcurrencyException"/> if it changed since it was loaded.</summary>
    Task SaveAsync(PaymentAttempt attempt, CancellationToken cancellationToken);

    Task<PaymentAttempt?> FindAsync(Guid attemptId, CancellationToken cancellationToken);

    /// <summary>The order's attempts, oldest first.</summary>
    Task<IReadOnlyList<PaymentAttempt>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>The order's captured (or since refunded) attempt, if there is one.</summary>
    Task<PaymentAttempt?> FindCapturedForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Captured (or since refunded) attempts paid by <paramref name="method"/> whose payment network reference is
    /// <paramref name="railReference"/>, oldest first: how a network's notice about a payment, such as a dispute, is matched to
    /// it. Normally one; the caller decides what more than one means.
    /// </summary>
    Task<IReadOnlyList<PaymentAttempt>> ListCapturedByRailReferenceAsync(PaymentMethod method, string railReference, CancellationToken cancellationToken);

    /// <summary>
    /// The bank transfer whose account (the rail's reference for it) is <paramref name="accountNumber"/>, if there is one: how money
    /// that arrives at the bank is matched to the payment waiting for it. An account is made for one transfer only.
    /// </summary>
    Task<PaymentAttempt?> FindBankTransferByAccountAsync(string accountNumber, CancellationToken cancellationToken);

    /// <summary>Captured payments not yet recorded on their order, oldest first.</summary>
    Task<IReadOnlyList<PaymentAttempt>> ListCapturedNotRecordedAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Approved payments last changed at or before <paramref name="cutoff"/> whose capture did not finish, oldest first.</summary>
    Task<IReadOnlyList<PaymentAttempt>> ListStuckAuthorizedAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Approvals that were given up for want of a capture (<see cref="DeclineCodes.AuthorizationLapsed"/>) at or after
    /// <paramref name="since"/>, oldest first. The customer may have been debited, so a person checks each one.
    /// </summary>
    Task<IReadOnlyList<PaymentAttempt>> ListLapsedAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// How often this card or UPI address was tried since <paramref name="since"/>, across every merchant and however the
    /// tries ended, and how many of them the bank refused or the customer ended (declined, or failed authentication).
    /// </summary>
    Task<InstrumentActivity> GetInstrumentActivityAsync(PaymentMethod method, string instrumentLabel, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>
    /// How often one card or UPI address was declined, or failed the bank's check, from <paramref name="since"/> up to and including
    /// <paramref name="until"/>, across every merchant. A customer declining their own UPI request is not counted.
    /// </summary>
    Task<int> CountDeclinesAsync(PaymentMethod method, string instrumentLabel, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken);

    /// <summary>
    /// A merchant's tries since <paramref name="triesSince"/>, and the amount in <paramref name="amountAsset"/> it has taken
    /// or has in progress (waiting for the customer's bank, approved, or captured) since <paramref name="volumeSince"/>.
    /// </summary>
    Task<MerchantActivity> GetMerchantActivityAsync(
        string clientId, AssetId amountAsset, DateTimeOffset triesSince, DateTimeOffset volumeSince, CancellationToken cancellationToken);

    /// <summary>Attempts still waiting that have passed their time limit, oldest first.</summary>
    Task<IReadOnlyList<PaymentAttempt>> ListPendingExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>Attempts captured or refunded within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), for the daily settlement report.</summary>
    Task<IReadOnlyList<PaymentAttempt>> ListSettledBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}
