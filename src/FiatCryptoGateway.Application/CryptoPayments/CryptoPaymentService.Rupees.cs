using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payouts;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>
/// What sending a payout came to: the payout the network holds for the attempt, named after the account it goes to.
/// <see cref="TakenFor"/> is set when that is not the account it was just sent to, but another of the merchant's: the network had
/// already taken the same attempt for that one, and its answer was lost.
/// </summary>
internal sealed record SentPayout(RupeePayout Payout, PayoutDestination? TakenFor);

/// <summary>
/// The merchant paid in rupees: once the payment is approved, the customer's stablecoin is sold on the exchange, and the merchant's
/// share, fixed in the quote, is sent over the payout network the quote chose, to the bank account or UPI address the payment was
/// created for. A payout that fails for a reason that can pass is sent again after a while, a few times; any other failure waits
/// for a person. The merchant is owed the rupees until the network confirms them.
/// </summary>
public sealed partial class CryptoPaymentService
{
    /// <summary>The merchant's bank account and UPI address in use now, and the payout networks that can reach them.</summary>
    private sealed record UsablePayouts(RupeeSettlementPolicy Policy, PayoutDestination? BankAccount, PayoutDestination? UpiAddress)
    {
        /// <summary>The destination the quote's network pays into: a UPI address for UPI, a bank account for the others.</summary>
        public PayoutDestination For(CryptoPaymentQuote quote) =>
            (quote.Settlement as RupeeTerms)?.Rail == PayoutRail.Upi ? UpiAddress! : BankAccount!;
    }

    /// <summary>Whether the merchant asked to be paid in rupees. Anything but nothing or rupees is refused.</summary>
    private static bool SettlesInRupees(string? settleIn) =>
        string.IsNullOrEmpty(settleIn) ? false
        : string.Equals(settleIn, RupeeSettlementOptions.Currency, StringComparison.OrdinalIgnoreCase) ? true
        : throw new GatewayRuleException("UNSUPPORTED_SETTLEMENT", $"A merchant can be paid in the stablecoin the customer pays (leave settleIn out) or in {RupeeSettlementOptions.Currency}.");

    /// <summary>
    /// The payout networks the merchant can be paid over now: UPI needs a UPI address in use, the others a bank account in use. The
    /// quote then picks the first, in the configured order, whose limits hold what the merchant is left with.
    /// </summary>
    private async Task<UsablePayouts> UsablePayoutDestinationsAsync(string clientId, CancellationToken cancellationToken)
    {
        var bankAccount = await destinations.CurrentAsync(clientId, PayoutDestinationKind.BankAccount, cancellationToken);
        var upiAddress = await destinations.CurrentAsync(clientId, PayoutDestinationKind.UpiAddress, cancellationToken);
        if (bankAccount is null && upiAddress is null)
        {
            throw new GatewayRuleException(
                "NO_PAYOUT_DESTINATION", "There is no bank account or UPI address in use to pay the merchant into. Register one and wait until it is active.");
        }

        var policy = rupeeSettlement.Value.ToPolicy();
        var reachable = policy.Rails.Where(rule => rule.Rail == PayoutRail.Upi ? upiAddress is not null : bankAccount is not null).ToList();
        if (reachable.Count == 0)
        {
            throw new GatewayRuleException("PAYOUT_AMOUNT_NOT_SUPPORTED", "No payout network can take the amount the merchant would be left with.");
        }

        return new UsablePayouts(policy with { Rails = reachable.AsReadOnly() }, bankAccount, upiAddress);
    }

    /// <summary>Sells everything the customer paid. What the exchange pays does not change what the merchant is owed.</summary>
    private async Task<Step?> SellAsync(CryptoPaymentOrder payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var sale = await providers.Exchange.SellAsync(payment, cancellationToken);
        payment.RecordSale(sale, now);
        return new Step([CryptoPaymentPostings.Sold(payment, sale, payment.DepositProvider!, now)], Again: true);
    }

    /// <summary>
    /// Sends the merchant's rupees to the destination the payment was created for, as long as it is still approved: one the merchant
    /// or a reviewer withdrew is never paid into, and the payment waits for a person. One the merchant has since replaced is still
    /// its own, checked account, so a payment already on its way is completed there.
    /// </summary>
    private async Task<Step?> SendPayoutAsync(CryptoPaymentOrder payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await SendToDestinationAsync(payment, payment.PayoutDestinationId, cancellationToken) is not { } sent)
        {
            LogPayoutDestinationWithdrawn(logger, payment.PaymentId);
            return null;
        }

        if (sent.TakenFor is { } account)
        {
            payment.RecordPayoutFound(sent.Payout, account, now);
        }
        else
        {
            payment.RecordPayoutInitiated(sent.Payout, now);
        }

