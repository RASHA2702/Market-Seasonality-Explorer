using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>What is left in a wallet and goes back to the cards it came from: how much each gets, the steps on the way, and the books.</summary>
public sealed class SendBackTests
{
    private const string Issuer = "test-issuer";
    private static readonly DateTimeOffset At = Fixtures.Start;
    private static readonly PaymentInstrument Card = new(PaymentMethod.Card, "Visa ····0000", "Visa", "0000", "GB");
    private static readonly SendBackRate Dollars = new(84.74576271m, 85.5933m);
    private static readonly SendBackRate Pounds = new(107.62711864m, 108.7034m);

    [Theory]
    [InlineData("USD", 100, 84.74576271, 85.5933)]
    [InlineData("GBP", 100, 107.62711864, 108.7034)]
    [InlineData("JPY", 100, 0.55932203, 0.5650)]
    [InlineData("KWD", 100, 275.42372881, 278.1780)]
    [InlineData("USD", 0, 84.74576271, 84.7458)] // rounded up, so whoever exchanges it never loses by that
    public async Task WhoeverExchangesTheMoney_GetsTheSameMarginOnTheWayBack(string currency, int margin, decimal market, decimal rate)
    {
        var card = Fixtures.Catalog.Get(AssetId.Fiat(currency));
        var prices = await new SandboxPriceFeed(new ManualTimeProvider(At)).GetRouteAsync(card.Id, Fixtures.Inr.Id, CancellationToken.None);

        Assert.Equal(new SendBackRate(market, rate), SendBackRate.Of(card, Fixtures.Inr, prices, margin, TimeSpan.FromSeconds(30), At));
    }

    [Fact]
    public void ARate_NeedsAFreshPrice()
    {
        PriceObservation[] prices = [new(Fixtures.Usd.Id, Fixtures.Inr.Id, 84m, At, At, "test")];

        Assert.Equal(new SendBackRate(84m, 84.84m), SendBackRate.Of(Fixtures.Usd, Fixtures.Inr, prices, 100, TimeSpan.FromSeconds(30), At.AddSeconds(30)));
        AssertRefused("PRICE_STALE", () => SendBackRate.Of(Fixtures.Usd, Fixtures.Inr, prices, 100, TimeSpan.FromSeconds(30), At.AddSeconds(31)));
    }

    [Theory]
    [InlineData(5_000, 5_000, 61.01, 85.5933, 5_000, 58.41)] // the fee for adding it is not given back, and the margin was taken twice
    [InlineData(8_000, 5_000, 61.01, 85.5933, 5_000, 58.41)] // no more than this payment put in
    [InlineData(1_234.56, 5_000, 61.01, 85.5933, 1_234.56, 14.42)] // a part of it, and the card gets whole cents
    [InlineData(0.86, 5_000, 61.01, 85.5933, 0.86, 0.01)]
    [InlineData(5_000, 5_000, 61.01, 80, 4_880.80, 61.01)] // the rupee has risen: no card gets more than it paid, and the rest stays
    [InlineData(5_000, 5_000, 61.01, 81.2345, 4_956.12, 61.01)] // which costs a whole paisa for the last part of one
    [InlineData(5_000, 4_880.80, 61.01, 80, 4_880.80, 61.01)]
    public void WhatACardGets_IsWhatIsLeft_AtTheRate(decimal left, decimal put, decimal paid, decimal rate, decimal amount, decimal returned)
    {
        var cost = SendBackCost.Of(Inr(left), Charge(put, Usd(paid)), new SendBackRate(79m, rate));

        Assert.Equal(new SendBackCost(Inr(amount), 79m, rate, Usd(returned)), cost);
    }

    [Theory]
    [InlineData(0, 5_000, 61.01)] // the wallet is empty
    [InlineData(0.85, 5_000, 61.01)] // less than a cent
    [InlineData(5_000, 0.85, 61.01)]
    [InlineData(5_000, 100, 0)] // the card has everything back already
    public void WhatWouldNotEvenBeACent_StaysInTheWallet(decimal left, decimal put, decimal paid) =>
        Assert.Null(SendBackCost.Of(Inr(left), Charge(put, Usd(paid)), Dollars));

