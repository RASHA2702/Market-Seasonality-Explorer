using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// Gathers what the risk rules need to judge a payment about to be tried (how often this card or address has been tried,
/// how busy the merchant is, what the merchant has taken in the last 24 hours) from the processor's own records, and which limits
/// the merchant is on from the merchant directory, and asks <see cref="PaymentRiskRules"/>. It decides nothing itself. Two
/// payments of one merchant must be judged one at a time, so the caller holds the merchant's lock around this and the saving of
/// the attempt.
/// </summary>
public sealed class PaymentRiskEvaluator(IPaymentAttemptStore attempts, MerchantDirectory merchants, IOptions<RiskOptions> options)
{
    /// <summary>The rolling day the merchant's volume is counted over.</summary>
    public static readonly TimeSpan MerchantDay = TimeSpan.FromHours(24);

    public async Task<RiskDecision> EvaluateAsync(PaymentOrder order, PaymentInstrument instrument, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(instrument);
        var policy = options.Value.ToPolicy();
        var amount = order.Quote.SourceAmount;

        // Only a card or a UPI address is counted by its own tries: the name of a bank is shared by all its customers.
        var instrumentTries = instrument.IdentifiesCustomer
            ? (await attempts.GetInstrumentActivityAsync(instrument.Method, instrument.Label, now - policy.InstrumentWindow, cancellationToken)).Tries
            : 0;
        var merchantActivity = await attempts.GetMerchantActivityAsync(
            order.ClientId, amount.Asset.Id, now - policy.MerchantWindow, now - MerchantDay, cancellationToken);
        var tier = await merchants.TierAsync(order.ClientId, cancellationToken);

        return PaymentRiskRules.Evaluate(
            policy,
            new RiskFacts(tier, amount, instrument.Method, instrument.IssuerCountry, instrumentTries, merchantActivity.Tries, merchantActivity.Volume));
    }
}
