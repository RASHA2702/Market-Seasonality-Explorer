using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>What a sandbox test card does when used to pay.</summary>
public enum CardScenario
{
    Approved,
    OtpThenApproved,
    OtpThenInsufficientFunds,
    OtpAlwaysRejected,
    DoNotHonor,
    InsufficientFunds,
    ExpiredCard,
    IncorrectSecurityCode,
    NetworkUnavailable,
}

/// <summary>A published test card, and what it does. <paramref name="IssuerCountry"/> is the country of the bank the sandbox says issued it.</summary>
public sealed record TestCard(string Number, string Brand, CardScenario Scenario, string Meaning, string IssuerCountry = "IN")
{
    public int SecurityCodeLength => Brand == "American Express" ? 4 : 3;

    /// <summary>The number in groups of four, as people write it.</summary>
    public string Display => string.Join(' ', Enumerable.Range(0, (Number.Length + 3) / 4).Select(group => Number.Substring(group * 4, Math.Min(4, Number.Length - (group * 4)))));
}

public sealed record TestUpiAddress(string Address, string Meaning);

/// <summary>What a sandbox test bank does when the customer approves a payment there.</summary>
public enum BankScenario
{
    Approves,
    InsufficientFunds,
    NeverAnswers,
    Offline,
}

/// <summary>A published test bank for netbanking, and what it does. None is a real bank, and none asks for a login.</summary>
public sealed record TestBank(string Code, string Name, BankScenario Scenario, string Meaning);

/// <summary>
/// The only instruments the sandbox accepts. They are the published test numbers payment providers use, so none is a
/// real card; any other number, even one that passes the card checksum, is refused before it is stored or sent.
/// </summary>
public static class SandboxTestInstruments
{
    /// <summary>The one-time password every sandbox authentication step accepts.</summary>
    public const string Otp = "123456";

    public const string UpiSuffix = "@sandbox";

    /// <summary>The UPI address that is always approved. The sandbox shortcut that pays an order without typing details uses it.</summary>
    public const string SuccessfulUpiAddress = "success@sandbox";

    public static IReadOnlyList<TestCard> Cards { get; } =
    [
        new("4111111111111111", "Visa", CardScenario.Approved, "Approved, no authentication"),
        new("4242424242424242", "Visa", CardScenario.OtpThenApproved, "Asks for the one-time password, then approved"),
        new("5555555555554444", "Mastercard", CardScenario.OtpThenApproved, "Asks for the one-time password, then approved"),
        new("378282246310005", "American Express", CardScenario.Approved, "Approved (four-digit security code)"),
        new("4000000000003220", "Visa", CardScenario.OtpAlwaysRejected, "Asks for the one-time password, which is never accepted"),
        new("4000000000000002", "Visa", CardScenario.DoNotHonor, "Declined by the bank"),
        new("4000000000009995", "Visa", CardScenario.InsufficientFunds, "Declined: insufficient funds"),
        new("4000000000000069", "Visa", CardScenario.ExpiredCard, "Declined: expired card"),
        new("4000000000000127", "Visa", CardScenario.IncorrectSecurityCode, "Declined: incorrect security code"),
        new("4000000000000259", "Visa", CardScenario.NetworkUnavailable, "The card network is unavailable"),
        new("4000008260000000", "Visa", CardScenario.Approved, "Issued in the United Kingdom: refused while only cards issued in India are accepted", "GB"),
        new("4000008400000001", "Visa", CardScenario.Approved, "Issued in the United States: refused while only cards issued in India are accepted", "US"),
    ];

    /// <summary>
    /// The cards that add money to a visitor's wallet: cards from abroad, and one from India to see that it does not. The merchants' checkout
    /// shows <see cref="Cards"/> instead. The network knows both lists; which countries' cards may pay is each side's own rule.
    /// </summary>
    public static IReadOnlyList<TestCard> WalletCards { get; } =
    [
        new("4000008260000000", "Visa", CardScenario.Approved, "From the United Kingdom: approved at once", "GB"),
        new("4000008400000001", "Visa", CardScenario.Approved, "From the United States: approved at once", "US"),
        new("4000000360000006", "Visa", CardScenario.Approved, "From Australia: approved at once", "AU"),
        new("4000002760003184", "Visa", CardScenario.OtpThenApproved, "From Germany: the bank asks for a code, then approves", "DE"),
        new("4000008260003178", "Visa", CardScenario.OtpThenInsufficientFunds, "From the United Kingdom: the bank asks for a code, then finds too little money", "GB"),
        new("4111111111111111", "Visa", CardScenario.Approved, "From India: not accepted, because a visitor's wallet takes money from abroad only"),
    ];