    [Fact]
    public void WhateverIsLeft_ACardGetsNoMoreThanItIsWorth_NorThanItPaid_AndLosesLessThanACent()
    {
        var random = new Random(20261230);
        var (sent, capped, kept) = (0, 0, 0);
        foreach (var currency in Enumerable.Repeat(new[] { "USD", "GBP", "EUR", "AUD", "CAD", "JPY", "KWD" }, 200).SelectMany(all => all))
        {
            var card = Fixtures.Catalog.Get(AssetId.Fiat(currency));
            var cent = Money.Smallest(card).Amount;
            var rate = new SendBackRate(1m, random.Next(1_000, 3_000_000) / 10_000m);
            var left = Inr(random.Next(0, 2_000_000) / 100m);
            var put = random.Next(1, 2_000_000) / 100m;
            var charge = Charge(put, Money.RoundUp(put / rate.Rate * random.Next(80, 130) / 100m, card));

            if (SendBackCost.Of(left, charge, rate) is not { } cost)
            {
                Assert.True(Math.Min(left.Amount, put) < cent * rate.Rate, $"{left} {charge} {rate}");
                kept++;
                continue;
            }

            var worth = cost.Returned.Amount * rate.Rate;
            Assert.InRange(cost.Amount.Amount, worth, Math.Min(left.Amount, put));
            Assert.InRange(cost.Returned.Amount, cent, charge.Charged.Amount);
            if (cost.Amount.Amount == Math.Min(left.Amount, put))
            {
                Assert.True(cost.Amount.Amount - worth < cent * rate.Rate, $"{cost}");
                sent++;
            }
            else
            {
                Assert.Equal(charge.Charged, cost.Returned);
                Assert.True(cost.Amount.Amount - worth < 0.01m, $"{cost}");
                capped++;
            }
        }

        Assert.True(sent > 500 && capped > 50 && kept > 5, $"{sent} {capped} {kept}"); // each of these was tried
    }

    [Fact]
    public void WhatIsLeft_GoesToTheCardThatPaidLast_AndThenToTheOnesBefore()
    {
        var walletId = Guid.NewGuid();
        var (pounds, dollars, older) = (Charge(4_000m, Gbp(38.43m)), Charge(5_000m, Usd(61.01m)), Charge(5_000m, Usd(61.01m)));

        var parts = Offer(6_000m, [pounds, dollars, older], walletId);

        Assert.Equal(
            [(pounds.TopUpId, new SendBackCost(Inr(4_000m), 107.62711864m, 108.7034m, Gbp(36.79m))), (dollars.TopUpId, new SendBackCost(Inr(2_000m), 84.74576271m, 85.5933m, Usd(23.36m)))],
            parts.Select(part => (part.TopUpId, part.Cost)));
        Assert.All(parts, part => Assert.Equal(
            new SendBack(
                part.SendBackId, parts[0].OfferId, walletId, part.TopUpId, Card, $"card_{part.TopUpId:N}", part.Cost, At, At.AddMinutes(10), SendBackStatus.Offered, At, null, 0),
            part));
        Assert.Equal($"send-back-{parts[0].SendBackId:N}", parts[0].RefundKey);
        Assert.Equal(3, parts.Select(part => part.SendBackId).Append(parts[0].OfferId).Distinct().Count());
        Assert.NotEqual(parts[0].OfferId, Offer(6_000m, [pounds, dollars, older], walletId)[0].OfferId);
    }

    [Fact]
    public void WhatNoCardCanTake_IsNotOffered()
    {
        var (tiny, dollars) = (Charge(0.50m, Usd(0.01m)), Charge(5_000m, Usd(61.01m)));

        Assert.Equal([(dollars.TopUpId, Inr(5_000m))], Offer(9_000m, [tiny, dollars]).Select(part => (part.TopUpId, part.Cost.Amount)));
        Assert.Empty(Offer(9_000m, [tiny]));
        Assert.Empty(Offer(9_000m, []));
        Assert.Empty(Offer(0m, [dollars]));
    }

    [Fact]
    public void MoneyGoesBackForTwentyPaymentsAtOnce_AndForTheRestTheNextTime()
    {
        var charges = Enumerable.Range(1, 23).Select(number => number == 5 ? Charge(0.50m, Usd(0.01m)) : Charge(100m, Usd(1.23m))).ToList();

        var parts = Offer(200_000m, charges);

        Assert.Equal(20, SendBack.MostAtOnce);
        Assert.Equal(charges.Take(21).Where(charge => charge.Amount == Inr(100m)).Select(charge => charge.TopUpId), parts.Select(part => part.TopUpId));
    }

