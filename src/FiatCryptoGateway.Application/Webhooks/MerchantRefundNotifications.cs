using System.Text.Json;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Webhooks;

/// <summary>
/// Tells the merchant how its refunds go: one notification for each step in a refund's history (recorded, then returned to
/// the customer), signed and delivered like order notifications, one at a time per refund, in sequence.
/// </summary>
public static class MerchantRefundNotifications
{
    public const string StatusChanged = "refund.status_changed";
    public const string RefundAggregate = "refund";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One message per event after the first <paramref name="storedEvents"/>.</summary>
    public static IReadOnlyList<OutboxMessage> ForNewEvents(MerchantRefund refund, int storedEvents)
    {
        ArgumentNullException.ThrowIfNull(refund);
        var messages = new List<OutboxMessage>();
        foreach (var refundEvent in refund.Events.Where(refundEvent => refundEvent.Sequence > storedEvents))
        {
            var messageId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(
                new StatusChangedNotification(
                    messageId,
                    StatusChanged,
                    refundEvent.OccurredAt,
                    new StatusChangedData(
                        refund.RefundId,
                        refund.OrderId,
                        refundEvent.Sequence,
                        refundEvent.To.ToString(),
                        refundEvent.From?.ToString(),
                        refund.Amount.ToFixedString(),
                        refund.Amount.Asset.Id.ToString(),
                        refundEvent.OccurredAt)),
                Json);
            messages.Add(new OutboxMessage(
                messageId, refund.ClientId, RefundAggregate, refund.RefundId, refundEvent.Sequence, StatusChanged, payload, 0, refundEvent.OccurredAt));
        }

        return messages.AsReadOnly();
    }

    private sealed record StatusChangedNotification(Guid Id, string Type, DateTimeOffset CreatedAt, StatusChangedData Data);

    private sealed record StatusChangedData(
        Guid RefundId,
        Guid OrderId,
        int Sequence,
        string Status,
        string? PreviousStatus,
        string Amount,
        string Currency,
        DateTimeOffset OccurredAt);
}
