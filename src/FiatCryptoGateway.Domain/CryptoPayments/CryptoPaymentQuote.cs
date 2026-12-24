using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Pricing;

namespace FiatCryptoGateway.Domain.CryptoPayments;

/// <summary>
/// How a merchant is paid for a payment the customer made in crypto. Only <see cref="CryptoPaymentQuoteCalculator"/>
/// creates these, so the figures always add up.
/// </summary>
public abstract record SettlementTerms
{
    /// <summary>What the merchant receives, in the asset it is paid in.</summary>
    public abstract Money Amount { get; init; }
}

/// <summary>
/// The merchant is paid in the stablecoin the customer sent, to its settlement wallet on the same network. The service
/// fee, the GST on it and the network fee are taken from that stablecoin, so
/// <c>PayAmount = ServiceFee + Gst + NetworkFee + Amount</c>. (The GST is worked out on the stablecoin amount, and the
/// accountant converts it to rupees from the rate and time kept with the quote.)
/// </summary>
/// <param name="ServiceFee">The gateway's fee, in the stablecoin.</param>
/// <param name="Gst">The GST on the fee, in the stablecoin; owed to the tax authority, not revenue.</param>
/// <param name="NetworkFee">What sending to the merchant costs, recovered in the stablecoin.</param>
/// <param name="Amount">What the merchant receives.</param>
public sealed record StablecoinTerms(Money ServiceFee, Money Gst, Money NetworkFee, Money Amount) : SettlementTerms;

/// <summary>The networks a merchant's rupees can be paid out over.</summary>
public enum PayoutRail
{
    Upi,
    Imps,
    Neft,
    Rtgs,
}

public static class PayoutRails
{
    /// <summary>The kind of destination a network pays into: a UPI address for UPI, a bank account for IMPS, NEFT and RTGS.</summary>
    public static Payouts.PayoutDestinationKind DestinationKind(this PayoutRail rail) =>
        rail == PayoutRail.Upi ? Payouts.PayoutDestinationKind.UpiAddress : Payouts.PayoutDestinationKind.BankAccount;
}

/// <summary>One payout network's limits and charge, in rupees. The amount the merchant is left with has to be within the limits.</summary>
public sealed record PayoutRailRule(PayoutRail Rail, decimal MinimumAmount, decimal MaximumAmount, decimal Fee);

/// <summary>
/// How a merchant paid in rupees is charged, beyond the service fee and the GST on it: the spread on selling the stablecoin
/// for rupees, and the payout networks, tried in the order given (the first whose limits hold the amount the merchant would be
/// left with, after that network's own charge, is used).
/// </summary>
/// <param name="Currency">The currency the merchant is paid in: the price must be in it.</param>
/// <param name="SpreadBasisPoints">The gateway's margin on the conversion, taken from the price (50 is 0.5%).</param>
/// <param name="Rails">The payout networks, most preferred first.</param>
public sealed record RupeeSettlementPolicy(string Currency, int SpreadBasisPoints, IReadOnlyList<PayoutRailRule> Rails)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Currency);
        ArgumentNullException.ThrowIfNull(Rails);
        if (SpreadBasisPoints is < 0 or > 2_000)
        {
            throw new GatewayRuleException("INVALID_POLICY", "The spread must be from 0 to 2,000 basis points.");
        }

        if (Rails.Count == 0 || Rails.Select(rule => rule.Rail).Distinct().Count() != Rails.Count)
        {
            throw new GatewayRuleException("INVALID_POLICY", "At least one payout network is needed, and each only once.");
        }

        if (Rails.Any(rule => rule.MinimumAmount < 0 || rule.MaximumAmount < rule.MinimumAmount || rule.Fee < 0))
        {
            throw new GatewayRuleException("INVALID_POLICY", "A payout network needs limits that make sense and a charge that is not negative.");
        }
    }
}

/// <summary>
/// The merchant is paid in rupees, to its bank account or UPI address. The stablecoin the customer paid is sold for rupees on an
/// exchange; the merchant's share is fixed here, when the quote is made, so it does not depend on the rate at the time of the sale
/// (the difference is the gateway's, and is booked as a gain or a loss on the exchange). All five figures are in the price's
/// currency and add up exactly: <c>Price = Spread + ServiceFee + Gst + PayoutFee + Amount</c>.
/// </summary>
/// <param name="Spread">The gateway's margin on the conversion.</param>
/// <param name="ServiceFee">The gateway's fee.</param>
/// <param name="Gst">The GST on the fee; owed to the tax authority, not revenue.</param>
/// <param name="PayoutFee">What the payout network charges, recovered from the merchant.</param>
/// <param name="Amount">What the merchant receives.</param>
/// <param name="Rail">The network the payout will go over.</param>
public sealed record RupeeTerms(Money Spread, Money ServiceFee, Money Gst, Money PayoutFee, Money Amount, PayoutRail Rail) : SettlementTerms;