        return new Step([], Again: true);
    }

    /// <summary>
    /// For a person's decision (<see cref="CryptoPaymentReviewService"/>): sends the payout now to <paramref name="destinationId"/>
    /// (the payment's own for a retry, the merchant's current one for a redirect), without the wait and the limit of the retries the
    /// gateway makes by itself. Nothing about the payment changes here: the caller records the decision and the payout together, or
    /// the payout alone when the network had already taken it for another account (<see cref="SentPayout.TakenFor"/>).
    /// Returns null, and sends nothing, when that destination is not one of the merchant's approved ones.
    /// </summary>
    internal Task<SentPayout?> SendPayoutForReviewerAsync(CryptoPaymentOrder payment, Guid destinationId, CancellationToken cancellationToken) =>
        SendToDestinationAsync(payment, destinationId, cancellationToken);

    /// <summary>
    /// Sends the merchant's share over the quoted network to <paramref name="destinationId"/>, if it is one of the merchant's approved
    /// destinations, and returns what the network holds; otherwise sends nothing and returns null. The network says whose account its
    /// payout goes to, and that is what is returned: after an answer that was lost, it can be another than the one asked for. An
    /// account that is not the merchant's is refused, and nothing is recorded.
    /// </summary>
    private async Task<SentPayout?> SendToDestinationAsync(CryptoPaymentOrder payment, Guid? destinationId, CancellationToken cancellationToken)
    {
        var terms = (RupeeTerms)payment.Quote.Settlement;
        var destination = destinationId is { } id ? await destinations.FindAsync(payment.ClientId, id, cancellationToken) : null;
        if (destination?.Status != PayoutDestinationStatus.Approved)
        {
            return null;
        }

        // The attempt's number makes the send idempotent: asked again after a crash or a lost answer, the network returns the payout it
        // already sent. The number stays the same for another destination too, or the merchant could be paid twice.
        var attempt = payment.PayoutAttempts + 1;
        var sent = await providers.Payouts.SendAsync(
            new PayoutRequest(payment.PaymentId, attempt, terms.Rail, terms.Amount, destination.Reference, destination.Display), cancellationToken);
        PayoutDestination? takenFor = null;
        if (!string.Equals(sent.BeneficiaryReference, destination.Reference, StringComparison.Ordinal))
        {
            takenFor = await destinations.FindByReferenceAsync(payment.ClientId, sent.BeneficiaryReference, cancellationToken)
                ?? throw new GatewayRuleException(
                    "PAYOUT_MISMATCH",
                    $"The payout network holds this payout ({sent.Reference}) for an account that is not one of the merchant's. Nothing was recorded; ask the payout partner about it.");
            LogPayoutFoundElsewhere(logger, attempt, payment.PaymentId, takenFor.DestinationId, destination.DestinationId);
        }

        var payout = new RupeePayout(
            sent.Provider,
            sent.Reference,
            payment.PaymentId,
            terms.Rail,
            terms.Amount,
            sent.NetworkFeePaid,
            (takenFor ?? destination).Display,
            sent.InitiatedAt,
            CompletedAt: null);
        return new SentPayout(payout, takenFor);
    }

    /// <summary>Asks the network how the payout is going. It is booked as paid only once the network confirms it.</summary>
    private async Task<Step?> FollowPayoutAsync(CryptoPaymentOrder payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var payout = payment.Payout!;
        var progress = await providers.Payouts.GetProgressAsync(payout.Reference, cancellationToken);
        switch (progress.Outcome)
        {
            case PayoutOutcome.Completed:
                payment.RecordPayoutCompleted(payout.Reference, now, progress.At);
                return new Step([CryptoPaymentPostings.PayoutCompleted(payment, payment.Payout!, payment.Sale!.Provider, now)], Again: false);

            case PayoutOutcome.Failed:
                LogPayoutFailed(logger, payment.PaymentId, payment.PayoutAttempts, payout.Rail, progress.FailureCode);
                payment.RecordPayoutFailed(PayoutFailureReasons.For(progress.FailureCode), now);
                return new Step([], Again: false);

            default:
                return null;
        }
    }

    /// <summary>
    /// Sends a failed payout again once the wait after the failure is over, if the failure can pass and attempts are left. Otherwise
    /// the payment waits for a person, still owing the merchant its rupees.
    /// </summary>
    private async Task<Step?> RetryPayoutAsync(CryptoPaymentOrder payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = rupeeSettlement.Value;
        var failure = payment.Events[^1];
        if (!PayoutFailureReasons.IsWorthRetrying(failure.Reason) || payment.PayoutAttempts >= settings.MaximumPayoutAttempts ||
            now - failure.OccurredAt < settings.PayoutRetryAfter)
        {
            return null;
        }

        return await SendPayoutAsync(payment, now, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Crypto payment {PaymentId} was sold, but the payout destination it was created for is no longer approved; nothing is sent and a person has to decide.")]
    private static partial void LogPayoutDestinationWithdrawn(ILogger logger, Guid paymentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The payout network had already taken payout attempt {Attempt} for crypto payment {PaymentId}, for destination {TakenFor} and not for {SentTo}: an earlier answer was lost. It is recorded for the destination it goes to.")]
    private static partial void LogPayoutFoundElsewhere(ILogger logger, int attempt, Guid paymentId, Guid takenFor, Guid sentTo);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Payout attempt {Attempt} for crypto payment {PaymentId} over {Rail} failed with the network's code {NetworkCode}.")]
    private static partial void LogPayoutFailed(ILogger logger, Guid paymentId, int attempt, PayoutRail rail, string? networkCode);
}
