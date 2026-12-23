using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// Refunds merchants make after they are paid. Placeholders until the accountant and the lawyer set the real figures.
/// </summary>
public sealed class RefundOptions
{
    public const string SectionName = "Gateway:Refunds";

    /// <summary>How many days after a payment was taken a merchant may still refund it.</summary>
    public int WindowDays { get; set; } = 180;

    /// <summary>
    /// The most one merchant may owe the gateway at a time, in the currency of the payments (rupees): refunds it paid and card
    /// disputes the network took back, less what has been won back or taken from the merchant's settlements, and refunds still
    /// waiting for the network. A refund that would take the merchant past it is refused.
    /// </summary>
    public decimal MaxOwedByMerchant { get; set; } = 50_000m;

    public MerchantRefundPolicy ToPolicy() => new(TimeSpan.FromDays(WindowDays), MaxOwedByMerchant);
}

public sealed class RefundOptionsValidator : IValidateOptions<RefundOptions>
{
    public ValidateOptionsResult Validate(string? name, RefundOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.WindowDays is < 1 or > 540)
        {
            failures.Add("Gateway:Refunds:WindowDays must be between 1 and 540.");
        }

        if (options.MaxOwedByMerchant <= 0 || options.MaxOwedByMerchant > 10_000_000m || decimal.Round(options.MaxOwedByMerchant, 2) != options.MaxOwedByMerchant)
        {
            failures.Add("Gateway:Refunds:MaxOwedByMerchant must be more than 0 and at most 10,000,000, with at most two decimal places.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public sealed class RefundConcurrencyException : Exception
{
    public RefundConcurrencyException()
        : base("The refund changed since it was loaded.")
    {
    }

    public RefundConcurrencyException(string message)
        : base(message)
    {
    }

    public RefundConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Merchants' refunds after they were paid. A refund is saved with its history, the merchant's notifications and the journal
/// entries of the change in one transaction, so a crash can never record one without the others.
/// </summary>
public interface IMerchantRefundStore
{
    /// <summary>Stores a new refund with its history. An identifier already used is a programming error (<see cref="InvalidOperationException"/>).</summary>
    Task AddAsync(MerchantRefund refund, CancellationToken cancellationToken);

    /// <summary>Saves a changed refund. Throws <see cref="RefundConcurrencyException"/> if it changed since it was loaded.</summary>
    Task SaveAsync(MerchantRefund refund, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    Task<MerchantRefund?> FindAsync(Guid refundId, CancellationToken cancellationToken);

    /// <summary>The order's refunds, oldest first.</summary>
    Task<IReadOnlyList<MerchantRefund>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>
    /// The merchant's latest <paramref name="limit"/> refunds, whichever payment they are of, newest first: only those that come after
    /// <paramref name="after"/> when it is given.
    /// </summary>
    Task<IReadOnlyList<MerchantRefund>> ListForMerchantAsync(string clientId, ListPosition? after, int limit, CancellationToken cancellationToken);

    /// <summary>Refunds the payment network has not yet confirmed, oldest first.</summary>
    Task<IReadOnlyList<MerchantRefund>> ListPendingAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Refunds the network completed within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), for the daily report.</summary>
    Task<IReadOnlyList<MerchantRefund>> ListRefundedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);

    /// <summary>
    /// What the merchant's refunds in <paramref name="asset"/> that the network has not yet confirmed come to. They are not yet in the books,
    /// so the refund limit counts them on top of what the books say the merchant owes.
    /// </summary>
    Task<decimal> GetPendingAmountAsync(string clientId, AssetId asset, CancellationToken cancellationToken);
}

/// <summary>A merchant's request to refund all or part of a payment: the amount in the currency the customer paid, and why.</summary>
public sealed record RefundCommand(decimal Amount, string Currency, string Reason);

/// <summary>Why something a merchant would ask for is refused: the code and the words the refusal would have.</summary>
public sealed record RuleRefusal(string Code, string Message);

/// <summary>
/// Whether a merchant can refund a payment now, and how much of it. <see cref="Refusal"/> says why it cannot, exactly as a refund would be
/// refused; it is null when it can. <see cref="Allowance"/> is null for a payment that is not refunded by its merchant at all, whatever
/// the amount: one it has not been paid for, one the processor did not take, or a disputed one.
/// </summary>
public sealed record RefundAllowanceView(MerchantRefundAllowance? Allowance, RuleRefusal? Refusal);

/// <summary>Part of a merchant's list of refunds, and whether more follow it.</summary>
public sealed record MerchantRefundPage(IReadOnlyList<MerchantRefund> Refunds, bool HasMore);

/// <summary>What one sweep of pending refunds did: how many the network completed and how many still wait.</summary>
public sealed record RefundSweepResult(int Refunded, int StillPending);

/// <summary>
/// A merchant refunds a customer after the merchant was paid. The refund is judged and recorded first (one decision at a time
/// per merchant, card disputes included), then the payment network is asked to return the money with the refund's own
/// identifier, so asking again can never refund twice. When the network cannot be reached the refund stays pending and the
/// sweep sends it later. A payment the customer's bank has disputed is not refunded.
/// </summary>
public sealed partial class MerchantRefundService(
    IOrderStore orders,
    IPaymentAttemptStore attempts,
    IMerchantRefundStore refunds,
    ICardDisputeStore disputes,
    IMerchantLedger ledger,
    PaymentRailSet rails,
    IOrderLocks locks,
    AssetCatalog catalog,
    IOptions<RefundOptions> options,
    TimeProvider time,
    ILogger<MerchantRefundService> logger)
{
    public const int DefaultLimit = 25;

    public const int MaxLimit = 100;

    private const int SweepBatch = 50;

    public async Task<MerchantRefund> RefundAsync(string clientId, Guid orderId, RefundCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(command);
        var requested = new Money(command.Amount, Currency(command.Currency));

        MerchantRefund refund;
        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(clientId), cancellationToken))
        {
            var order = await FindOwnAsync(clientId, orderId, cancellationToken);
            var (taken, facts) = await ReadFactsAsync(order, cancellationToken);
            MerchantRefundRules.EnsureAllowed(options.Value.ToPolicy(), facts, requested);

            var refundId = Guid.NewGuid();
            refund = MerchantRefund.Request(
                refundId, orderId, taken.AttemptId, clientId, requested, command.Reason, PaymentIdentifiers.MerchantRefund(refundId), facts.Now);
            await refunds.AddAsync(refund, cancellationToken);
        }

        // From here the refund is recorded and the merchant's request has succeeded, whatever happens next: if the network or
        // the database fails, the refund stays pending and the sweep finishes it. Failing the request instead would invite the
        // merchant to ask again, and a second refund could give the customer the money twice.
        return await TrySendAsync(refund, cancellationToken);
    }

    /// <summary>
    /// How much of a payment the merchant could refund now, or why it could not: judged on the same facts, by the same rules and in the
    /// same order as a refund. It promises nothing: a refund is judged again when it is made.
    /// </summary>
    public async Task<RefundAllowanceView> GetAllowanceAsync(string clientId, Guid orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var order = await FindOwnAsync(clientId, orderId, cancellationToken);
        MerchantRefundAllowance? allowance = null;
        try
        {
            var policy = options.Value.ToPolicy();
            var (_, facts) = await ReadFactsAsync(order, cancellationToken);
            allowance = MerchantRefundRules.Allowance(policy, facts);
            if (!allowance.Most.IsPositive)
            {
                MerchantRefundRules.EnsureAllowed(policy, facts, Money.Smallest(facts.Taken.Asset)); // why not even that
            }

            return new RefundAllowanceView(allowance, Refusal: null);
        }
        catch (GatewayRuleException refusal)
        {
            return new RefundAllowanceView(allowance, new RuleRefusal(refusal.Code, refusal.Message));
        }
    }

    public async Task<IReadOnlyList<MerchantRefund>> ListAsync(string clientId, Guid orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await FindOwnAsync(clientId, orderId, cancellationToken);
        return await refunds.ListForOrderAsync(orderId, cancellationToken);
    }

    /// <summary>For a reviewer: up to <paramref name="limit"/> refunds, of every merchant, the network has not yet confirmed, oldest first.</summary>
    public Task<IReadOnlyList<MerchantRefund>> ListPendingForReviewAsync(int limit, CancellationToken cancellationToken) => refunds.ListPendingAsync(limit, cancellationToken);

    /// <summary>Sends refunds the network could not take when they were made, oldest first.</summary>
    public async Task<RefundSweepResult> SendPendingAsync(CancellationToken cancellationToken)
    {
        int refunded = 0, waiting = 0;
        foreach (var pending in await refunds.ListPendingAsync(SweepBatch, cancellationToken))
        {
            if ((await TrySendAsync(pending, cancellationToken)).Status == MerchantRefundStatus.Succeeded)
            {
                refunded++;
            }
            else
            {
                waiting++;
            }
        }

        return new RefundSweepResult(refunded, waiting);
    }

    /// <summary>
    /// Sends <paramref name="recorded"/>, or leaves it pending if the network or the database fails: the failure is logged and
    /// the sweep tries again. Returns the refund as it now stands, or as recorded if that cannot be known.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A network or database that fails leaves the refund pending for the sweep; it must never lose or repeat the merchant's recorded refund.")]
    private async Task<MerchantRefund> TrySendAsync(MerchantRefund recorded, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync(recorded.RefundId, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogRefundWaiting(logger, exception, recorded.RefundId, recorded.OrderId);
            return recorded;
        }
    }

    /// <summary>
    /// Asks the network to return a pending refund's money, then records and books it. Safe to repeat: the network is asked
    /// with the refund's own identifier, so it returns the money once however often it is asked, and a refund already
    /// recorded as done is left alone.
    /// </summary>
    private async Task<MerchantRefund> SendAsync(Guid refundId, CancellationToken cancellationToken)
    {
        await using (await locks.AcquireAsync(OrderLockKeys.Refund(refundId), cancellationToken))
        {
            var refund = await refunds.FindAsync(refundId, cancellationToken)
                ?? throw new InvalidOperationException($"Refund {refundId} was never stored.");
            if (refund.Status != MerchantRefundStatus.Pending)
            {
                return refund;
            }

            var attempt = await attempts.FindAsync(refund.AttemptId, cancellationToken)
                ?? throw new InvalidOperationException($"Refund {refundId} is for payment {refund.AttemptId}, which was never stored.");
            var refundedAt = await rails.Require(attempt.Method)
                .RefundAsync(attempt.RailReference!, refund.Amount, refund.ProviderRefundId, cancellationToken);
            var now = time.GetUtcNow();
            refund.Complete(refundedAt, now);
            await refunds.SaveAsync(refund, [MerchantRefundPostings.Refunded(refund, GatewayProcessorProvider.ProviderName, now)], cancellationToken);
            return refund;
        }
    }

    /// <summary>
    /// The merchant's refunds of all its payments, newest first, <paramref name="limit"/> at a time (25 unless asked, 1 to 100).
    /// <paramref name="before"/> is the ID of the last refund shown: the ones after it follow.
    /// </summary>
    public async Task<MerchantRefundPage> ListForMerchantAsync(string clientId, Guid? before, int? limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ListPosition? after = null;
        if (before is { } shown)
        {
            var last = await refunds.FindAsync(shown, cancellationToken);
            after = last is not null && string.Equals(last.ClientId, clientId, StringComparison.Ordinal)
                ? new ListPosition(last.CreatedAt, last.RefundId)
                : throw new GatewayRuleException("INVALID_REQUEST", "before is the ID of a refund of yours.");
        }

        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var rows = await refunds.ListForMerchantAsync(clientId, after, size + 1, cancellationToken); // one more, to know whether any follow
        return new MerchantRefundPage([.. rows.Take(size)], rows.Count > size);
    }

    private async Task<PaymentOrder> FindOwnAsync(string clientId, Guid orderId, CancellationToken cancellationToken) =>
        await orders.FindAsync(orderId, cancellationToken) is { } order && string.Equals(order.ClientId, clientId, StringComparison.Ordinal)
            ? order
            : throw new ResourceNotFoundException("ORDER_NOT_FOUND", "The order does not exist.");

    /// <summary>
    /// The payment taken for the order and what a refund of it is judged on. A payment its merchant cannot refund whatever the amount is
    /// refused here: one it has not been paid for, one the processor did not take, or one the customer's bank has disputed.
    /// </summary>
    private async Task<(PaymentAttempt Taken, MerchantRefundFacts Facts)> ReadFactsAsync(PaymentOrder order, CancellationToken cancellationToken)
    {
        MerchantRefundRules.EnsureMerchantPaid(order.Status);
        var taken = await attempts.FindCapturedForOrderAsync(order.OrderId, cancellationToken);
        if (taken is not { Status: PaymentAttemptStatus.Captured, CapturedAt: { } takenAt })
        {
            throw new GatewayRuleException(
                "REFUND_NOT_SUPPORTED", "This payment was not taken by the gateway's own processor, so it cannot be refunded here.");
        }

        MerchantRefundRules.EnsureNotDisputed(await disputes.FindForAttemptAsync(taken.AttemptId, cancellationToken) is not null);
        var earlier = await refunds.ListForOrderAsync(order.OrderId, cancellationToken);

        // What the merchant owes is what the books say (refunds paid, disputes the network took back, less anything won back or taken
        // from a settlement) and the refunds still waiting. The waiting ones are read first: if one is booked between the two reads it
        // is counted twice for a moment, which only makes the limit stricter, never looser.
        var waiting = await refunds.GetPendingAmountAsync(order.ClientId, taken.Amount.Asset.Id, cancellationToken);
        var owed = waiting + await ledger.OwedAsync(order.ClientId, taken.Amount.Asset.Id, cancellationToken);
        return (taken, new MerchantRefundFacts(taken.Amount, takenAt, earlier.Sum(refund => refund.Amount.Amount), owed, time.GetUtcNow()));
    }

    /// <summary>The currency asked for, as the gateway knows it. A malformed or unknown code is refused like anywhere else in the API.</summary>
    private Asset Currency(string currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new GatewayRuleException("INVALID_REQUEST", "currency is required.");
        }

        var asset = catalog.Get(AssetId.Parse(currency));
        return asset.Kind == AssetKind.Fiat
            ? asset
            : throw new GatewayRuleException("REFUND_CURRENCY_MISMATCH", "A refund is made in the currency the customer paid in, never in crypto.");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund {RefundId} of order {OrderId} is not finished yet (the payment network or the database failed); it stays pending and is retried.")]
    private static partial void LogRefundWaiting(ILogger logger, Exception exception, Guid refundId, Guid orderId);
}