/// <summary>
/// A priced offer for a customer to pay a rupee price in crypto: the merchant asks for a price in rupees, the customer
/// sends the equivalent amount of a stablecoin to a deposit address before <see cref="PayBy"/>, and the merchant is paid
/// as <see cref="Settlement"/> says. The rate is locked until then. Only <see cref="CryptoPaymentQuoteCalculator"/> creates
/// quotes (persistence restores them), so every quote's figures satisfy the identity its terms state.
/// </summary>
public sealed class CryptoPaymentQuote
{
    internal CryptoPaymentQuote(
        string clientId,
        Money price,
        Money payAmount,
        decimal marketRate,
        SettlementTerms settlement,
        Money pivotAmount,
        IReadOnlyList<PriceObservation> pricePath,
        string pricingPolicyVersion,
        DateTimeOffset createdAt,
        DateTimeOffset payBy)
    {
        ClientId = clientId;
        Price = price;
        PayAmount = payAmount;
        MarketRate = marketRate;
        Settlement = settlement;
        PivotAmount = pivotAmount;
        PricePath = pricePath;
        PricingPolicyVersion = pricingPolicyVersion;
        CreatedAt = createdAt;
        PayBy = payBy;
    }

    public string ClientId { get; }

    /// <summary>What the merchant asked for, in a fiat currency.</summary>
    public Money Price { get; }

    /// <summary>What the customer sends: the price in the stablecoin at the locked rate, rounded up.</summary>
    public Money PayAmount { get; }

    /// <summary>Units of the stablecoin per one unit of the price currency, at the time of the quote.</summary>
    public decimal MarketRate { get; }

    public SettlementTerms Settlement { get; }

    /// <summary>The amount the customer sends in the pivot currency, used for limits and compliance thresholds.</summary>
    public Money PivotAmount { get; }

    public IReadOnlyList<PriceObservation> PricePath { get; }

    public string PricingPolicyVersion { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>The deposit must be seen by this time for the locked amount to be honoured.</summary>
    public DateTimeOffset PayBy { get; }

    public bool IsExpiredAt(DateTimeOffset at) => at >= PayBy;
}

public sealed record CryptoPaymentQuoteInputs(
    string ClientId,
    Money Price,
    Asset PayAsset,
    IReadOnlyList<PriceObservation> PricePath,
    IReadOnlyList<PriceObservation> PivotRoute,
    Money NetworkFee,
    PricingPolicy Policy,
    TimeSpan PaymentWindow,
    DateTimeOffset Now)
{
    /// <summary>When set, the merchant is paid in rupees as this says; when null, in the stablecoin the customer sent.</summary>
    public RupeeSettlementPolicy? RupeeSettlement { get; init; }
}

/// <summary>
/// Prices a payment the customer makes in a stablecoin. Steps, in order:
/// 1. every price in the routes must be available and fresh (no look-ahead, no stale prices);
/// 2. the amount to send is the price at the market rate, rounded up, so the merchant is never short by a fraction;
/// 3. limits are checked in the pivot currency;
/// 4. the service fee (the percentage rounded up, plus any fixed fee, never below any minimum) is taken in the stablecoin, and the
///    GST on it is added on top of it (also rounded up);
/// 5. the network fee is taken too; the merchant must be left with a positive amount.
/// </summary>
public static class CryptoPaymentQuoteCalculator
{
    private const decimal BasisPointsPerUnit = 10_000m;
    private const decimal MaximumPrice = 1_000_000_000_000m;

    public static CryptoPaymentQuote Calculate(CryptoPaymentQuoteInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputs.ClientId);
        ArgumentNullException.ThrowIfNull(inputs.Policy);
        ArgumentNullException.ThrowIfNull(inputs.PricePath);
        ArgumentNullException.ThrowIfNull(inputs.PivotRoute);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(inputs.PaymentWindow, TimeSpan.Zero);

        var policy = inputs.Policy;
        policy.Validate();
        var price = inputs.Price;
        var payAsset = inputs.PayAsset;

        if (price.Asset.Kind != AssetKind.Fiat)
        {
            throw new GatewayRuleException("PRICE_MUST_BE_FIAT", "The price must be in a fiat currency.");
        }

        if (payAsset.Kind != AssetKind.Crypto)
        {
            throw new GatewayRuleException("PAY_ASSET_MUST_BE_CRYPTO", "The customer pays in a crypto asset.");
        }

        if (!price.IsPositive || price.Amount > MaximumPrice)
        {
            throw new GatewayRuleException("INVALID_AMOUNT", "The price must be positive and realistic.");
        }

