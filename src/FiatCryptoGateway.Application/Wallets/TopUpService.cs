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

/// <summary>What somebody has to know before they say how much money they want to add.</summary>
/// <param name="CardCurrencies">The currencies their card can be in.</param>
/// <param name="LeastAtOnce">The least they can add at once.</param>
/// <param name="MostNow">The most they can add now: what the wallet has room for, and what is left of this month.</param>
/// <param name="MostInAMonth">The most in a calendar month.</param>
/// <param name="AddedThisMonth">What they have added this month.</param>
/// <param name="FeeBasisPoints">Our fee, as a part of what they add.</param>
/// <param name="TaxBasisPoints">The GST on the fee.</param>
public sealed record TopUpRules(
    IReadOnlyList<Asset> CardCurrencies,
    Money LeastAtOnce,
    Money MostNow,
    Money MostInAMonth,
    Money AddedThisMonth,
    int FeeBasisPoints,
    int TaxBasisPoints);

/// <summary>What one sweep did: top-ups that ended with nothing taken, money put into wallets, money back on cards, and what has to be tried again.</summary>
public sealed record TopUpSweep(int Ended, int Added, int Returned, int Failed)
{
    public int Total => Ended + Added + Returned + Failed;
}

/// <summary>
/// Adding money to a wallet with a card from abroad. Somebody is shown what it costs, agrees by giving a card, and answers their bank if it
/// asks. The gateway takes the money only once the bank has agreed, and puts it into the wallet at once. Every step is saved before the next
/// one is taken, so whatever a crash or an outage leaves half done is finished by the sweep: the money ends up in the wallet or on the card.
/// <para>
/// Whether the money may be added is looked at when it is offered, when the card is given, after the bank has agreed, and by the store itself
/// when it goes in. A wallet that is frozen meanwhile gets nothing, and the card is not charged or gets all of it back.
/// </para>
/// </summary>
public sealed partial class TopUpService(
    WalletService wallets,
    ITopUpStore topUps,
    IPriceFeed prices,
    PaymentRailSet rails,
    IOrderLocks locks,
    AssetCatalog catalog,
    IOptions<WalletOptions> options,
    IOptions<PricingOptions> pricing,
    IOptions<ProcessorOptions> processor,
    TimeProvider time,
    ILogger<TopUpService> logger)
{
    /// <summary>A code from a bank is shorter than this. It says nothing about which codes are right.</summary>
    private const int MaxCodeLength = 20;

    // Money goes into one wallet for one person at a time, so more than a few changes at the same moment are not somebody paying.
    private const int MaxTries = 20;

    private IPaymentRail Cards => rails.Require(PaymentMethod.Card);

    private Money LeastAtOnce => new(options.Value.LeastAddedAtOnce, wallets.Currency);

    private Money MostInAMonth => new(options.Value.MostAddedInAMonth, wallets.Currency);

    public async Task<TopUpRules> GetRulesAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var wallet = await wallets.GetAsync(walletId, cancellationToken);
        var added = (await ReadActivityAsync(walletId, cancellationToken)).Added;
        var room = Math.Min(
            wallet.MostItMayHold.Subtract(wallets.BalanceOf(wallet).Amount).Amount, MostInAMonth.Subtract(added).Amount);
        return new TopUpRules(
            CardCurrencies(),
            LeastAtOnce,
            new Money(Math.Max(0m, room), wallets.Currency),
            MostInAMonth,
            added,
            options.Value.FeeBasisPoints,
            pricing.Value.GstBasisPoints);
    }

    /// <summary>What it costs to add this amount with a card in this currency. Nothing is agreed to yet, and the cost is held for a while.</summary>
    public async Task<TopUp> OfferAsync(Guid walletId, decimal amount, string? cardCurrency, CancellationToken cancellationToken)
    {
        var money = new Money(amount, wallets.Currency);
        var currencies = CardCurrencies();
        var card = currencies.FirstOrDefault(asset => string.Equals(asset.Id.Code, cardCurrency, StringComparison.Ordinal))
            ?? throw new GatewayRuleException(
                "CURRENCY_NOT_ACCEPTED", $"currency must be the one the card is in: {string.Join(", ", currencies.Select(asset => asset.Id.Code))}.");
        if (money.Amount < LeastAtOnce.Amount)
        {
            throw new GatewayRuleException("AMOUNT_TOO_SMALL", $"The least that can be added at once is {LeastAtOnce}.");
        }

        if (await WhyNotAsync(walletId, money, cancellationToken) is { } refusal)
        {
            throw refusal;
        }

        var terms = new TopUpTerms(
            options.Value.FeeBasisPoints,
            pricing.Value.GstBasisPoints,
            options.Value.ExchangeMarginBasisPoints,
            TimeSpan.FromSeconds(pricing.Value.MaximumPriceAgeSeconds));
        var route = await prices.GetRouteAsync(card.Id, money.Asset.Id, cancellationToken);
        await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(walletId), cancellationToken);
        var now = time.GetUtcNow();
        return await topUps.OfferAsync(
            TopUp.Offer(walletId, TopUpCost.Of(money, card, route, terms, now), now, TimeSpan.FromMinutes(options.Value.OfferMinutes)),
            cancellationToken);
    }

    /// <summary>How far a top-up of this wallet has got.</summary>
    public async Task<TopUp> GetAsync(Guid walletId, Guid topUpId, CancellationToken cancellationToken) =>
        await topUps.FindAsync(topUpId, cancellationToken) is { } topUp && topUp.WalletId == walletId
            ? topUp
            : throw new ResourceNotFoundException("There is no such top-up of this wallet.");

    /// <summary>
    /// Somebody agrees to an offer and gives the card that pays. The same request sent again, because no answer came, does nothing: it is
    /// answered with how far the top-up has got. After a refusal here nothing was asked of the card's bank, and the offer still stands.
    /// </summary>
    public async Task<TopUp> PayAsync(Guid walletId, Guid topUpId, CardInput card, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(card);
        await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(walletId), cancellationToken);
        var offer = await GetAsync(walletId, topUpId, cancellationToken);
        if (offer.Status != TopUpStatus.Offered)
        {
            return offer;
        }

        var check = Cards.Check(card, time.GetUtcNow());
        if (check.Instrument is not { } instrument)
        {
            throw new GatewayRuleException(check.RefusalCode!, check.RefusalMessage!);
        }

        EnsureFromAbroad(instrument);
        var started = offer.PayWith(instrument, time.GetUtcNow(), TimeSpan.FromMinutes(processor.Value.AttemptWindowMinutes));
        var earlier = await FindEarlierAsync(walletId, cancellationToken);
        if (await WhyNotAsync(walletId, offer.Cost.Amount, cancellationToken) is { } refusal)
        {
            throw refusal;
        }

        if ((await ReadActivityAsync(walletId, cancellationToken)).Tries >= options.Value.MostCardTriesInADay)
        {
            throw new GatewayRuleException(
                "TOO_MANY_CARD_TRIES", $"A card can be tried {options.Value.MostCardTriesInADay} times in 24 hours. Try again tomorrow.");
        }

        if (earlier is not null)
        {
            await EndAsync(earlier, DeclineCodes.Superseded, cancellationToken);
        }

        started = await topUps.SaveAsync(started, entry: null, cancellationToken);
        var answer = await AskAsync(
            started, network => network.StartAsync(new RailPaymentRequest(topUpId, topUpId, started.Cost.Charged, card), cancellationToken), cancellationToken);
        return await ApplyAsync(started, answer, cancellationToken);
    }

    /// <summary>
    /// Somebody types the code their bank sent them. When no code is waited for, because the bank has decided or their time is up, nothing
    /// happens: this answers with how far the top-up has got.
    /// </summary>
    public async Task<TopUp> AnswerAsync(Guid walletId, Guid topUpId, string? code, CancellationToken cancellationToken)
    {
        var typed = code?.Trim();
        if (string.IsNullOrEmpty(typed) || typed.Length > MaxCodeLength)
        {
            // Not a try: the bank is not asked.
            throw new GatewayRuleException("INVALID_CODE", "Type the code that your bank sent you.");
        }

        await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(walletId), cancellationToken);
        var topUp = await GetAsync(walletId, topUpId, cancellationToken);
        if (topUp.Status != TopUpStatus.AwaitingCode)
        {
            return topUp;
        }

        if (time.GetUtcNow() >= topUp.Card!.AnswerBy)
        {
            return await EndAsync(topUp, DeclineCodes.TimedOut, cancellationToken);
        }

        var answer = await AskAsync(
            topUp, network => network.CompleteAuthenticationAsync(topUp.Card.RailReference!, new OtpResponse(typed), cancellationToken), cancellationToken);
        return await ApplyAsync(topUp, answer, cancellationToken);
    }

    /// <summary>
    /// Brings to an end what a crash, an outage or a person who walked away left half done. Every step is safe to repeat, and one that fails
    /// does not stop the others.
    /// </summary>
    [SuppressMessage(
        "Design", "CA1031:Do not catch general exception types", Justification = "One that fails is logged and tried again by the next sweep; the others go on.")]
    public async Task<TopUpSweep> SweepAsync(CancellationToken cancellationToken)
    {
        int ended = 0, added = 0, returned = 0, failed = 0;
        var now = time.GetUtcNow();
        IReadOnlyList<TopUp> unfinished =
        [
            .. await topUps.ListUnfinishedAsync(
                now - TimeSpan.FromSeconds(processor.Value.StuckAfterSeconds), processor.Value.SweepBatchSize, cancellationToken),
            .. await topUps.ListUnansweredAsync(now, processor.Value.SweepBatchSize, cancellationToken),
        ];
        foreach (var item in unfinished)
        {
            try
            {
                await using var one = await locks.AcquireAsync(OrderLockKeys.WalletCards(item.WalletId), cancellationToken);
                var topUp = await topUps.FindAsync(item.TopUpId, cancellationToken);
                if (topUp is null || topUp.Status != item.Status)
                {
                    continue; // its owner, or another copy of the gateway, was first
                }

                topUp = topUp.Status is TopUpStatus.Started or TopUpStatus.AwaitingCode
                    ? await EndAsync(topUp, DeclineCodes.TimedOut, cancellationToken)
                    : await FinishAsync(topUp, cancellationToken);
                switch (topUp.Status)
                {
                    case TopUpStatus.NotTaken:
                        ended++;
                        break;
                    case TopUpStatus.Added:
                        added++;
                        break;
                    case TopUpStatus.Returned:
                        returned++;
                        break;
                }
            }
            catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
            {
                failed++;
                LogNotFinished(logger, exception, item.TopUpId);
            }
        }

        return new TopUpSweep(ended, added, returned, failed);
    }

    private List<Asset> CardCurrencies() =>
        [.. RiskOptions.List(options.Value.CardCurrencies).Select(code => catalog.Get(AssetId.Fiat(code)))];

    private Task<TopUpActivity> ReadActivityAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return topUps.ReadActivityAsync(
            walletId, wallets.Currency, now - TimeSpan.FromDays(1), DaysInIndia.StartOfMonth(now), cancellationToken);
    }

    /// <summary>Only money from abroad goes into a visitor's wallet. A card whose country the network does not say may be from anywhere.</summary>
    private void EnsureFromAbroad(PaymentInstrument card)
    {
        if (card.IssuerCountry is not { } country || RiskOptions.List(options.Value.RefusedCardCountries).Contains(country, StringComparer.Ordinal))
        {
            throw new GatewayRuleException(
                DeclineCodes.CardCountryNotAccepted, "Cards from the country of this one cannot add money here. Use a card from abroad. Nothing was charged.");
        }
    }

    /// <summary>Why this much cannot be added now; null when it can.</summary>
    private async Task<GatewayRuleException?> WhyNotAsync(Guid walletId, Money amount, CancellationToken cancellationToken)
    {
        var wallet = await wallets.GetAsync(walletId, cancellationToken);
        if ((wallet.Holder.Standing.WhyMoneyStands(time.GetUtcNow()) ?? wallets.BalanceOf(wallet).WhyItDoesNotFit(amount, wallet.MostItMayHold)) is { } refusal)
        {
            return refusal;
        }

        var added = (await ReadActivityAsync(walletId, cancellationToken)).Added;
        return added.Add(amount).Subtract(MostInAMonth).IsPositive
            ? new GatewayRuleException("MONTHLY_LIMIT", $"At most {MostInAMonth} can be added in a month. This month it was {added} so far.")
            : null;
    }

    /// <summary>
    /// The card before this one, if its bank was asked and has not agreed: it ends when another card takes its place. When the bank has agreed,
    /// that money is on its way. It is brought to an end here, or the new card has to wait.
    /// </summary>
    private async Task<TopUp?> FindEarlierAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var earlier = await topUps.FindUnderWayAsync(walletId, cancellationToken);
        if (earlier is null or { Status: TopUpStatus.Started or TopUpStatus.AwaitingCode })
        {
            return earlier;
        }

        return (await TryFinishAsync(earlier, cancellationToken)).IsUnderWay
            ? throw new GatewayRuleException(
                "TOP_UP_IN_PROGRESS", "The money you added last is still on its way into the wallet. Try again in a few minutes.")
            : null;
    }

    /// <summary>
    /// Asks the card network. When it does not answer, nothing was taken: money is taken only by the step after its answer, which never comes
    /// then. If the bank did say yes, that lapses there after some days.
    /// </summary>
    [SuppressMessage(
        "Design", "CA1031:Do not catch general exception types", Justification = "Whatever went wrong on the way, there is no answer. It is logged.")]
    private async Task<RailResponse> AskAsync(TopUp topUp, Func<IPaymentRail, Task<RailResponse>> ask, CancellationToken cancellationToken)
    {
        try
        {
            return await ask(Cards);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogNoAnswer(logger, exception, topUp.TopUpId);
            return RailResponse.Failed(DeclineCodes.RailUnavailable);
        }
    }

    /// <summary>Does what the network's answer says.</summary>
    private async Task<TopUp> ApplyAsync(TopUp topUp, RailResponse answer, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        switch (answer.Outcome)
        {
            // Also after a code, it has to be about the payment that the code was for.
            case RailOutcome.Approved when answer.RailReference is { } reference && reference == (topUp.Card!.RailReference ?? reference):
                // The person, or staff, may have frozen the wallet while the bank was asked. Nothing has been taken yet, so nothing is.
                if (await WhyNotAsync(topUp.WalletId, topUp.Cost.Amount, cancellationToken) is { } refusal)
                {
                    return await EndAsync(topUp, refusal.Code, cancellationToken);
                }

                return await TryFinishAsync(await topUps.SaveAsync(topUp.Approve(reference, now), entry: null, cancellationToken), cancellationToken);

            case RailOutcome.ChallengeRequired
                when topUp.Status == TopUpStatus.Started && answer is { RailReference: { } reference, Challenge: ChallengeKind.Otp }:
                return await topUps.SaveAsync(topUp.AskForCode(reference, processor.Value.AuthenticationTries, now), entry: null, cancellationToken);

            case RailOutcome.AuthenticationRejected when topUp.Status == TopUpStatus.AwaitingCode:
                return await topUps.SaveAsync(topUp.CodeWasWrong(now), entry: null, cancellationToken);

            case RailOutcome.Declined:
                return await EndAsync(topUp, answer.Code ?? DeclineCodes.DoNotHonor, cancellationToken);

            default:
                // The network could not be reached, or its answer makes no sense here. What the gateway does not go on to take is never taken.
                return await EndAsync(topUp, answer.Code ?? DeclineCodes.RailUnavailable, cancellationToken);
        }
    }

    private Task<TopUp> EndAsync(TopUp topUp, string reason, CancellationToken cancellationToken) =>
        topUps.SaveAsync(topUp.End(reason, time.GetUtcNow()), entry: null, cancellationToken);

    /// <summary>
    /// Finishes it, or leaves the rest to the sweep when something fails. The person is told that their money is on its way, which it is, and
    /// not shown an error.
    /// </summary>
    [SuppressMessage(
        "Design", "CA1031:Do not catch general exception types", Justification = "What was done is saved, the failure is logged, and the sweep does the rest.")]
    private async Task<TopUp> TryFinishAsync(TopUp topUp, CancellationToken cancellationToken)
    {
        try
        {
            return await FinishAsync(topUp, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogNotFinished(logger, exception, topUp.TopUpId);
            return await topUps.FindAsync(topUp.TopUpId, cancellationToken) ?? topUp;
        }
    }

    /// <summary>Takes the money, puts it into the wallet, and gives it back if it may not go in: whatever of that is still to be done.</summary>
    private async Task<TopUp> FinishAsync(TopUp topUp, CancellationToken cancellationToken)
    {
        var issuer = wallets.BalanceOf(await wallets.GetAsync(topUp.WalletId, cancellationToken)).Issuer;
        if (topUp.Status == TopUpStatus.Approved)
        {
            var takenAt = await Cards.CaptureAsync(topUp.Card!.RailReference!, topUp.Cost.Charged, cancellationToken);
            var now = time.GetUtcNow();
            var taken = topUp.Take(takenAt, now);
            topUp = await topUps.SaveAsync(taken, WalletPostings.CardCharged(issuer, taken, now), cancellationToken);
        }

        if (topUp.Status == TopUpStatus.Taken)
        {
            topUp = await PutInAsync(topUp, cancellationToken);
        }

        if (topUp.Status == TopUpStatus.Returning)
        {
            var returnedAt = await Cards.RefundAsync(
                topUp.Card!.RailReference!, topUp.Cost.Charged, $"top-up-{topUp.TopUpId:N}", cancellationToken);
            var now = time.GetUtcNow();
            topUp = await topUps.SaveAsync(
                topUp.GiveBack(now), WalletPostings.CardReturned(issuer, topUp, returnedAt, now), cancellationToken);
        }

        return topUp;
    }

    /// <summary>Puts the money into the wallet. If it may not go in any more, it is on its way back to the card after this.</summary>
    private async Task<TopUp> PutInAsync(TopUp topUp, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            var wallet = await wallets.GetAsync(topUp.WalletId, cancellationToken);
            var balance = wallets.BalanceOf(wallet);
            var now = time.GetUtcNow();
            if ((wallet.Holder.Standing.WhyMoneyStands(now) ?? balance.WhyItDoesNotFit(topUp.Cost.Amount, wallet.MostItMayHold)) is { } refusal)
            {
                return await topUps.SaveAsync(topUp.SendBack(refusal.Code, now), entry: null, cancellationToken);
            }

            // What the app asks for comes with a key of the app's own choice. This one nobody can choose, so it is never taken.
            var movement = balance.Add(
                topUp.Cost.Amount, wallet.MostItMayHold, topUp.Card!.Instrument.Label, Guid.NewGuid().ToString("N"), now);
            try
            {
                return await topUps.SaveAddedAsync(
                    topUp.PutIn(movement.MovementId, now), balance, movement, WalletPostings.For(balance, movement, topUp), cancellationToken);
            }
            catch (WalletConcurrencyException) when (tries < MaxTries)
            {
                // The person paid at the same moment, or the wallet was frozen. Look again.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The card network gave no answer for top-up {TopUpId}. It ends, and nothing is taken.")]
    private static partial void LogNoAnswer(ILogger logger, Exception exception, Guid topUpId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Top-up {TopUpId} is not finished yet (the card network or the database failed). It is tried again.")]
    private static partial void LogNotFinished(ILogger logger, Exception exception, Guid topUpId);
}
