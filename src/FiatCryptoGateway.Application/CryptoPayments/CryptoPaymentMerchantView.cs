using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Domain.CryptoPayments;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>
/// What a merchant may see of a payment made in crypto. Review, rejection and freezing all appear as <c>OnHold</c> with the
/// reason <c>ON_HOLD</c>, and consecutive on-hold steps collapse into one, so nothing a merchant receives reveals that a
/// payment was rejected or reported (which could tip off the customer). The merchant's events are numbered 1, 2, 3 ... on
/// their own, because gaps in the internal numbering would show that hidden steps happened. Reviewers use the full view.
/// Why a deposit was refunded (the wrong amount, or too late) is not a secret, and is shown.
/// </summary>
public static class CryptoPaymentMerchantView
{
    public static string Status(CryptoPaymentStatus status) => IsHold(status) ? MerchantView.OnHold : status.ToString();

    public static IReadOnlyList<MerchantEvent> Events(CryptoPaymentOrder payment) =>
        Visible(payment).Select(visible => visible.Event).ToList().AsReadOnly();

    /// <summary>
    /// The merchant's events, each with the sequence number of the payment event it came from. Events are only ever
    /// appended, and whether one is visible depends only on that event, so the numbering never changes. Each event starts
    /// where the one before it ended, so dropping the steps between two hold states is enough to collapse a run of them.
    /// </summary>
    internal static IReadOnlyList<(MerchantEvent Event, int SourceSequence)> Visible(CryptoPaymentOrder payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var visible = new List<(MerchantEvent Event, int SourceSequence)>();
        foreach (var step in payment.Events)
        {
            if (Describe(step, visible.Count + 1) is { } merchantEvent)
            {
                visible.Add((merchantEvent, step.Sequence));
            }
        }

        return visible.AsReadOnly();
    }

    /// <summary>The merchant-visible form of one event, or null when it moves between two states a merchant sees alike.</summary>
    private static MerchantEvent? Describe(CryptoPaymentEvent step, int merchantSequence)
    {
        var from = step.From is { } previous ? Status(previous) : null;
        var to = Status(step.To);
        if (from == to)
        {
            return null;
        }

        var reason = IsHold(step.To) ? MerchantView.OnHoldReason
            : step.From is { } held && IsHold(held) && step.To == CryptoPaymentStatus.RefundPending ? MerchantView.RefundStartedReason
            : step.Reason;
        return new MerchantEvent(merchantSequence, from, to, step.OccurredAt, reason);
    }

    private static bool IsHold(CryptoPaymentStatus status) =>
        status is CryptoPaymentStatus.ComplianceReview or CryptoPaymentStatus.ComplianceRejected or CryptoPaymentStatus.Frozen;
}
