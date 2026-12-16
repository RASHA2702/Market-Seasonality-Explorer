using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Payments;

public sealed class CardDisputeConcurrencyException : Exception
{
    public CardDisputeConcurrencyException()
        : base("The dispute changed since it was loaded.")
    {
    }

    public CardDisputeConcurrencyException(string message)
        : base(message)
    {
    }

    public CardDisputeConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Card disputes the card network reports. A dispute is stored with its history, the merchant's notification and the journal
/// entry of the money the network took, in one transaction, so a crash can never record one without the others; each change
/// to it (the merchant's answer, the network's ruling) is saved the same way.
/// </summary>
public interface ICardDisputeStore
{
    /// <summary>
    /// Stores a new dispute with its history, notifications and journal entries. An identifier or network case already used,
    /// or a second dispute of one payment, is a programming error (<see cref="InvalidOperationException"/>).
    /// </summary>
    Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a changed dispute with the steps of its history that are new, the merchant's notifications and the journal
    /// entries of the change. Throws <see cref="CardDisputeConcurrencyException"/> if it changed since it was loaded.
    /// </summary>
    Task SaveAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken);

    Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken);

    /// <summary>The dispute the network gave this case identifier.</summary>
    Task<CardDispute?> FindByNetworkCaseAsync(string networkCaseId, CancellationToken cancellationToken);

    /// <summary>
    /// Up to <paramref name="limit"/> disputes still open whose deadline for an answer has come (at <paramref name="now"/> or before),
    /// the oldest deadline first. A time ahead of the clock lists the disputes that will be due by then, and those already past.
    /// </summary>
    Task<IReadOnlyList<CardDispute>> ListOpenPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>Disputes the network ruled on within [<paramref name="windowStart"/>, <paramref name="windowEnd"/>), by its clock, for the daily report.</summary>
    Task<IReadOnlyList<CardDispute>> ListDecidedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken);

    /// <summary>For a reviewer: up to <paramref name="limit"/> disputes still going (open or under review), whichever merchant's, the nearest deadline first.</summary>
    Task<IReadOnlyList<CardDispute>> ListOngoingAsync(int limit, CancellationToken cancellationToken);

    /// <summary>For a reviewer: the latest <paramref name="limit"/> disputes that ended (won or lost), whichever merchant's, the one that ended last first.</summary>
    Task<IReadOnlyList<CardDispute>> ListEndedAsync(int limit, CancellationToken cancellationToken);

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
/// The merchant answers the dispute with its evidence or accepts it; a dispute not answered by the network's deadline is
/// lost. The network's ruling closes it: for the merchant, the amount it took goes back to the processor and the merchant
/// no longer owes it; against the merchant, the merchant keeps owing it. Every change is judged and saved under the
/// merchant's refunds lock, so it never runs at the same time as a refund of the merchant's, and a request or ruling sent
/// again changes nothing.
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

    /// <summary>
    /// The merchant answers the dispute with <paramref name="evidence"/>, in its own words. The same answer sent again is the
    /// same answer and changes nothing; a different answer, or one after the deadline, is refused.
    /// </summary>
    public async Task<CardDispute> AnswerAsync(string clientId, Guid disputeId, string? evidence, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(clientId), cancellationToken))
        {
            var dispute = await GetAsync(clientId, disputeId, cancellationToken);
            if (dispute.WasAnsweredWith(evidence))
            {
                return dispute;
            }

            dispute.Answer(evidence, time.GetUtcNow());
            await disputes.SaveAsync(dispute, [], cancellationToken);
            LogDisputeAnswered(logger, dispute.DisputeId, dispute.OrderId, dispute.NetworkCaseId);
            return dispute;
        }
    }

    /// <summary>
    /// The merchant does not contest the dispute, which is lost at once. The same acceptance sent again changes nothing; a
    /// dispute that is not open, or whose deadline has passed, is refused.
    /// </summary>
    public async Task<CardDispute> AcceptAsync(string clientId, Guid disputeId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(clientId), cancellationToken))
        {
            var dispute = await GetAsync(clientId, disputeId, cancellationToken);
            if (dispute.WasAccepted)
            {
                return dispute;
            }

            dispute.Accept(time.GetUtcNow());
            await disputes.SaveAsync(dispute, [], cancellationToken);
            LogDisputeAccepted(logger, dispute.DisputeId, dispute.OrderId, dispute.NetworkCaseId, dispute.Amount);
            return dispute;
        }
    }

    /// <summary>
    /// Records the network's <paramref name="ruling"/>. A win gives the disputed amount back to the processor, which is booked
    /// as the merchant no longer owing it; a loss books nothing more. A ruling sent again, or a loss the gateway had already
    /// recorded (the merchant accepted, or the deadline passed), changes nothing. A ruling for a case the gateway has no
    /// record of, or one that contradicts how the dispute already ended, is refused.
    /// </summary>
    public async Task<CardDispute> ReceiveRulingAsync(CardDisputeRuling ruling, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ruling);
        var known = await disputes.FindByNetworkCaseAsync(ruling.NetworkCaseId, cancellationToken)
            ?? throw new GatewayRuleException("DISPUTE_UNKNOWN", "The gateway recorded no dispute with the case identifier this ruling gives.");

        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(known.ClientId), cancellationToken))
        {
            var dispute = await disputes.FindAsync(known.DisputeId, cancellationToken)
                ?? throw new InvalidOperationException($"Dispute {known.DisputeId} was stored and is gone.");
            if (dispute.HasEndedAs(ruling.Outcome))
            {
                return dispute;
            }

            var now = time.GetUtcNow();
            dispute.Rule(ruling, now);
            IReadOnlyList<JournalEntry> entries = dispute.Status == CardDisputeStatus.Won
                ? [CardDisputePostings.Won(dispute, GatewayProcessorProvider.ProviderName, now)]
                : [];
            await disputes.SaveAsync(dispute, entries, cancellationToken);
            if (dispute.Status == CardDisputeStatus.Won)
            {
                LogDisputeWon(logger, dispute.DisputeId, dispute.OrderId, dispute.NetworkCaseId, dispute.Amount);
            }
            else
            {
                LogDisputeLostByRuling(logger, dispute.DisputeId, dispute.OrderId, dispute.NetworkCaseId, dispute.Amount);
            }

            return dispute;
        }
    }

    /// <summary>
    /// Closes the disputes whose deadline passed with no answer: each is lost, as the card network treats it. At most
    /// <paramref name="limit"/> are closed in one pass; the number closed is returned. A dispute that changed meanwhile is left
    /// for the next pass.
    /// </summary>
    public async Task<int> CloseExpiredAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var due = await disputes.ListOpenPastDeadlineAsync(time.GetUtcNow(), limit, cancellationToken);
        var closed = 0;
        foreach (var candidate in due)
        {
            await using (await locks.AcquireAsync(OrderLockKeys.Refunds(candidate.ClientId), cancellationToken))
            {
                var dispute = await disputes.FindAsync(candidate.DisputeId, cancellationToken);
                var now = time.GetUtcNow();
                if (dispute is null || dispute.Status != CardDisputeStatus.Open || now < dispute.RespondBy)
                {
                    continue; // answered, accepted or ruled on since the list was read
                }

                dispute.Expire(now);
                try
                {
                    await disputes.SaveAsync(dispute, [], cancellationToken);
                }
                catch (CardDisputeConcurrencyException)
                {
                    continue; // another process changed it first; the next pass sees what became of it
                }

                closed++;
                LogDisputeExpired(logger, dispute.DisputeId, dispute.OrderId, dispute.NetworkCaseId, dispute.Amount, dispute.RespondBy);
            }
        }

        return closed;
    }

    /// <summary>
    /// For the alert check: up to <paramref name="limit"/> disputes still waiting for the merchant whose deadline is
    /// <paramref name="by"/> or earlier, so also those already past it that the sweep has not closed, the nearest deadline first.
    /// </summary>
    public Task<IReadOnlyList<CardDispute>> ListOpenDueByAsync(DateTimeOffset by, int limit, CancellationToken cancellationToken) =>
        disputes.ListOpenPastDeadlineAsync(by, limit, cancellationToken);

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

    /// <summary>For a reviewer, who only watches: any merchant's dispute.</summary>
    public async Task<CardDispute> GetForReviewAsync(Guid disputeId, CancellationToken cancellationToken) =>
        await disputes.FindAsync(disputeId, cancellationToken) ?? throw new ResourceNotFoundException("DISPUTE_NOT_FOUND", "The dispute does not exist.");

    /// <summary>For a reviewer: the disputes still going, of every merchant, the nearest deadline first.</summary>
    public Task<IReadOnlyList<CardDispute>> ListOngoingAsync(int limit, CancellationToken cancellationToken) => disputes.ListOngoingAsync(limit, cancellationToken);

    /// <summary>For a reviewer: the latest disputes that ended, of every merchant, the one that ended last first.</summary>
    public Task<IReadOnlyList<CardDispute>> ListEndedAsync(int limit, CancellationToken cancellationToken) => disputes.ListEndedAsync(limit, cancellationToken);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The card network opened dispute {NetworkCaseId} ({DisputeId}) on order {OrderId}: {Amount} taken back for {Reason}; the merchant may answer until {RespondBy}.")]
    private static partial void LogDisputeOpened(
        ILogger logger, Guid disputeId, Guid orderId, string networkCaseId, string amount, CardDisputeReason reason, DateTimeOffset respondBy);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The merchant answered dispute {NetworkCaseId} ({DisputeId}) on order {OrderId}; the card network decides.")]
    private static partial void LogDisputeAnswered(ILogger logger, Guid disputeId, Guid orderId, string networkCaseId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The merchant accepted dispute {NetworkCaseId} ({DisputeId}) on order {OrderId}: it is lost and the merchant keeps owing {Amount}.")]
    private static partial void LogDisputeAccepted(ILogger logger, Guid disputeId, Guid orderId, string networkCaseId, Money amount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Dispute {NetworkCaseId} ({DisputeId}) on order {OrderId} was not answered by {RespondBy}: it is lost and the merchant keeps owing {Amount}.")]
    private static partial void LogDisputeExpired(ILogger logger, Guid disputeId, Guid orderId, string networkCaseId, Money amount, DateTimeOffset respondBy);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The card network ruled for the merchant on dispute {NetworkCaseId} ({DisputeId}) on order {OrderId}: the {Amount} it took went back to the processor, and the merchant no longer owes it.")]
    private static partial void LogDisputeWon(ILogger logger, Guid disputeId, Guid orderId, string networkCaseId, Money amount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The card network ruled against the merchant on dispute {NetworkCaseId} ({DisputeId}) on order {OrderId}: it is lost and the merchant keeps owing {Amount}.")]
    private static partial void LogDisputeLostByRuling(ILogger logger, Guid disputeId, Guid orderId, string networkCaseId, Money amount);
}