    public static IReadOnlyList<TestUpiAddress> UpiAddresses { get; } =
    [
        new(SuccessfulUpiAddress, "You approve the request, and it is paid"),
        new("insufficient@sandbox", "You approve the request, and the bank declines: insufficient funds"),
        new("timeout@sandbox", "The request is never answered and times out"),
        new("invalid@sandbox", "The address does not exist"),
        new("unavailable@sandbox", "The UPI network is unavailable"),
    ];

    /// <summary>The banks the sandbox offers for netbanking. They are named so that none can be taken for a real bank.</summary>
    public static IReadOnlyList<TestBank> Banks { get; } =
    [
        new("sandbox-bank", "Sandbox Bank", BankScenario.Approves, "You approve the payment at the bank, and it is paid"),
        new("sandbox-bank-low", "Sandbox Bank (low balance)", BankScenario.InsufficientFunds, "You approve the payment, and the bank declines: insufficient funds"),
        new("sandbox-bank-silent", "Sandbox Bank (no answer)", BankScenario.NeverAnswers, "The bank never answers, and the payment times out"),
        new("sandbox-bank-offline", "Sandbox Bank (offline)", BankScenario.Offline, "The bank's site is offline"),
    ];

    public static bool TryGetCard(string digits, out TestCard card)
    {
        card = Cards.Concat(WalletCards).FirstOrDefault(candidate => string.Equals(candidate.Number, digits, StringComparison.Ordinal))!;
        return card is not null;
    }

    public static bool TryGetBank(string code, out TestBank bank)
    {
        bank = Banks.FirstOrDefault(candidate => string.Equals(candidate.Code, code, StringComparison.Ordinal))!;
        return bank is not null;
    }
}

/// <summary>
/// The sandbox's simulated card network, with the bank's side kept in memory (lost on restart). A real network forgets nothing, so for a
/// payment it approved before the API started again this one takes the gateway's word: it takes the money, or gives it back, as it is asked.
/// </summary>
public sealed partial class SandboxCardRail(TimeProvider time) : IPaymentRail
{
    /// <summary>How long the simulated network gives a merchant to answer a dispute (a working assumption, as is the sandbox).</summary>
    public static readonly TimeSpan DisputeResponseTime = TimeSpan.FromDays(7);

    private readonly ConcurrentDictionary<string, CardTransaction> _transactions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SandboxMoneyMoved> _fromBefore = new(StringComparer.Ordinal);

    public string Name => "sandbox-card-network";

    public PaymentMethod Method => PaymentMethod.Card;