    [Fact]
    public void SomebodyAgreesInTime_AndThenTheMoneyIsOnItsWay()
    {
        var offer = Offer(5_000m, [Charge(5_000m, Usd(61.01m))])[0];
        var (movement, lastMoment) = (Guid.NewGuid(), offer.HeldUntil.AddTicks(-1));

        var returning = offer.TakeOut(movement, lastMoment);
        Assert.Equal(offer with { Status = SendBackStatus.Returning, Since = lastMoment, MovementId = movement }, returning);
        var returned = returning.GiveBack(At.AddMinutes(30));
        Assert.Equal(returning with { Status = SendBackStatus.Returned, Since = At.AddMinutes(30) }, returned);

        var refusal = AssertRefused("OFFER_OVER", () => offer.TakeOut(movement, offer.HeldUntil));
        Assert.Equal("The exchange rate was held for a while only, and that is over. Ask for a new one.", refusal.Message);
        foreach (var (status, step) in new (SendBackStatus, Func<SendBack>)[]
                 {
                     (SendBackStatus.Returning, () => returning.TakeOut(movement, At)),
                     (SendBackStatus.Returning, () => returned.TakeOut(movement, At)),
                     (SendBackStatus.Returned, () => offer.GiveBack(At)),
                     (SendBackStatus.Returned, () => returned.GiveBack(At)),
                 })
        {
            var mistake = Assert.Throws<InvalidOperationException>(step);
            Assert.EndsWith($"and cannot become {status}.", mistake.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WhatLeavesTheWallet_IsOwedInTheCurrencyOfTheCard_UntilTheCardHasIt()
    {
        var offer = Offer(5_000m, [Charge(5_000m, Usd(61.01m))])[0];
        var balance = WalletBalance.Open(offer.WalletId, Issuer, Fixtures.Inr);
        var added = balance.Add(Inr(5_000m), Inr(200_000m), "Visa ····0000", "request-1", At);
        var before = WalletPostings.For(balance, added);
        var movement = balance.SendBack(offer.Cost.Amount, "Visa ····0000", "request-2", At.AddMinutes(1));
        var returning = offer.TakeOut(movement.MovementId, At.AddMinutes(1));

        var sent = WalletPostings.For(balance, movement, returning);
        Assert.Equal(("WALLET_SENT_BACK", movement.MovementId, At.AddMinutes(1)), (sent.Kind, sent.OrderId, sent.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, $"sbx_wm_{movement.MovementId:N}", Inr(5_000m), At.AddMinutes(1)), sent.External);
        Assert.Equal(
            [
                ("assets:wallet_funds:test-issuer", "INR", 0m),
                ("assets:wallet_funds:test-issuer", "USD", 58.41m),
                ("liabilities:wallet_balances", "INR", 0m),
                ("liabilities:wallet_card_money", "USD", -58.41m),
            ],
            Books(before, sent));

        var returned = WalletPostings.CardReturned(Issuer, returning, At.AddMinutes(2), At.AddMinutes(3));
        Assert.Equal(("WALLET_CARD_RETURNED", returning.SendBackId, At.AddMinutes(3)), (returned.Kind, returned.OrderId, returned.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, returning.RefundKey, Usd(58.41m), At.AddMinutes(2)), returned.External);
        Assert.All(Books(before, sent, returned), account => Assert.Equal(0m, account.Amount));
    }

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static Money Usd(decimal amount) => new(amount, Fixtures.Usd);

    private static Money Gbp(decimal amount) => new(amount, Fixtures.Catalog.Get(AssetId.Fiat("GBP")));

    private static CardCharge Charge(decimal put, Money paid)
    {
        var topUpId = Guid.NewGuid();
        return new CardCharge(topUpId, Card, $"card_{topUpId:N}", Inr(put), paid);
    }

    private static IReadOnlyList<SendBack> Offer(decimal left, IReadOnlyList<CardCharge> charges, Guid? walletId = null) =>
        SendBack.Offer(
            walletId ?? Guid.NewGuid(),
            Inr(left),
            charges,
            new Dictionary<AssetId, SendBackRate> { [Fixtures.Usd.Id] = Dollars, [AssetId.Fiat("GBP")] = Pounds },
            At,
            TimeSpan.FromMinutes(10));

    private static IEnumerable<(string Account, string Currency, decimal Amount)> Books(params JournalEntry[] entries) =>
        LedgerBalances.Compute(entries).Select(account => (account.Account, account.Asset.ToString(), account.DebitMinusCredit));

    private static GatewayRuleException AssertRefused(string code, Func<object> attempt)
    {
        var refusal = Assert.Throws<GatewayRuleException>(attempt);
        Assert.Equal(code, refusal.Code);
        return refusal;
    }
}
