using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Orders;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Application.Alerts.AlertText;

namespace FiatCryptoGateway.Application.OnRamp;

/// <summary>
/// An order the customer has paid whose merchant should have been paid and has not been. It waits with its crypto bought until its merchant
/// falls due on the payout schedule (M4, third part), and the gateway's own sweep then sends the crypto within seconds. One still
/// waiting <c>Gateway:Alerts:StuckPaymentAfterMinutes</c> after that means the sweep cannot finish: the custody partner or the database
/// is down, or the merchant has no wallet the crypto can go to. It is urgent, as a payment made in crypto stuck the same way is: the
/// customer has paid and the merchant has not been paid.
/// <para>
/// An order that is only waiting for a due time still to come is not stuck, however long that is, and is never reported. The wait is
/// counted from the time the merchant fell due, so a merchant on a daily schedule is not reported for the day or days its payment was
/// meant to wait; the order cannot fall due before its crypto was bought. An order that has no due time (bought before payout
/// schedules existed) is paid at once and is counted from its last change, which is its purchase.
/// </para>
/// The text carries no customer detail and no amount: a short order ID, the merchant and the time only.
/// </summary>
public sealed class OrderPayoutAlertChecks(IOrderStore orders, IOptions<AlertOptions> alerts, TimeProvider time) : IAlertCheck
{
    /// <summary>The most orders named at once; a flood is worth one look, not hundreds of lines.</summary>
    private const int MaximumPerKind = 200;

    public async Task<IReadOnlyList<AlertProblem>> FindAsync(CancellationToken cancellationToken)
    {
        var stuckAfter = TimeSpan.FromMinutes(alerts.Value.StuckPaymentAfterMinutes);
        var now = time.GetUtcNow();
        var late = new List<(PaymentOrder Order, TimeSpan Waiting)>();
        foreach (var orderId in await orders.FindByStatusAsync([OrderStatus.CryptoPurchased], cancellationToken))
        {
            // Read again, since the sweep may have sent it since the list was made.
            if (await orders.FindAsync(orderId, cancellationToken) is not { Status: OrderStatus.CryptoPurchased } order)
            {
                continue;
            }

            var waiting = now - PaidOutFrom(order);
            if (waiting >= stuckAfter)
            {
                late.Add((order, waiting));
            }
        }

        // The longest wait first.
        return [.. late
            .OrderByDescending(entry => entry.Waiting)
            .Take(MaximumPerKind)
            .Select(entry => new AlertProblem(
                $"order:stuck:{entry.Order.OrderId:N}:payout",
                AlertSeverity.Urgent,
                $"Order {Short(entry.Order.OrderId)} ({entry.Order.ClientId}) was paid for and its crypto bought, and the merchant fell due to be paid " +
                $"{Length(entry.Waiting)} ago, but has not been paid. The gateway keeps trying."))];
    }

    /// <summary>When the merchant could first have been paid: its due time, or for an order with none, the last change.</summary>
    private static DateTimeOffset PaidOutFrom(PaymentOrder order) => order.SettlementDueAt ?? order.Events[^1].OccurredAt;
}