    public bool IsSandbox => true;

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now)
    {
        if (input is not CardInput card)
        {
            return InstrumentCheck.Refuse("INVALID_INSTRUMENT", "Card details are needed to pay by card.");
        }

        // The card number is checked before anything else, so a real number is refused without being kept anywhere.
        var digits = CardNumbers.Normalize(card.Number);
        if (digits is null || !CardNumbers.PassesLuhn(digits))
        {
            return InstrumentCheck.Refuse("INVALID_CARD_NUMBER", "That card number is not valid. Check it and try again.");
        }

        if (!SandboxTestInstruments.TryGetCard(digits, out var testCard))
        {
            return InstrumentCheck.Refuse(
                "TEST_CARDS_ONLY", "This is a sandbox: only the listed test cards work. Your card was not accepted and nothing was kept.");
        }

        if (card.ExpiryMonth is < 1 or > 12 || card.ExpiryYear < now.Year || (card.ExpiryYear == now.Year && card.ExpiryMonth < now.Month) || card.ExpiryYear > now.Year + 20)
        {
            return InstrumentCheck.Refuse("INVALID_EXPIRY", "The expiry date is not valid. Use the month and year on the card, in the future.");
        }

        if (card.SecurityCode.Length != testCard.SecurityCodeLength || !card.SecurityCode.All(char.IsAsciiDigit))
        {
            return InstrumentCheck.Refuse("INVALID_SECURITY_CODE", $"The security code has {testCard.SecurityCodeLength} digits.");
        }

        var last4 = digits[^4..];
        return InstrumentCheck.Accept(new PaymentInstrument(PaymentMethod.Card, $"{testCard.Brand} ····{last4}", testCard.Brand, last4, testCard.IssuerCountry));
    }

    public Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var digits = request.Input is CardInput card ? CardNumbers.Normalize(card.Number) : null;
        if (digits is null || !SandboxTestInstruments.TryGetCard(digits, out var testCard))
        {
            return Task.FromResult(RailResponse.Declined(DeclineCodes.DoNotHonor));
        }

        var reference = $"card_{request.AttemptId:N}"; // as OwnReference says
        var scenario = testCard.Scenario;
        switch (scenario)
        {
            case CardScenario.DoNotHonor:
                return Task.FromResult(RailResponse.Declined(DeclineCodes.DoNotHonor));
            case CardScenario.InsufficientFunds:
                return Task.FromResult(RailResponse.Declined(DeclineCodes.InsufficientFunds));
            case CardScenario.ExpiredCard:
                return Task.FromResult(RailResponse.Declined(DeclineCodes.ExpiredCard));
            case CardScenario.IncorrectSecurityCode:
                return Task.FromResult(RailResponse.Declined(DeclineCodes.IncorrectSecurityCode));
            case CardScenario.NetworkUnavailable:
                return Task.FromResult(RailResponse.Failed(DeclineCodes.RailUnavailable));
        }

        _transactions[reference] = new CardTransaction(scenario);
        return Task.FromResult(scenario is CardScenario.OtpThenApproved or CardScenario.OtpThenInsufficientFunds or CardScenario.OtpAlwaysRejected
            ? RailResponse.ChallengeRequired(reference, ChallengeKind.Otp)
            : RailResponse.Approved(reference));
    }

    public Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!_transactions.TryGetValue(railReference, out var transaction) || response is not OtpResponse otp)
        {
            return Task.FromResult(RailResponse.Failed(DeclineCodes.RailUnavailable));
        }

        return Task.FromResult(string.Equals(otp.Code, SandboxTestInstruments.Otp, StringComparison.Ordinal)
            ? transaction.Scenario switch
            {
                CardScenario.OtpThenApproved => RailResponse.Approved(railReference),
                CardScenario.OtpThenInsufficientFunds => RailResponse.Declined(DeclineCodes.InsufficientFunds),
                _ => RailResponse.Rejected(),
            }
            : RailResponse.Rejected());
    }

    public Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken) =>
        Task.FromResult(MoneyOf(railReference).Capture(amount, time.GetUtcNow()));

    public Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(MoneyOf(railReference).Refund(idempotencyKey, amount, time.GetUtcNow()));

    /// <summary>
    /// Sandbox only: the customer's bank disputes a card payment. The network takes the disputed amount back from the
    /// processor at once, as card networks do, and returns its notice for the gateway: <paramref name="amount"/>, or by default
    /// all the customer has not had back. A payment is disputed once; asked again, the network sends the same notice.
    /// </summary>
    public Task<CardDisputeNotice> OpenDisputeAsync(string railReference, Money? amount, CardDisputeReason reason, CancellationToken cancellationToken) =>
        Task.FromResult(Transaction(railReference).Money.Dispute(railReference, amount, reason, time.GetUtcNow()));

    /// <summary>
    /// Sandbox only: the card network rules on the payment's dispute. Ruling for the merchant, it gives the disputed amount back
    /// to the processor; ruling against it, the customer keeps the money. A network rules once: asked again for the same
    /// outcome, it sends the same ruling, and asked for the other one, it refuses. It can rule only on a dispute it opened.
    /// </summary>
    public Task<CardDisputeRuling> DecideDisputeAsync(string railReference, CardDisputeOutcome outcome, CancellationToken cancellationToken) =>
        Task.FromResult(Transaction(railReference).Money.Decide(outcome, time.GetUtcNow()));

    /// <summary>
    /// Sandbox only: whether the simulated network still knows the payment, as it must to dispute it. It forgets its payments when the API
    /// restarts.
    /// </summary>
    public bool Knows(string railReference) => _transactions.ContainsKey(railReference);

    [GeneratedRegex("^card_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnReference();

    private SandboxMoneyMoved MoneyOf(string railReference) =>
        !Knows(railReference) && OwnReference().IsMatch(railReference)
            ? _fromBefore.GetOrAdd(railReference, _ => new SandboxMoneyMoved(isFromBefore: true))
            : Transaction(railReference).Money;

    private CardTransaction Transaction(string railReference) =>
        _transactions.TryGetValue(railReference, out var transaction)
            ? transaction
            : throw new InvalidOperationException("The sandbox card network does not know that payment (it forgets them when the API restarts).");

    private sealed class CardTransaction(CardScenario scenario)
    {
        public CardScenario Scenario { get; } = scenario;

        public SandboxMoneyMoved Money { get; } = new();
    }
}

/// <summary>The sandbox's simulated UPI network: collect requests the customer approves or declines, kept in memory.</summary>
public sealed partial class SandboxUpiRail(TimeProvider time) : IPaymentRail
{
    private readonly ConcurrentDictionary<string, UpiTransaction> _transactions = new(StringComparer.Ordinal);

    public string Name => "sandbox-upi-network";

    public PaymentMethod Method => PaymentMethod.Upi;

    public bool IsSandbox => true;

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now)
    {
        if (input is not UpiInput upi)
        {
            return InstrumentCheck.Refuse("INVALID_INSTRUMENT", "A UPI address is needed to pay by UPI.");
        }

        var address = upi.Address.Trim().ToLowerInvariant();
        if (!AddressPattern().IsMatch(address))
        {
            return InstrumentCheck.Refuse("INVALID_UPI_ADDRESS", "A UPI address looks like name@bank.");
        }

        if (!address.EndsWith(SandboxTestInstruments.UpiSuffix, StringComparison.Ordinal))
        {
            return InstrumentCheck.Refuse("TEST_UPI_ONLY", "This is a sandbox: only the listed test UPI addresses work. Your address was not accepted and nothing was kept.");
        }

        return InstrumentCheck.Accept(new PaymentInstrument(PaymentMethod.Upi, address));
    }

    public Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var local = request.Input is UpiInput upi ? upi.Address.Trim().ToLowerInvariant().Split('@')[0] : string.Empty;
        switch (local)
        {
            case "invalid":
                return Task.FromResult(RailResponse.Declined(DeclineCodes.InvalidUpiAddress));
            case "unavailable":
                return Task.FromResult(RailResponse.Failed(DeclineCodes.RailUnavailable));
        }

        var reference = $"upi_{request.AttemptId:N}";
        _transactions[reference] = new UpiTransaction(local);
        return Task.FromResult(RailResponse.ChallengeRequired(reference, ChallengeKind.UpiApproval));
    }

    public Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!_transactions.TryGetValue(railReference, out var transaction) || response is not ApprovalResponse approval)
        {
            return Task.FromResult(RailResponse.Failed(DeclineCodes.RailUnavailable));
        }

        if (!approval.Approved)
        {
            return Task.FromResult(RailResponse.Declined(DeclineCodes.CustomerDeclined));
        }

        return Task.FromResult(transaction.Local switch
        {
            "insufficient" => RailResponse.Declined(DeclineCodes.InsufficientFunds),
            "timeout" => RailResponse.Declined(DeclineCodes.TimedOut),
            _ => RailResponse.Approved(railReference),
        });
    }

    // UPI takes the money when the customer approves, so capturing only confirms it.
    public Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken) =>
        Task.FromResult(Transaction(railReference).Money.Capture(amount, time.GetUtcNow()));

    public Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(Transaction(railReference).Money.Refund(idempotencyKey, amount, time.GetUtcNow()));

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{1,63}@[a-z0-9]{2,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();

    private UpiTransaction Transaction(string railReference) =>
        _transactions.TryGetValue(railReference, out var transaction)
            ? transaction
            : throw new InvalidOperationException("The sandbox UPI network does not know that payment (it forgets them when the API restarts).");

    private sealed class UpiTransaction(string local)
    {
        public string Local { get; } = local;

        public SandboxMoneyMoved Money { get; } = new();
    }
}

