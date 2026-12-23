using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.CryptoPayments;

/// <summary>
/// A payment for one of the merchant's customers: a price in a fiat currency, paid in a stablecoin. <paramref name="SettleIn"/> says how
/// the merchant is paid: left out, in the stablecoin the customer pays, to its settlement wallet; <c>INR</c>, in rupees, to its bank
/// account or UPI address (the price must then be in rupees too).
/// </summary>
public sealed record CreateCryptoPaymentCommand(string PriceCurrency, decimal PriceAmount, string PayAsset, string CustomerId, string? SettleIn = null);

/// <summary>Providers the payment flow depends on, grouped to keep the service's constructor readable.</summary>
public sealed record CryptoPaymentProviders(
    IPriceFeed Prices,
    ICryptoPaymentProvider Crypto,
    ICustodyProvider Custody,
    IExchangeProvider Exchange,
    IPayoutNetwork Payouts);

/// <summary>
/// Payments the customer makes in crypto: create (price, deposit address), watch the address, wait for confirmations,
/// screen the paying wallet, pay the merchant (in the stablecoin, or in rupees after selling it), or refund. Every step re-reads
/// the payment under a per-payment lock, checks its state, calls an idempotent provider, and records the state change together
/// with its ledger entry. Calling <see cref="ProcessAsync"/> again is always safe: it resumes where the payment stopped.
/// </summary>
public sealed partial class CryptoPaymentService(
    AssetCatalog catalog,
    CryptoPaymentProviders providers,
    ICryptoPaymentStore payments,
    ComplianceScreeningService compliance,
    SettlementService settlement,
    PayoutDestinationService destinations,
    IOrderLocks locks,
    IOptions<PricingOptions> pricing,
    MerchantDirectory merchants,
    IMerchantLedger merchantLedger,
    SettlementSchedules schedules,
    IOptions<CryptoPaymentOptions> options,
    IOptions<RupeeSettlementOptions> rupeeSettlement,
    TimeProvider time,
    ILogger<CryptoPaymentService> logger)
{
    /// <summary>
    /// What one step did. <paramref name="Again"/> says whether the payment may now be able to take another step at once;
    /// a step that only recorded a deeper confirmation count has to wait for the network.
    /// </summary>
    private readonly record struct Step(IReadOnlyList<JournalEntry> Entries, bool Again);

    public async Task<CryptoPaymentOrder> CreateAsync(string clientId, CreateCryptoPaymentCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.CustomerId) || command.CustomerId.Length > 128)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "customerId is required (at most 128 characters).");
        }

        var merchant = await merchants.RequireActiveAsync(clientId, cancellationToken);
        var settings = options.Value;
        var inRupees = SettlesInRupees(command.SettleIn);
        var priceCurrency = catalog.Get(AssetId.Parse(command.PriceCurrency));
        var payAsset = catalog.Get(AssetId.Parse(command.PayAsset));
        if (settings.ToAcceptedAssets(catalog).All(accepted => accepted.Id != payAsset.Id))
        {
            throw new GatewayRuleException("UNSUPPORTED_ASSET", $"Payments in {payAsset.Id} are not accepted.");
        }

        var price = new Money(command.PriceAmount, priceCurrency);

        // Where the merchant is paid: a wallet for the stablecoin, or a bank account or UPI address for rupees.
        var wallet = inRupees ? null : await SettlementWalletAsync(clientId, payAsset, cancellationToken);
        var payouts = inRupees ? await UsablePayoutDestinationsAsync(clientId, cancellationToken) : null;

        var policy = merchant.Terms.Fees.ApplyTo(pricing.Value.ToPolicy(catalog), clientId);
        var route = await providers.Prices.GetRouteAsync(priceCurrency.Id, payAsset.Id, cancellationToken);
        var pivotRoute = await providers.Prices.GetRouteAsync(payAsset.Id, policy.PivotCurrency.Id, cancellationToken);

        // Nothing is sent on the network to a merchant paid in rupees, so there is no network fee to recover from it.
        var networkFee = inRupees ? Money.Zero(payAsset) : await providers.Custody.EstimateCustomerNetworkFeeAsync(payAsset, cancellationToken);
        var now = time.GetUtcNow();
        var quote = CryptoPaymentQuoteCalculator.Calculate(
            new CryptoPaymentQuoteInputs(clientId, price, payAsset, route, pivotRoute, networkFee, policy, settings.PaymentWindow, now)
            {
                RupeeSettlement = payouts?.Policy,
            });

        // One payment at a time per customer, so two simultaneous payments cannot both fit under a limit.
        await using var customerLock = await locks.AcquireAsync(OrderLockKeys.Customer(clientId, command.CustomerId), cancellationToken);

        // Screen before giving the customer an address to pay, so crypto is never collected for a payment that could
        // not be completed. The payer's wallet is not known yet; it is screened once the deposit is confirmed. A merchant paid
        // in rupees has no wallet to screen: its bank account or UPI address was checked by the payout partner when registered.
        var paymentId = Guid.NewGuid();
        var precheck = wallet is not null
            ? await compliance.ScreenAsync(paymentId, clientId, command.CustomerId, payAsset, wallet.Address, quote.PivotAmount, cancellationToken)
            : await compliance.ScreenCustomerAsync(paymentId, clientId, command.CustomerId, quote.PivotAmount, cancellationToken);
        ComplianceRejections.ThrowIfRejected(precheck, "payment");

        var payment = CryptoPaymentOrder.Create(
            paymentId, clientId, command.CustomerId, quote, wallet?.Address ?? string.Empty, now, payouts?.For(quote).DestinationId);
        payment.RecordPrePaymentScreening(precheck);
        var address = await providers.Crypto.AllocateDepositAddressAsync(payment, cancellationToken);
        payment.AttachDepositAddress(providers.Crypto.Name, address);
        await payments.AddAsync(payment, cancellationToken);
        return payment;
    }

    public async Task<CryptoPaymentOrder> GetAsync(string clientId, Guid paymentId, CancellationToken cancellationToken)
    {
        var payment = await payments.FindAsync(paymentId, cancellationToken);
        return payment is not null && string.Equals(payment.ClientId, clientId, StringComparison.Ordinal)
            ? payment
            : throw new ResourceNotFoundException("PAYMENT_NOT_FOUND", "The payment does not exist.");
    }

    /// <summary>Advances the payment as far as it can go without waiting for the network or a person.</summary>
    public async Task<CryptoPaymentOrder> ProcessAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        await using (await locks.AcquireAsync(paymentId, cancellationToken))
        {
            var payment = await payments.FindAsync(paymentId, cancellationToken)
                ?? throw new ResourceNotFoundException("PAYMENT_NOT_FOUND", "The payment does not exist.");

            while (await TryAdvanceAsync(payment, cancellationToken) is { } step)
            {
                await payments.SaveAsync(payment, step.Entries, cancellationToken);
                if (!step.Again)
                {
                    break;
                }
            }

            return payment;
        }
    }

    /// <summary>
    /// Looks at every payment waiting on the gateway or the network, and at recently expired ones in case a deposit turns
    /// up late. One failing payment does not stop the others. Returns how many payments were looked at.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "One failing payment must not stop the worker from advancing the others; the payment stays where it was and is retried.")]
    public async Task<int> ProcessPendingAsync(CancellationToken cancellationToken)
    {
        var paymentIds = await payments.ListActionableAsync(time.GetUtcNow() - options.Value.LateDepositWatch, cancellationToken);
        foreach (var paymentId in paymentIds)
        {
            try
            {
                await ProcessAsync(paymentId, cancellationToken);
            }
            catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
            {
                LogProcessingFailed(logger, exception, paymentId);
            }
        }

        return paymentIds.Count;
    }

    /// <summary>
    /// Decides how much of the payment's settlement goes to what its merchant owes the gateway in the currency the payment was priced
    /// in (the books' figure: refunds and card disputes, less what was won back or repaid), records it on the payment with its
    /// entries and saves it. It runs under the lock on the merchant's refunds and disputes, so two settlements cannot both take the
    /// same debt and a refund or a dispute is never judged against a debt half taken. A debt in another currency is left for a
    /// payment in it.
    /// </summary>
    private async Task SetOffAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        var terms = payment.Quote.Settlement as StablecoinTerms
            ?? throw new InvalidOperationException("Only a payment settled in a stablecoin has a settlement to take a debt from.");
        await using (await locks.AcquireAsync(OrderLockKeys.Refunds(payment.ClientId), cancellationToken))
        {
            var currency = payment.Quote.Price.Asset;
            var owed = await merchantLedger.OwedAsync(payment.ClientId, currency.Id, cancellationToken);
            var now = time.GetUtcNow();
            var setOff = SettlementSetOff.Calculate(new Money(owed, currency), terms.Amount, payment.Quote.MarketRate, now);
            payment.RecordSetOff(setOff, now);

            List<JournalEntry> entries = [];
            if (setOff.TakesAnything)
            {
                entries.Add(SettlementSetOffPostings.SetOff(payment, now));
            }

            if (payment.Status == CryptoPaymentStatus.Completed && SettlementSetOffPostings.Closed(payment, now) is { } closed)
            {
                entries.Add(closed);
            }

            await payments.SaveAsync(payment, entries, cancellationToken);
        }
    }

    /// <summary>
    /// Performs the next step, if one can run without an outside event, and returns what it did. Returns null when the
    /// payment has to wait, with nothing to save.
    /// </summary>
    private async Task<Step?> TryAdvanceAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        switch (payment.Status)
        {
            case CryptoPaymentStatus.AwaitingDeposit:
            {
                if (await FindFirstDepositAsync(payment, now, cancellationToken))
                {
                    return new Step([], Again: true);
                }

                // Deposits are looked for first, so one that arrived in time is never missed because the sweep was late.
                return payment.ExpireIfOverdue(now) ? new Step([], Again: false) : null;
            }

            case CryptoPaymentStatus.Expired:
                // A deposit can still turn up at the address; one seen in time is honoured, any other is refunded.
                return now - payment.PayBy <= options.Value.LateDepositWatch && await FindFirstDepositAsync(payment, now, cancellationToken)
                    ? new Step([], Again: true)
                    : null;

            case CryptoPaymentStatus.Confirming:
            {
                var deposit = payment.Deposit!;
                var seenDepth = deposit.Confirmations;
                var depth = await providers.Crypto.GetConfirmationsAsync(deposit.TransactionHash, cancellationToken);
                payment.RecordConfirmations(deposit.TransactionHash, depth, providers.Custody.RequiredConfirmations(deposit.Amount.Asset), now);
                if (payment.Status != CryptoPaymentStatus.Confirming)
                {
                    // The deposit is in custody whatever is decided about the payment, so it is booked either way.
                    return new Step([CryptoPaymentPostings.DepositReceived(payment, payment.DepositProvider!, now)], Again: true);
                }

                return payment.Deposit!.Confirmations != seenDepth ? new Step([], Again: false) : null;
            }

            case CryptoPaymentStatus.Received:
            {
                var deposit = payment.Deposit!;
                var decision = await compliance.ScreenAsync(
                    payment.PaymentId,
                    payment.ClientId,
                    payment.CustomerId,
                    deposit.Amount.Asset,
                    deposit.FromAddress,
                    payment.Quote.PivotAmount,
                    cancellationToken);
                payment.ApplyCompliance(decision, now);
                return new Step([], Again: true);
            }

            case CryptoPaymentStatus.ReadyToSettle when payment.Quote.Settlement is RupeeTerms:
                return await SellAsync(payment, now, cancellationToken);

            case CryptoPaymentStatus.ReadyToSettle when payment.SettlementDueAt is null:
            {
                // The first look at a payment that is ready to be paid: the merchant falls due when its payout schedule says, counted
                // from now, and what is held for it is booked then. The payment is saved with that before anything is sent.
                payment.ScheduleSettlement((await schedules.ForAsync(payment.ClientId, cancellationToken)).DueAt(now), now);
                return new Step([CryptoPaymentPostings.SettlementDue(payment, now)], Again: true);
            }

            case CryptoPaymentStatus.ReadyToSettle when !payment.IsSettlementDue(now):
                // Waiting for the merchant's day: nothing to do and nothing to save, until the sweep finds the time has come.
                return null;

            case CryptoPaymentStatus.ReadyToSettle:
            {
                // What the merchant owes is taken out first, decided once and saved before anything is sent, so a send repeated after
                // a failure sends the same amount. A settlement taken whole leaves nothing to send: the payment is complete.
                if (payment.SetOff is null)
                {
                    await SetOffAsync(payment, cancellationToken);
                    if (payment.Status != CryptoPaymentStatus.ReadyToSettle)
                    {
                        return null;
                    }
                }

                var transfer = await providers.Crypto.SettleAsync(payment, cancellationToken);
                payment.RecordSettlementTransfer(transfer, now);
                return new Step([CryptoPaymentPostings.SettlementSent(payment, transfer, now)], Again: true);
            }

            case CryptoPaymentStatus.Sold:
                return await SendPayoutAsync(payment, now, cancellationToken);

            case CryptoPaymentStatus.PayoutInitiated:
                return await FollowPayoutAsync(payment, now, cancellationToken);

            case CryptoPaymentStatus.PayoutFailed:
                return await RetryPayoutAsync(payment, now, cancellationToken);

            case CryptoPaymentStatus.SettlementSent:
            {
                var transfer = payment.SettlementTransfer!;
                var seenDepth = payment.SettlementConfirmations;
                var depth = await providers.Crypto.GetConfirmationsAsync(transfer.TransactionHash, cancellationToken);
                payment.RecordSettlementConfirmations(
                    transfer.TransactionHash, depth, providers.Custody.RequiredConfirmations(payment.Quote.PayAmount.Asset), now);
                return payment.Status != CryptoPaymentStatus.SettlementSent || payment.SettlementConfirmations != seenDepth
                    ? new Step([], Again: false)
                    : null;
            }

            case CryptoPaymentStatus.RefundPending:
            {
                var deposit = payment.Deposit!;
                var networkFee = await providers.Custody.EstimateCustomerNetworkFeeAsync(deposit.Amount.Asset, cancellationToken);
                if (deposit.Amount.Amount <= networkFee.Amount)
                {
                    // The network would charge more than the deposit is worth: nothing is sent, and a person decides.
                    LogRefundNotWorthSending(logger, payment.PaymentId);
                    return null;
                }

                var refund = await providers.Crypto.RefundAsync(payment, networkFee, cancellationToken);
                payment.RecordRefund(refund, now);
                return new Step([CryptoPaymentPostings.Refunded(payment, refund, now)], Again: true);
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// The merchant is paid on the network the customer pays on, to a wallet it registered, that was screened and has finished its
    /// cooling-off period. The wallet is screened again before the payment is created, so one flagged since its approval is caught.
    /// </summary>
    private async Task<SettlementWallet> SettlementWalletAsync(string clientId, Asset payAsset, CancellationToken cancellationToken)
    {
        var network = payAsset.Id.Network ?? throw new GatewayRuleException("UNSUPPORTED_ASSET", $"{payAsset.Id} is not on a network.");
        var wallet = await settlement.CurrentAsync(clientId, network, cancellationToken);
        return wallet is not null && providers.Custody.IsValidAddress(payAsset, wallet.Address)
            ? wallet
            : throw new GatewayRuleException(
                "NO_SETTLEMENT_WALLET", $"There is no active {network} settlement wallet. Register one and wait until it is active.");
    }

    /// <summary>Records the first transfer seen at the payment's address, if there is one. Returns whether it did.</summary>
    private async Task<bool> FindFirstDepositAsync(CryptoPaymentOrder payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var address = payment.DepositAddress ?? throw new InvalidOperationException("The payment has no deposit address.");
        var observed = await providers.Crypto.ListDepositsAsync(address, payment.Quote.PayAmount.Asset, cancellationToken);

        // The first transfer decides the payment; for two seen at the same moment the order is the transaction hash.
        var first = observed.OrderBy(deposit => deposit.SeenAt).ThenBy(deposit => deposit.TransactionHash, StringComparer.Ordinal).FirstOrDefault();
        if (first is null)
        {
            return false;
        }

        payment.RecordDeposit(
            new CryptoDeposit(first.TransactionHash, first.FromAddress, first.Amount, first.SeenAt, first.Confirmations, ConfirmedAt: null), now);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Processing crypto payment {PaymentId} failed; it will be retried.")]
    private static partial void LogProcessingFailed(ILogger logger, Exception exception, Guid paymentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Crypto payment {PaymentId} is waiting for a refund that costs more in network fees than the deposit is worth; a person has to decide.")]
    private static partial void LogRefundNotWorthSending(ILogger logger, Guid paymentId);
}
