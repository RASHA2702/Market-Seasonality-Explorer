using System.Text.Json;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Application.Webhooks;

/// <summary>
/// Tells the merchant about card disputes: one notification for each step in a dispute's history (opened, answered, won or
/// lost), signed and delivered like order notifications, one at a time per dispute, in sequence.
/// </summary>
public static class CardDisputeNotifications
{
    public const string StatusChanged = "dispute.status_changed";
    public const string DisputeAggregate = "dispute";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One message per event after the first <paramref name="storedEvents"/>.</summary>
    public static IReadOnlyList<OutboxMessage> ForNewEvents(CardDispute dispute, int storedEvents)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        var messages = new List<OutboxMessage>();
        foreach (var disputeEvent in dispute.Events.Where(disputeEvent => disputeEvent.Sequence > storedEvents))
        {
            var messageId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(
                new StatusChangedNotification(
                    messageId,
                    StatusChanged,
                    disputeEvent.OccurredAt,
                    new StatusChangedData(
                        dispute.DisputeId,
                        dispute.OrderId,
                        disputeEvent.Sequence,
                        disputeEvent.To.ToString(),
                        disputeEvent.From?.ToString(),
                        dispute.Amount.ToFixedString(),
                        dispute.Amount.Asset.Id.ToString(),
                        dispute.Reason.ToString(),
                        disputeEvent.Reason,
                        dispute.RespondBy,
                        disputeEvent.OccurredAt)),
                Json);
            messages.Add(new OutboxMessage(
                messageId, dispute.ClientId, DisputeAggregate, dispute.DisputeId, disputeEvent.Sequence, StatusChanged, payload, 0, disputeEvent.OccurredAt));
        }

        return messages.AsReadOnly();
    }

    private sealed record StatusChangedNotification(Guid Id, string Type, DateTimeOffset CreatedAt, StatusChangedData Data);

    private sealed record StatusChangedData(
        Guid DisputeId,
        Guid OrderId,
        int Sequence,
        string Status,
        string? PreviousStatus,
        string Amount,
        string Currency,
        string Reason,
        string Cause,
        DateTimeOffset RespondBy,
        DateTimeOffset OccurredAt);
}