/// <summary>
/// What a sandbox network took for one payment and what it has given back. It takes the money once, returns each refund once
/// (a refund asked for again under the same identifier is the same refund), takes a disputed amount back once and rules on
/// the dispute once, and, like a real network, never returns more in all than it took. A payment it took nothing for cannot
/// be refunded or disputed. A dispute the network rules for the merchant on is no longer money given back to the customer.
/// </summary>
/// <param name="isFromBefore">
/// Whether the payment was approved before the API started again. The network then does not know what it took, and gives back what it is asked to.
/// </param>
internal sealed class SandboxMoneyMoved(bool isFromBefore = false)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, decimal Amount)> _refunds = new(StringComparer.Ordinal);
    private (DateTimeOffset At, Money Amount)? _captured;
    private CardDisputeNotice? _dispute;
    private CardDisputeRuling? _ruling;

    public DateTimeOffset Capture(Money amount, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(amount);
        lock (_gate)
        {
            _captured ??= (now, amount);
            return _captured.Value.At;
        }
    }

    public DateTimeOffset Refund(string idempotencyKey, Money amount, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(amount);
        lock (_gate)
        {
            if (_refunds.TryGetValue(idempotencyKey, out var earlier))
            {
                return earlier.At;
            }

            if (_captured is null && !isFromBefore)
            {
                throw new InvalidOperationException("The sandbox network took nothing for that payment, so there is nothing to refund.");
            }

            if (!amount.IsPositive
                || (_captured is { Amount: { } taken } && (amount.Asset.Id != taken.Asset.Id || GivenBack() + amount.Amount > taken.Amount)))
            {
                throw new InvalidOperationException(
                    "The sandbox network refuses the refund: with what it already gave back, refunds and a dispute, it would come to more than was taken for the payment.");
            }

            _refunds[idempotencyKey] = (now, amount.Amount);
            return now;
        }
    }

    /// <summary>Each refund it gave, for the network's statement.</summary>
    public IReadOnlyList<(string Key, DateTimeOffset At, Money Amount)> Refunds()
    {
        lock (_gate)
        {
            return _captured is { } captured
                ? [.. _refunds.Select(refund => (refund.Key, refund.Value.At, new Money(refund.Value.Amount, captured.Amount.Asset)))]
                : [];
        }
    }

    public CardDisputeNotice Dispute(string railReference, Money? amount, CardDisputeReason reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_dispute is not null)
            {
                return _dispute;
            }

            if (_captured is not { } captured)
            {
                throw new InvalidOperationException("The sandbox network took nothing for that payment, so there is nothing to dispute.");
            }

            var left = new Money(captured.Amount.Amount - GivenBack(), captured.Amount.Asset);
            var disputed = amount ?? left;
            if (disputed.Asset.Id != left.Asset.Id || !disputed.IsPositive || disputed.Amount > left.Amount)
            {
                throw new GatewayRuleException(
                    "DISPUTE_EXCEEDS_PAYMENT", $"The customer's bank can dispute more than zero and at most the {left} the customer has not had back.");
            }

            _dispute = new CardDisputeNotice($"sbx_cbk_{Guid.NewGuid():N}", railReference, disputed, reason, now, now + SandboxCardRail.DisputeResponseTime);
            return _dispute;
        }
    }

    public CardDisputeRuling Decide(CardDisputeOutcome outcome, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_dispute is null)
            {
                throw new InvalidOperationException("The sandbox network opened no dispute for that payment, so it has nothing to rule on.");
            }

            if (_ruling is not null)
            {
                return _ruling.Outcome == outcome
                    ? _ruling
                    : throw new GatewayRuleException(
                        "DISPUTE_ALREADY_DECIDED", $"The card network already ruled on this dispute ({_ruling.Outcome}); it rules once.");
            }

            _ruling = new CardDisputeRuling(_dispute.NetworkCaseId, outcome, now);
            return _ruling;
        }
    }

    /// <summary>
    /// What the network has returned to the customer so far: refunds, and a disputed amount unless the network ruled for the
    /// merchant and gave it back to the processor. Called under the lock.
    /// </summary>
    private decimal GivenBack() =>
        _refunds.Values.Sum(refund => refund.Amount)
        + (_dispute is { } dispute && _ruling is not { Outcome: CardDisputeOutcome.Won } ? dispute.Amount.Amount : 0m);
}