        if (inputs.NetworkFee.Asset != payAsset || inputs.NetworkFee.IsNegative)
        {
            throw new ArgumentException("The network fee must be a non-negative amount of the asset the customer pays in.", nameof(inputs));
        }

        var marketRate = QuoteCalculator.ComposeRate(inputs.PricePath, price.Asset.Id, payAsset.Id, inputs.Now, policy.MaximumPriceAge);
        var pivotRate = QuoteCalculator.ComposeRate(inputs.PivotRoute, payAsset.Id, policy.PivotCurrency.Id, inputs.Now, policy.MaximumPriceAge);

        var pay = Money.RoundUp(price.Amount * marketRate, payAsset);
        var pivotAmount = Money.RoundDown(pay.Amount * pivotRate, policy.PivotCurrency);

        if (pivotAmount.Amount < policy.MinimumPivotAmount)
        {
            throw new GatewayRuleException(
                "BELOW_MINIMUM_AMOUNT", $"Payments must be worth at least {policy.MinimumPivotAmount} {policy.PivotCurrency.Id}.");
        }

        if (pivotAmount.Amount > policy.MaximumPivotAmount)
        {
            throw new GatewayRuleException(
                "ABOVE_MAXIMUM_AMOUNT", $"Payments must be worth at most {policy.MaximumPivotAmount} {policy.PivotCurrency.Id}.");
        }

        if (inputs.RupeeSettlement is { } rupees)
        {
            return new CryptoPaymentQuote(
                inputs.ClientId,
                price,
                pay,
                marketRate,
                RupeeTermsFor(price, policy, rupees),
                pivotAmount,
                [.. inputs.PricePath],
                policy.Version,
                inputs.Now,
                inputs.Now + inputs.PaymentWindow);
        }

        var serviceFee = ServiceFees.Compute(pay, policy, ServiceFees.RupeeRate(price.Asset, marketRate));
        var gst = Money.RoundUp(serviceFee.Amount * policy.GstBasisPoints / BasisPointsPerUnit, payAsset);
        var net = pay.Subtract(serviceFee).Subtract(gst).Subtract(inputs.NetworkFee);
        if (!net.IsPositive)
        {
            throw new GatewayRuleException("AMOUNT_TOO_SMALL", "The amount does not cover the service fee, the GST on it and the network fee.");
        }

        return new CryptoPaymentQuote(
            inputs.ClientId,
            price,
            pay,
            marketRate,
            new StablecoinTerms(serviceFee, gst, inputs.NetworkFee, net),
            pivotAmount,
            [.. inputs.PricePath],
            policy.Version,
            inputs.Now,
            inputs.Now + inputs.PaymentWindow);
    }

    /// <summary>
    /// The merchant's share when it is paid in rupees. The spread, the service fee and the GST on it (each rounded up, so the gateway
    /// is never short a fraction) are taken from the price; then the first payout network whose limits hold what is left, after its own
    /// charge, is chosen. The merchant must be left with a positive amount.
    /// </summary>
    private static RupeeTerms RupeeTermsFor(Money price, PricingPolicy policy, RupeeSettlementPolicy rupees)
    {
        rupees.Validate();
        if (!string.Equals(price.Asset.Id.ToString(), rupees.Currency, StringComparison.Ordinal))
        {
            throw new GatewayRuleException("PRICE_MUST_BE_IN_SETTLEMENT_CURRENCY", $"A merchant paid in {rupees.Currency} must price in {rupees.Currency}.");
        }

        var spread = Money.RoundUp(price.Amount * rupees.SpreadBasisPoints / BasisPointsPerUnit, price.Asset);
        var serviceFee = ServiceFees.Compute(price, policy, ServiceFees.RupeeRate(price.Asset));
        var gst = Money.RoundUp(serviceFee.Amount * policy.GstBasisPoints / BasisPointsPerUnit, price.Asset);
        var beforePayoutFee = price.Subtract(spread).Subtract(serviceFee).Subtract(gst);
        if (!beforePayoutFee.IsPositive)
        {
            throw new GatewayRuleException("AMOUNT_TOO_SMALL", "The amount does not cover the spread, the service fee and the GST on it.");
        }

        foreach (var rule in rupees.Rails)
        {
            var payoutFee = new Money(rule.Fee, price.Asset);
            var net = beforePayoutFee.Subtract(payoutFee);
            if (net.IsPositive && net.Amount >= rule.MinimumAmount && net.Amount <= rule.MaximumAmount)
            {
                return new RupeeTerms(spread, serviceFee, gst, payoutFee, net, rule.Rail);
            }
        }

        throw new GatewayRuleException("PAYOUT_AMOUNT_NOT_SUPPORTED", "No payout network can take the amount the merchant would be left with.");
    }
}
