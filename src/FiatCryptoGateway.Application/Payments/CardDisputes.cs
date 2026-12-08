using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// Card disputes the card network reports. A dispute is stored with its history, the merchant's notification and the journal
/// entry of the money the network took, in one transaction, so a crash can never record one without the others.
/// </summary>
public interface ICardDisputeStore
{
    /// <summary>
    /// Stores a new dispute with its history, notifications and journal entries. An identifier or network case already used,
    /// or a second dispute of one payment, is a programming error (<see cref="InvalidOperationException"/>).
    /// </summary>
    Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken);

    /// <summary>The dispute of a payment, if its customer's bank has disputed it.</summary>
    Task<CardDispute?> FindForAttemptAsync(Guid attemptId, CancellationToken cancellationToken);

    /// <summary>The order's disputes, oldest first.</summary>
    Task<IReadOnlyList<CardDispute>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>The merchant's latest <paramref name="limit"/> disputes, newest first.</summary>
    Task<IReadOnlyList<CardDispute>> ListForMerchantAsync(string clientId, int limit, CancellationToken cancellationToken);

    /// <summary>Disputes the network opened within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by its clock, for the daily report.</summary>
    Task<IReadOnlyList<CardDispute>> ListOpenedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);
}

/// <summary>
/// Card disputes as the card network reports them. When a customer's bank disputes a card payment, the network takes the
/// disputed amount back from the processor at once and tells the gateway; the gateway records the dispute, books what the
/// network took as owed by the merchant, and tells the merchant. A notice the network sends again is the same dispute.
/// </summary>
public sealed partial class CardDisputeService(
    IOrderStore orders,
    IPaymentAttemptStore attempts,
    ICardDisputeStore disputes,
    IOrderLocks locks,
    TimeProvider time,
    ILogger<CardDisputeService> logger)
{
    /// <summary>
    /// Records the network's <paramref name="notice"/>. It is matched to the card payment by the network's own reference, and
    /// judged and recorded under the merchant's refunds lock, so a refund of the same payment is never decided at the same time.
    /// </summary>
    public async Task<CardDispute> ReceiveAsync(CardDisputeNotice notice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var matches = await attempts.ListCapturedByRailReferenceAsync(PaymentMethod.Card, notice.RailReference, cancellationToken);
        var payment = matches.Count switch
        {
            0 => throw new GatewayRuleException(
                "DISPUTE_PAYMENT_UNKNOWN", "The gateway's processor took no card payment with the network reference this dispute gives."),
            1 => matches[0],
            _ => throw new InvalidOperationException(
                $"{matches.Count} card payments have the network reference dispute {notice.NetworkCaseId} gives; a person has to match it."),
        };

        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(payment.ClientId), cancellationToken))
        {
            var existing = await disputes.FindForAttemptAsync(payment.AttemptId, cancellationToken);
            if (existing is not null)
            {
                return string.Equals(existing.NetworkCaseId, notice.NetworkCaseId, StringComparison.Ordinal)
                    ? existing
                    : throw new GatewayRuleException(
                        "DISPUTE_ALREADY_OPEN", $"This payment is already disputed (case {existing.NetworkCaseId}); a payment is disputed once.");
            }

            var order = await orders.FindAsync(payment.OrderId, cancellationToken)
                ?? throw new InvalidOperationException($"Payment {payment.AttemptId} is for order {payment.OrderId}, which was never stored.");
            CardDisputeRules.EnsureDisputable(payment, order.Status, notice);

            var now = time.GetUtcNow();
            var dispute = CardDispute.Open(Guid.NewGuid(), payment, notice, now);
            await disputes.AddAsync(dispute, [CardDisputePostings.Opened(dispute, GatewayProcessorProvider.ProviderName, now)], cancellationToken);
            LogDisputeOpened(logger, dispute.DisputeId, dispute.OrderId, dispute.NetworkCaseId, dispute.Amount.ToString(), dispute.Reason, dispute.RespondBy);
            return dispute;
        }
    }

    public async Task<CardDispute> GetAsync(string clientId, Guid disputeId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var dispute = await disputes.FindAsync(disputeId, cancellationToken);
        return dispute is not null && string.Equals(dispute.ClientId, clientId, StringComparison.Ordinal)
            ? dispute
            : throw new ResourceNotFoundException("DISPUTE_NOT_FOUND", "The dispute does not exist.");
    }

    public async Task<IReadOnlyList<CardDispute>> ListForOrderAsync(string clientId, Guid orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var order = await orders.FindAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.ClientId, clientId, StringComparison.Ordinal))
        {
            throw new ResourceNotFoundException("ORDER_NOT_FOUND", "The order does not exist.");
        }

        return await disputes.ListForOrderAsync(orderId, cancellationToken);
    }

    /// <summary>The merchant's latest <paramref name="limit"/> disputes, newest first.</summary>
    public Task<IReadOnlyList<CardDispute>> ListAsync(string clientId, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        return disputes.ListForMerchantAsync(clientId, limit, cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The card network opened dispute {NetworkCaseId} ({DisputeId}) on order {OrderId}: {Amount} taken back for {Reason}; the merchant may answer until {RespondBy}.")]
    private static partial void LogDisputeOpened(
        ILogger logger, Guid disputeId, Guid orderId, string networkCaseId, string amount, CardDisputeReason reason, DateTimeOffset respondBy);
}