/// <summary>The processor's records in memory: lost on restart, one instance only. Attempts are stored as copies.</summary>
public sealed class InMemoryPaymentAttemptStore : IPaymentAttemptStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PaymentAttempt> _attempts = [];

    public Task AddAsync(PaymentAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        lock (_gate)
        {
            if (_attempts.ContainsKey(attempt.AttemptId))
            {
                throw new InvalidOperationException($"Payment attempt {attempt.AttemptId} already exists.");
            }

            RefuseReusedIdentifiers(attempt);
            if (attempt.WasCaptured && _attempts.Values.Any(other => other.OrderId == attempt.OrderId && other.WasCaptured))
            {
                throw new PaymentAttemptConcurrencyException("The order already has a captured payment.");
            }

            attempt.Version = 1;
            _attempts[attempt.AttemptId] = attempt.Copy();
        }

        return Task.CompletedTask;
    }

    public Task SaveAsync(PaymentAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        lock (_gate)
        {
            if (!_attempts.TryGetValue(attempt.AttemptId, out var stored) || stored.Version != attempt.Version)
            {
                throw new PaymentAttemptConcurrencyException();
            }

            RefuseReusedIdentifiers(attempt);
            if (attempt.WasCaptured && _attempts.Values.Any(other => other.OrderId == attempt.OrderId && other.AttemptId != attempt.AttemptId && other.WasCaptured))
            {
                throw new PaymentAttemptConcurrencyException("The order already has a captured payment.");
            }

            attempt.Version++;
            _attempts[attempt.AttemptId] = attempt.Copy();
        }

        return Task.CompletedTask;
    }

    public Task<PaymentAttempt?> FindAsync(Guid attemptId, CancellationToken cancellationToken) =>
        Task.FromResult(Read(() => _attempts.TryGetValue(attemptId, out var attempt) ? attempt.Copy() : null));

    public Task<IReadOnlyList<PaymentAttempt>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        Task.FromResult(List(attempt => attempt.OrderId == orderId, attempt => attempt.CreatedAt, int.MaxValue));

    public Task<PaymentAttempt?> FindCapturedForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        Task.FromResult(Read(() => _attempts.Values.FirstOrDefault(attempt => attempt.OrderId == orderId && attempt.WasCaptured)?.Copy()));

    public Task<PaymentAttempt?> FindBankTransferByAccountAsync(string accountNumber, CancellationToken cancellationToken) =>
        Task.FromResult(Read(() => _attempts.Values.FirstOrDefault(attempt => IsTransferTo(attempt, accountNumber))?.Copy()));

    public Task<IReadOnlyList<PaymentAttempt>> ListCapturedByRailReferenceAsync(PaymentMethod method, string railReference, CancellationToken cancellationToken) =>
        Task.FromResult(List(
            attempt => attempt.Method == method && attempt.WasCaptured && string.Equals(attempt.RailReference, railReference, StringComparison.Ordinal),
            attempt => attempt.CapturedAt ?? attempt.CreatedAt,
            int.MaxValue));

    public Task<IReadOnlyList<PaymentAttempt>> ListCapturedNotRecordedAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(attempt => attempt.WasCaptured && attempt.RecordedOnOrderAt is null, attempt => attempt.CapturedAt ?? attempt.CreatedAt, limit));

    public Task<IReadOnlyList<PaymentAttempt>> ListStuckAuthorizedAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(attempt => attempt.Status == PaymentAttemptStatus.Authorized && attempt.UpdatedAt <= cutoff, attempt => attempt.UpdatedAt, limit));

    public Task<IReadOnlyList<PaymentAttempt>> ListLapsedAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(
            attempt => attempt.Status == PaymentAttemptStatus.Failed && attempt.DeclineCode == DeclineCodes.AuthorizationLapsed && attempt.UpdatedAt >= since,
            attempt => attempt.UpdatedAt,
            limit));

    public Task<InstrumentActivity> GetInstrumentActivityAsync(
        PaymentMethod method, string instrumentLabel, DateTimeOffset since, CancellationToken cancellationToken) =>
        Task.FromResult(Read(() =>
        {
            var tries = _attempts.Values.Where(attempt => attempt.Method == method && attempt.Instrument.Label == instrumentLabel && attempt.CreatedAt >= since).ToList();
            return new InstrumentActivity(
                tries.Count, tries.Count(attempt => attempt.Status is PaymentAttemptStatus.Declined or PaymentAttemptStatus.AuthenticationFailed));
        }));

    public Task<int> CountDeclinesAsync(
        PaymentMethod method, string instrumentLabel, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken) =>
        Task.FromResult(Read(() => _attempts.Values.Count(attempt =>
            attempt.Method == method && attempt.Instrument.Label == instrumentLabel && attempt.CreatedAt >= since && attempt.CreatedAt <= until &&
            attempt.Status is PaymentAttemptStatus.Declined or PaymentAttemptStatus.AuthenticationFailed &&
            attempt.DeclineCode != DeclineCodes.CustomerDeclined)));

    public Task<MerchantActivity> GetMerchantActivityAsync(
        string clientId, AssetId amountAsset, DateTimeOffset triesSince, DateTimeOffset volumeSince, CancellationToken cancellationToken) =>
        Task.FromResult(Read(() =>
        {
            var ours = _attempts.Values.Where(attempt => attempt.ClientId == clientId).ToList();
            return new MerchantActivity(
                ours.Count(attempt => attempt.CreatedAt >= triesSince),
                ours.Where(attempt => attempt.CreatedAt >= volumeSince
                        && attempt.Amount.Asset.Id == amountAsset
                        && attempt.Status is PaymentAttemptStatus.Started or PaymentAttemptStatus.AwaitingAuthentication
                            or PaymentAttemptStatus.Authorized or PaymentAttemptStatus.Captured)
                    .Sum(attempt => attempt.Amount.Amount));
        }));

    public Task<IReadOnlyList<PaymentAttempt>> ListPendingExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
        Task.FromResult(List(attempt => attempt.IsExpiredAt(now), attempt => attempt.ExpiresAt, limit));

    public Task<IReadOnlyList<PaymentAttempt>> ListSettledBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        Task.FromResult(List(
            attempt => (attempt.CapturedAt >= windowStart && attempt.CapturedAt < windowEnd) || (attempt.RefundedAt >= windowStart && attempt.RefundedAt < windowEnd),
            attempt => attempt.CapturedAt ?? attempt.CreatedAt,
            int.MaxValue));

    /// <summary>
    /// What PostgreSQL's unique constraints do: a payment or refund identifier belongs to one attempt only, and so does the account
    /// made for a bank transfer.
    /// </summary>
    private void RefuseReusedIdentifiers(PaymentAttempt attempt)
    {
        foreach (var other in _attempts.Values)
        {
            if (other.AttemptId != attempt.AttemptId
                && ((attempt.ProviderPaymentId is not null && other.ProviderPaymentId == attempt.ProviderPaymentId)
                    || (attempt.RefundId is not null && other.RefundId == attempt.RefundId)
                    || (attempt.RailReference is not null && IsTransferTo(attempt, attempt.RailReference) && IsTransferTo(other, attempt.RailReference))))
            {
                throw new InvalidOperationException("An attempt, payment, refund or bank account identifier was already used by another payment attempt.");
            }
        }
    }

    private static bool IsTransferTo(PaymentAttempt attempt, string accountNumber) =>
        attempt.Method == PaymentMethod.BankTransfer && string.Equals(attempt.RailReference, accountNumber, StringComparison.Ordinal);

    private T Read<T>(Func<T> read)
    {
        lock (_gate)
        {
            return read();
        }
    }

    private IReadOnlyList<PaymentAttempt> List(Func<PaymentAttempt, bool> filter, Func<PaymentAttempt, DateTimeOffset> order, int limit)
    {
        lock (_gate)
        {
            return [.. _attempts.Values.Where(filter).OrderBy(order).ThenBy(attempt => attempt.AttemptId).Take(limit).Select(attempt => attempt.Copy())];
        }
    }
}
