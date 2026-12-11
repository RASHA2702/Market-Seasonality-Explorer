using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// Sandbox only: a customer's bank disputes a card payment. The simulated card network opens the dispute and takes the money
/// back, and its notice reaches the gateway the way a real network's would. Nothing here can move real money.
/// </summary>
public sealed class SandboxDisputeSimulator(IOrderStore orders, IPaymentAttemptStore attempts, SandboxCardRail network, CardDisputeService disputes)
{
    /// <summary>
    /// Disputes the card payment of the merchant's completed order: <paramref name="amount"/> (in the currency the customer
    /// paid), or by default all the customer has not had back. Asked again, it returns the dispute already open. What the
    /// gateway would refuse is refused before the network is asked, so a refused simulation leaves the network as it was.
    /// </summary>
    public async Task<CardDispute> OpenAsync(string clientId, Guid orderId, decimal? amount, CardDisputeReason reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var order = await orders.FindAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.ClientId, clientId, StringComparison.Ordinal))
        {
            throw new ResourceNotFoundException("ORDER_NOT_FOUND", "The order does not exist.");
        }

        var payment = await attempts.FindCapturedForOrderAsync(orderId, cancellationToken);
        if (payment is not { Method: PaymentMethod.Card, Status: PaymentAttemptStatus.Captured })
        {
            throw new GatewayRuleException(
                "DISPUTE_NOT_SUPPORTED", "Only a card payment the gateway's own processor took can be disputed in the sandbox.");
        }

        if (order.Status != OrderStatus.Completed)
        {
            throw new GatewayRuleException(
                "DISPUTE_NOT_SUPPORTED", "In the sandbox a payment is disputed once its order is completed and you have been paid for it.");
        }

        if (!network.Knows(payment.RailReference!))
        {
            throw new GatewayRuleException(
                "DISPUTE_NOT_SUPPORTED",
                "The sandbox card network no longer knows this payment: it forgets its payments when the API restarts, so the payment cannot be disputed in the sandbox.");
        }

        var requested = amount is { } value ? new Money(value, payment.Amount.Asset) : null;
        var notice = await network.OpenDisputeAsync(payment.RailReference!, requested, reason, cancellationToken);
        return await disputes.ReceiveAsync(notice, cancellationToken);
    }

    /// <summary>
    /// The simulated card network rules on the merchant's dispute, for or against it, and its ruling reaches the gateway the
    /// way a real network's would. Asked again for the way the dispute already ended, it returns the dispute. What the
    /// gateway would refuse (a win for a dispute the merchant has not answered, say) is refused before the network is asked,
    /// so a refused simulation leaves the network as it was.
    /// </summary>
    public async Task<CardDispute> DecideAsync(string clientId, Guid disputeId, CardDisputeOutcome outcome, CancellationToken cancellationToken)
    {
        var dispute = await disputes.GetAsync(clientId, disputeId, cancellationToken);
        if (!dispute.HasEndedAs(outcome))
        {
            // Tried on a copy, so what the gateway would refuse is refused here and the network never rules on it.
            dispute.Copy().Rule(new CardDisputeRuling(dispute.NetworkCaseId, outcome, dispute.OpenedAt), dispute.OpenedAt);
        }

        var payment = await attempts.FindAsync(dispute.AttemptId, cancellationToken)
            ?? throw new InvalidOperationException($"Dispute {dispute.DisputeId} is of payment {dispute.AttemptId}, which was never stored.");
        if (!network.Knows(payment.RailReference!))
        {
            throw new GatewayRuleException(
                "DISPUTE_NOT_SUPPORTED",
                "The sandbox card network no longer knows this payment: it forgets its payments when the API restarts, so it cannot rule on this dispute.");
        }

        var ruling = await network.DecideDisputeAsync(payment.RailReference!, outcome, cancellationToken);
        return await disputes.ReceiveRulingAsync(ruling, cancellationToken);
    }
}
