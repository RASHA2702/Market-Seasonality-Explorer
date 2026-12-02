using System.Text.Json;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Application.Payouts;

/// <summary>
/// Tells a merchant about every change to its payout destinations: a registration (so a destination added without its
/// knowledge, for example with a stolen key, can be disabled during its cooling-off period), a decision and a withdrawal.
/// Notifications use the merchant's view: the masked destination and the status, never the name the bank holds, the screening,
/// the reviewer or their reasons.
/// </summary>
public static class PayoutDestinationNotifications
{
    public const string DestinationAggregate = "payout_destination";
    public const string StatusChanged = "payout_destination.status_changed";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One message per destination history entry beyond the counts already stored in <paramref name="storedActions"/>.</summary>
    public static IReadOnlyList<OutboxMessage> ForNewActions(MerchantPayouts payouts, IReadOnlyDictionary<Guid, int> storedActions)
    {
        ArgumentNullException.ThrowIfNull(payouts);
        ArgumentNullException.ThrowIfNull(storedActions);
        var messages = new List<OutboxMessage>();
        foreach (var destination in payouts.Destinations)
        {
            var stored = storedActions.GetValueOrDefault(destination.DestinationId);
            foreach (var action in destination.History.Where(action => action.Sequence > stored))
            {
                var messageId = Guid.NewGuid();
                var payload = JsonSerializer.Serialize(
                    new DestinationNotification(
                        messageId,
                        StatusChanged,
                        action.OccurredAt,
                        new DestinationData(
                            destination.DestinationId,
                            destination.Kind.ToString(),
                            destination.Display,
                            destination.Label,
                            StatusAfter(action, destination),
                            destination.UsableFrom,
                            action.Sequence,
                            action.OccurredAt)),
                    Json);
                messages.Add(new OutboxMessage(
                    messageId, payouts.ClientId, DestinationAggregate, destination.DestinationId, action.Sequence, StatusChanged, payload, 0, action.OccurredAt));
            }
        }

        return messages.AsReadOnly();
    }

    /// <summary>The status a merchant saw right after <paramref name="action"/>, worked out from the history itself.</summary>
    private static string StatusAfter(PayoutDestinationAction action, PayoutDestination destination) => action.Kind switch
    {
        PayoutDestinationActionKind.Registered when IsClean(destination) => action.OccurredAt < destination.UsableFrom ? "CoolingOff" : "Active",
        PayoutDestinationActionKind.Registered => "UnderReview",
        PayoutDestinationActionKind.Approved => action.OccurredAt < destination.UsableFrom ? "CoolingOff" : "Active",
        PayoutDestinationActionKind.Rejected => "NotAccepted",
        _ => "Disabled",
    };

    /// <summary>Whether the destination was approved on registration, with no reviewer: it was in the merchant's name and clean.</summary>
    private static bool IsClean(PayoutDestination destination) =>
        destination.Risk == DestinationRisk.Low && destination.NameMatch == NameMatch.Matched;

    private sealed record DestinationNotification(Guid Id, string Type, DateTimeOffset CreatedAt, DestinationData Data);

    private sealed record DestinationData(
        Guid DestinationId,
        string Kind,
        string Display,
        string? Label,
        string Status,
        DateTimeOffset UsableFrom,
        int Sequence,
        DateTimeOffset OccurredAt);
}
