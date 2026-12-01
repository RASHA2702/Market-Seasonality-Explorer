using System.Text.Json;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.CryptoPayments;

namespace FiatCryptoGateway.Application.Webhooks;

/// <summary>
/// Builds merchant notifications from a payment's events, using the merchant view (no compliance detail). The messages
/// are signed and delivered like order notifications, one at a time per payment, in sequence.
/// </summary>
public static class CryptoPaymentNotifications
{
    public const string StatusChanged = "crypto_payment.status_changed";
    public const string PaymentAggregate = "crypto_payment";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// One message per new event a merchant can see (events after the first <paramref name="storedEvents"/>); events
    /// invisible to merchants produce none. The payload's <c>sequence</c> is the merchant's own event number, matching the
    /// payment's events in the API; the message keeps the internal number for ordering.
    /// </summary>
    public static IReadOnlyList<OutboxMessage> ForNewEvents(CryptoPaymentOrder payment, int storedEvents)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var messages = new List<OutboxMessage>();
        foreach (var (visible, sourceSequence) in CryptoPaymentMerchantView.Visible(payment).Where(v => v.SourceSequence > storedEvents))
        {
            var messageId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(
                new StatusChangedNotification(
                    messageId,
                    StatusChanged,
                    visible.OccurredAt,
                    new StatusChangedData(payment.PaymentId, visible.Sequence, visible.To, visible.From, visible.Reason, visible.OccurredAt)),
                Json);
            messages.Add(new OutboxMessage(
                messageId, payment.ClientId, PaymentAggregate, payment.PaymentId, sourceSequence, StatusChanged, payload, 0, visible.OccurredAt));
        }

        return messages.AsReadOnly();
    }

    private sealed record StatusChangedNotification(Guid Id, string Type, DateTimeOffset CreatedAt, StatusChangedData Data);

    private sealed record StatusChangedData(
        Guid PaymentId,
        int Sequence,
        string Status,
        string? PreviousStatus,
        string Reason,
        DateTimeOffset OccurredAt);
}
