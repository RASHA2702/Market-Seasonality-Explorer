using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What goes back to the cards it came from: what somebody is shown, and what they have agreed to.</summary>
/// <param name="Parts">What goes back for each payment by card, the last payment first. There is at least one.</param>
/// <param name="Stays">What no card can take, so that it stays in the wallet. It is said with the offer; afterwards this is null.</param>
public sealed record SendBackOffer(IReadOnlyList<SendBack> Parts, Money? Stays)
{
    public Guid OfferId => Parts[0].OfferId;

    /// <summary>What leaves the wallet in all.</summary>
    public Money Total => Parts.Select(part => part.Cost.Amount).Aggregate((sum, amount) => sum.Add(amount));

    /// <summary>How far it has got: as far as the part that is furthest behind.</summary>
    public SendBackStatus Status => Parts.Min(part => part.Status);
}

/// <summary>What one sweep did: what has arrived at cards, and what has to be tried again.</summary>
public sealed record SendBackSweep(int Returned, int Failed)
{
    public int Total => Returned + Failed;
}

/// <summary>
/// Sends what is left in a wallet back to the cards it came from, also once the visa is over. Somebody is shown what each card gets and at
/// which rate, and agrees to all of it or to nothing. The money then leaves the wallet at once, so that nobody can spend it as well, and the
/// card network is asked to give it to the cards. What a crash or an outage keeps from getting there is asked for again by the sweep, under
/// the same key, until the network has done it.
/// </summary>
public sealed partial class SendBackService(
    WalletService wallets,
    ISendBackStore sendBacks,
    IPriceFeed prices,
    PaymentRailSet rails,
    IOrderLocks locks,
    IOptions<WalletOptions> options,
    IOptions<PricingOptions> pricing,
    IOptions<ProcessorOptions> processor,
    TimeProvider time,
    ILogger<SendBackService> logger)
{
    // Whoever sends their money back is not paying shops meanwhile, so more than a few changes at the same moment are not somebody paying.
    private const int MaxTries = 20;

    /// <summary>What would go back now, and at which rates. Nothing is agreed to yet, and the rates are held for a while.</summary>
    public async Task<SendBackOffer> OfferAsync(Guid walletId, CancellationToken cancellationToken)
    {
        await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(walletId), cancellationToken);
        var wallet = await wallets.GetAsync(walletId, cancellationToken);
        if (wallet.Holder.Standing.WhyNothingGoesBack() is { } refusal)
        {
            throw refusal;
        }

        var left = wallets.BalanceOf(wallet).Amount;
        var charges = await sendBacks.ListChargesAsync(walletId, cancellationToken);
        var rates = await ReadRatesAsync(charges.Select(charge => charge.Charged.Asset).Distinct(), cancellationToken);
        var parts = SendBack.Offer(walletId, left, charges, rates, time.GetUtcNow(), TimeSpan.FromMinutes(options.Value.OfferMinutes));
        if (parts.Count == 0)
        {
            throw new GatewayRuleException("NOTHING_TO_SEND_BACK", "There is nothing in the wallet that can go back to a card.");
        }

        var offer = new SendBackOffer(await sendBacks.OfferAsync(parts, cancellationToken), Stays: null);
        return offer with { Stays = left.Subtract(offer.Total) };
    }

    /// <summary>How far an offer of this wallet has got.</summary>
    public async Task<SendBackOffer> GetAsync(Guid walletId, Guid offerId, CancellationToken cancellationToken) =>
        await sendBacks.ListAsync(offerId, cancellationToken) is { Count: > 0 } parts && parts[0].WalletId == walletId
            ? new SendBackOffer(parts, Stays: null)
            : throw new ResourceNotFoundException("There is no such offer to send money of this wallet back.");

    /// <summary>
    /// Somebody agrees to an offer. The same request sent again, because no answer came, does nothing: it is answered with how far it has got.
    /// </summary>
    public async Task<SendBackOffer> ConfirmAsync(Guid walletId, Guid offerId, CancellationToken cancellationToken)
    {
        await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(walletId), cancellationToken);
        var offer = await GetAsync(walletId, offerId, cancellationToken);
        if (offer.Status != SendBackStatus.Offered)
        {
            return offer;
        }

        var parts = new List<SendBack>();
        foreach (var part in await TakeOutAsync(offer, cancellationToken))
        {
            parts.Add(await TryGiveBackAsync(part, cancellationToken));
        }

        return offer with { Parts = parts };
    }

    /// <summary>Asks again for what has not arrived. That is safe to repeat, and one that fails does not stop the others.</summary>
    [SuppressMessage(
        "Design", "CA1031:Do not catch general exception types", Justification = "One that fails is logged and tried again by the next sweep; the others go on.")]
    public async Task<SendBackSweep> SweepAsync(CancellationToken cancellationToken)
    {
        int returned = 0, failed = 0;
        var stuckSince = time.GetUtcNow() - TimeSpan.FromSeconds(processor.Value.StuckAfterSeconds);
        foreach (var item in await sendBacks.ListUnfinishedAsync(stuckSince, processor.Value.SweepBatchSize, cancellationToken))
        {
            try
            {
                await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(item.WalletId), cancellationToken);
                if (await sendBacks.FindAsync(item.SendBackId, cancellationToken) is { Status: SendBackStatus.Returning } part)
                {
                    await GiveBackAsync(part, cancellationToken);
                    returned++;
                }
            }
            catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
            {
                failed++;
                LogNotReturned(logger, exception, item.SendBackId);
            }
        }

        return new SendBackSweep(returned, failed);
    }

    private async Task<Dictionary<AssetId, SendBackRate>> ReadRatesAsync(IEnumerable<Asset> cardCurrencies, CancellationToken cancellationToken)
    {
        var rates = new Dictionary<AssetId, SendBackRate>();
        foreach (var currency in cardCurrencies)
        {
            var route = await prices.GetRouteAsync(currency.Id, wallets.Currency.Id, cancellationToken);
            rates[currency.Id] = SendBackRate.Of(
                currency,
                wallets.Currency,
                route,
                options.Value.ExchangeMarginBasisPoints,
                TimeSpan.FromSeconds(pricing.Value.MaximumPriceAgeSeconds),
                time.GetUtcNow());
        }

        return rates;
    }

    /// <summary>Takes all of it out of the wallet, or nothing.</summary>
    private async Task<IReadOnlyList<SendBack>> TakeOutAsync(SendBackOffer offer, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            var wallet = await wallets.GetAsync(offer.Parts[0].WalletId, cancellationToken);
            var balance = wallets.BalanceOf(wallet);
            if ((wallet.Holder.Standing.WhyNothingGoesBack() ?? balance.WhyItIsNotEnough(offer.Total)) is { } refusal)
            {
                throw refusal;
            }

            var now = time.GetUtcNow();
            var taken = new List<MoneyTakenOut>();
            foreach (var part in offer.Parts)
            {
                // What the app asks for comes with a key of the app's own choice. This one nobody can choose, so it is never taken.
                var movement = balance.SendBack(part.Cost.Amount, part.Card.Label, Guid.NewGuid().ToString("N"), now);
                var returning = part.TakeOut(movement.MovementId, now);
                taken.Add(new MoneyTakenOut(returning, movement, WalletPostings.For(balance, movement, returning)));
            }

            try
            {
                return await sendBacks.SaveTakenOutAsync(balance, taken, cancellationToken);
            }
            catch (WalletConcurrencyException)
            {
                // The person paid at the same moment, or the wallet was frozen. Look again.
                if (tries == MaxTries)
                {
                    throw new GatewayRuleException("WALLET_BUSY", "This wallet has too many payments at the same moment. Try again.");
                }
            }
        }
    }

    /// <summary>
    /// Gives it back, or leaves that to the sweep when it fails. The person is told that their money is on its way, which it is, and not shown
    /// an error.
    /// </summary>
    [SuppressMessage(
        "Design", "CA1031:Do not catch general exception types", Justification = "What was done is saved, the failure is logged, and the sweep does the rest.")]
    private async Task<SendBack> TryGiveBackAsync(SendBack part, CancellationToken cancellationToken)
    {
        try
        {
            return await GiveBackAsync(part, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogNotReturned(logger, exception, part.SendBackId);
            return part;
        }
    }

    private async Task<SendBack> GiveBackAsync(SendBack part, CancellationToken cancellationToken)
    {
        var issuer = wallets.BalanceOf(await wallets.GetAsync(part.WalletId, cancellationToken)).Issuer;
        var returnedAt = await rails.Require(PaymentMethod.Card).RefundAsync(part.RailReference, part.Cost.Returned, part.RefundKey, cancellationToken);
        var now = time.GetUtcNow();
        return await sendBacks.SaveReturnedAsync(part.GiveBack(now), WalletPostings.CardReturned(issuer, part, returnedAt, now), cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Warning, Message = "Money that was sent back ({SendBackId}) is not on the card yet (the card network or the database failed). It is tried again.")]
    private static partial void LogNotReturned(ILogger logger, Exception exception, Guid sendBackId);
}
