using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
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
    private const int SweepBatch = 50;

    public async Task<MerchantRefund> RefundAsync(string clientId, Guid orderId, RefundCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(command);
        var requested = new Money(command.Amount, Currency(command.Currency));

        MerchantRefund refund;
        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(clientId), cancellationToken))
        {
            var order = await orders.FindAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.ClientId, clientId, StringComparison.Ordinal))
            {
                throw new ResourceNotFoundException("ORDER_NOT_FOUND", "The order does not exist.");
            }

            MerchantRefundRules.EnsureMerchantPaid(order.Status);
            var taken = await attempts.FindCapturedForOrderAsync(orderId, cancellationToken);
            if (taken is not { Status: PaymentAttemptStatus.Captured, CapturedAt: { } takenAt })
            {
                throw new GatewayRuleException(
                    "REFUND_NOT_SUPPORTED", "This payment was not taken by the gateway's own processor, so it cannot be refunded here.");
            }

            MerchantRefundRules.EnsureNotDisputed(await disputes.FindForAttemptAsync(taken.AttemptId, cancellationToken) is not null);
            var earlier = await refunds.ListForOrderAsync(orderId, cancellationToken);

            // What the merchant owes is what the books say (refunds paid, disputes the network took back, less anything won back or taken
            // from a settlement) and the refunds still waiting. The waiting ones are read first: if one is booked between the two reads it
            // is counted twice for a moment, which only makes the limit stricter, never looser.
            var waiting = await refunds.GetPendingAmountAsync(clientId, taken.Amount.Asset.Id, cancellationToken);
            var owed = waiting + await ledger.OwedAsync(clientId, taken.Amount.Asset.Id, cancellationToken);
            var now = time.GetUtcNow();
            MerchantRefundRules.EnsureAllowed(
                options.Value.ToPolicy(),
                new MerchantRefundFacts(taken.Amount, takenAt, earlier.Sum(earlierRefund => earlierRefund.Amount.Amount), owed, requested, now));

            var refundId = Guid.NewGuid();
            refund = MerchantRefund.Request(
                refundId, orderId, taken.AttemptId, clientId, requested, command.Reason, PaymentIdentifiers.MerchantRefund(refundId), now);
            await refunds.AddAsync(refund, cancellationToken);
        }

        // From here the refund is recorded and the merchant's request has succeeded, whatever happens next: if the network or
        // the database fails, the refund stays pending and the sweep finishes it. Failing the request instead would invite the
        // merchant to ask again, and a second refund could give the customer the money twice.
        return await TrySendAsync(refund, cancellationToken);
    }

    public async Task<IReadOnlyList<MerchantRefund>> ListAsync(string clientId, Guid orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var order = await orders.FindAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.ClientId, clientId, StringComparison.Ordinal))
        {
            throw new ResourceNotFoundException("ORDER_NOT_FOUND", "The order does not exist.");
        }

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
