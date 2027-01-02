using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>What it costs to add money with a card, the steps on the way into the wallet, and what each of them does to the books.</summary>
public sealed class TopUpTests
{
    private const string Issuer = "test-issuer";
    private static readonly DateTimeOffset At = Fixtures.Start;
    private static readonly TopUpTerms Terms = new(FeeBasisPoints: 200, TaxBasisPoints: 1_800, ExchangeMarginBasisPoints: 100, TimeSpan.FromSeconds(30));
    private static readonly PaymentInstrument Card = new(PaymentMethod.Card, "Visa ····0000", "Visa", "0000", "GB");

    [Theory]
    [InlineData("USD", 5_000, 100, 18, 84.74576271, 83.8983, 61.01)]
    [InlineData("GBP", 5_000, 100, 18, 107.62711864, 106.5508, 48.04)]
    [InlineData("USD", 500.01, 10.01, 1.81, 84.74576271, 83.8983, 6.11)] // each part is rounded up to a whole paisa
    [InlineData("JPY", 200_000, 4_000, 720, 0.55932203, 0.5537, 369_731)] // and what a card pays to its own smallest coin
    [InlineData("KWD", 5_000, 100, 18, 275.42372881, 272.6694, 18.770)]
    public async Task WhatACardPays_IsTheAmountTheFeeAndTheTax_AtOneRate(
        string currency, decimal amount, decimal fee, decimal tax, decimal market, decimal rate, decimal charged)
    {
        var cost = await CostAsync(amount, currency, Terms);

        Assert.Equal(new TopUpCost(Inr(amount), Inr(fee), Inr(tax), market, rate, In(currency, charged)), cost);
        Assert.Equal(Inr(amount + fee + tax), cost.Total);
    }

    [Fact]
    public async Task WithoutAFeeOrAMargin_TheCardPaysTheAmountAtTheMarketRate()
    {
        var cost = await CostAsync(5_000m, "USD", Terms with { FeeBasisPoints = 0, ExchangeMarginBasisPoints = 0 });

        Assert.Equal(new TopUpCost(Inr(5_000m), Inr(0), Inr(0), 84.74576271m, 84.7457m, In("USD", 59.01m)), cost); // 59.0000… is not enough
    }

    [Fact]
    public async Task WhateverIsAdded_TheCardPaysEnough_AndNotACentMore()
    {
        var random = new Random(20261230);
        foreach (var currency in Enumerable.Repeat(new[] { "USD", "GBP", "EUR", "AUD", "CAD", "JPY" }, 100).SelectMany(all => all))
        {
            var terms = Terms with { FeeBasisPoints = random.Next(0, 500), ExchangeMarginBasisPoints = random.Next(0, 500) };
            var cost = await CostAsync(random.Next(1, 20_000_000) / 100m, currency, terms);

            Assert.True(cost.Charged.Amount * cost.Rate >= cost.Total.Amount, $"{cost}");
            Assert.True((cost.Charged.Amount - Money.Smallest(cost.Charged.Asset).Amount) * cost.Rate < cost.Total.Amount, $"{cost}");
            Assert.True(cost.Rate <= cost.MarketRate, $"{cost}");
        }
    }

    [Fact]
    public async Task ACost_NeedsAnAmount_AFreshPrice_AndACurrencyThatIsWorthSomething()
    {
        PriceObservation[] prices = [new(Fixtures.Usd.Id, Fixtures.Inr.Id, 84m, At, At, "test")];

        AssertRefused("INVALID_AMOUNT", () => TopUpCost.Of(Inr(0), Fixtures.Usd, prices, Terms, At));
        Assert.NotNull(TopUpCost.Of(Inr(500m), Fixtures.Usd, prices, Terms, At.AddSeconds(30)));
        AssertRefused("PRICE_STALE", () => TopUpCost.Of(Inr(500m), Fixtures.Usd, prices, Terms, At.AddSeconds(31)));

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => CostAsync(500m, "NGN", Terms));
        Assert.Equal(("PRICE_TOO_SMALL", "One NGN is worth too little INR to be exchanged here."), (refusal.Code, refusal.Message));

        // A currency worth exactly a tenth is still taken, and one worth any less is not.
        TopUpCost AtMarket(decimal price) => TopUpCost.Of(
            Inr(500m), Fixtures.Usd, [new(Fixtures.Usd.Id, Fixtures.Inr.Id, price, At, At, "test")], Terms with { ExchangeMarginBasisPoints = 0 }, At);
        Assert.Equal(0.1m, AtMarket(0.1m).Rate);
        AssertRefused("PRICE_TOO_SMALL", () => AtMarket(0.0999m));
    }

    [Fact]
    public async Task AnOffer_IsHeldForAWhile_AndThenHasToBeAskedForAgain()
    {
        var offer = await OfferAsync();

        Assert.Equal((TopUpStatus.Offered, At, At.AddMinutes(10), At, 0), (offer.Status, offer.OfferedAt, offer.HeldUntil, offer.Since, offer.Version));
        Assert.Equal((null, null, null, false), (offer.Card, offer.MovementId, offer.Reason, offer.IsUnderWay));
        Assert.NotEqual(offer.TopUpId, (await OfferAsync()).TopUpId);

        var lastMoment = offer.HeldUntil.AddTicks(-1);
        var started = offer.PayWith(Card, lastMoment, TimeSpan.FromMinutes(5));
        Assert.Equal(offer with { Status = TopUpStatus.Started, Since = lastMoment, Card = new TopUpCard(Card, lastMoment, lastMoment.AddMinutes(5)) }, started);
        AssertRefused("OFFER_OVER", () => offer.PayWith(Card, offer.HeldUntil, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task TheWayIntoTheWallet_KeepsWhenEachStepWasTaken()
    {
        var started = (await OfferAsync()).PayWith(Card, At.AddMinutes(1), TimeSpan.FromMinutes(10));

        var asked = started.AskForCode("card_1", 3, At.AddMinutes(2));
        Assert.Equal(
            started with { Status = TopUpStatus.AwaitingCode, Since = At.AddMinutes(2), Card = started.Card! with { RailReference = "card_1", TriesLeft = 3 } }, asked);

        var wrong = asked.CodeWasWrong(At.AddMinutes(3));
        Assert.Equal(asked with { Card = asked.Card! with { TriesLeft = 2 } }, wrong); // it has waited for a code since the bank asked

        var approved = wrong.Approve("card_1", At.AddMinutes(4));
        Assert.Equal(wrong with { Status = TopUpStatus.Approved, Since = At.AddMinutes(4) }, approved);

        var taken = approved.Take(At.AddMinutes(4.5), At.AddMinutes(5));
        Assert.Equal(approved with { Status = TopUpStatus.Taken, Since = At.AddMinutes(5), Card = approved.Card! with { TakenAt = At.AddMinutes(4.5) } }, taken);

        var movement = Guid.NewGuid();
        Assert.Equal(taken with { Status = TopUpStatus.Added, Since = At.AddMinutes(6), MovementId = movement }, taken.PutIn(movement, At.AddMinutes(6)));
        Assert.True(new[] { started, asked, wrong, approved, taken }.All(step => step.IsUnderWay));
        Assert.False(taken.PutIn(movement, At).IsUnderWay);

        // A card whose bank asks for no code is approved at once, and has its reference from then on.
        Assert.Equal(("card_2", null), (started.Approve("card_2", At).Card!.RailReference, started.Approve("card_2", At).Card!.TriesLeft));
    }

    [Fact]
    public async Task TheLastWrongCode_EndsIt()
    {
        var asked = (await OfferAsync()).PayWith(Card, At, TimeSpan.FromMinutes(10)).AskForCode("card_1", 2, At);

        var ended = asked.CodeWasWrong(At.AddMinutes(1)).CodeWasWrong(At.AddMinutes(2));

        Assert.Equal((TopUpStatus.NotTaken, "AUTHENTICATION_FAILED", At.AddMinutes(2), 0), (ended.Status, ended.Reason, ended.Since, ended.Card!.TriesLeft));
        Assert.False(ended.IsUnderWay);
    }

    [Fact]
    public async Task MoneyThatMayNotGoIn_GoesBackToTheCard()
    {
        var taken = (await AtEachStepAsync())[TopUpStatus.Taken];

        var returning = taken.SendBack("WALLET_FROZEN", At.AddMinutes(1));
        Assert.Equal(taken with { Status = TopUpStatus.Returning, Since = At.AddMinutes(1), Reason = "WALLET_FROZEN" }, returning);
        var returned = returning.GiveBack(At.AddMinutes(2));
        Assert.Equal(returning with { Status = TopUpStatus.Returned, Since = At.AddMinutes(2) }, returned);
        Assert.Equal((false, false), (returning.IsUnderWay, returned.IsUnderWay)); // another card can be used meanwhile
    }

    [Fact]
    public async Task MoneyIsOnItsWay_FromWhenTheBankAgrees_UntilItIsInTheWalletOrBackOnTheCard() =>
        Assert.Equal(
            [TopUpStatus.Approved, TopUpStatus.Taken, TopUpStatus.Returning],
            (await AtEachStepAsync()).Values.Where(topUp => topUp.IsOnItsWay).Select(topUp => topUp.Status).Order());

    [Fact]
    public async Task NoStep_IsTakenOutOfTurn()
    {
        var steps = new (TopUpStatus Next, TopUpStatus[] From, Func<TopUp, TopUp> Take)[]
        {
            (TopUpStatus.Started, [TopUpStatus.Offered], topUp => topUp.PayWith(Card, At, TimeSpan.FromMinutes(10))),
            (TopUpStatus.AwaitingCode, [TopUpStatus.Started], topUp => topUp.AskForCode("card_1", 3, At)),
            (TopUpStatus.Approved, [TopUpStatus.Started, TopUpStatus.AwaitingCode], topUp => topUp.Approve("card_1", At)),
            (TopUpStatus.NotTaken, [TopUpStatus.Started, TopUpStatus.AwaitingCode], topUp => topUp.End("DO_NOT_HONOR", At)),
            (TopUpStatus.Taken, [TopUpStatus.Approved], topUp => topUp.Take(At, At)),
            (TopUpStatus.Added, [TopUpStatus.Taken], topUp => topUp.PutIn(Guid.NewGuid(), At)),
            (TopUpStatus.Returning, [TopUpStatus.Taken], topUp => topUp.SendBack("WALLET_FULL", At)),
            (TopUpStatus.Returned, [TopUpStatus.Returning], topUp => topUp.GiveBack(At)),
        };
        var each = await AtEachStepAsync();
        Assert.Equal(Enum.GetValues<TopUpStatus>().Order(), each.Keys.Order());
        foreach (var (status, topUp) in each)
        {
            Assert.Equal(status, topUp.Status);
            foreach (var (next, from, take) in steps)
            {
                if (from.Contains(status))
                {
                    Assert.Equal(next, take(topUp).Status);
                }
                else
                {
                    var given = topUp with { Card = topUp.Card ?? new TopUpCard(Card, At, At) }; // so that nothing but the order is wrong
                    var mistake = Assert.Throws<InvalidOperationException>(() => take(given));
                    Assert.Equal($"Top-up {topUp.TopUpId} is {status} and cannot become {next}.", mistake.Message);
                }
            }
        }
    }

    [Fact]
    public async Task WhatWasTakenFromACard_IsOwedToThePerson_UntilItIsInTheWallet()
    {
        var taken = (await AtEachStepAsync())[TopUpStatus.Taken];

        var charged = WalletPostings.CardCharged(Issuer, taken, At.AddMinutes(2));
        Assert.Equal(("WALLET_CARD_CHARGED", taken.TopUpId, At.AddMinutes(2)), (charged.Kind, charged.OrderId, charged.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, "card_1", In("USD", 61.01m), At.AddMinutes(1)), charged.External);
        Assert.Equal(
            [("assets:wallet_funds:test-issuer", EntrySide.Debit, In("USD", 61.01m)), ("liabilities:wallet_card_money", EntrySide.Credit, In("USD", 61.01m))],
            charged.Lines.Select(line => (line.Account.Code, line.Side, line.Amount)));

        var balance = WalletBalance.Open(taken.WalletId, Issuer, Fixtures.Inr);
        var movement = balance.Add(taken.Cost.Amount, Inr(200_000m), "Visa ····0000", "request-1", At.AddMinutes(3));
        var added = WalletPostings.For(balance, movement, taken);
        Assert.Equal(("WALLET_MONEY_ADDED", movement.MovementId, At.AddMinutes(3)), (added.Kind, added.OrderId, added.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, $"sbx_wm_{movement.MovementId:N}", Inr(5_000m), At.AddMinutes(3)), added.External);
        Assert.Equal(
            [
                ("assets:receivable_from_wallet_issuer:test-issuer", "INR", 118m),
                ("assets:wallet_funds:test-issuer", "INR", 5_000m),
                ("assets:wallet_funds:test-issuer", "USD", 0m),
                ("liabilities:wallet_balances", "INR", -5_000m),
                ("liabilities:wallet_card_money", "USD", 0m),
                ("liabilities:wallet_gst_payable", "INR", -18m),
                ("revenue:wallet_fees", "INR", -100m),
            ],
            LedgerBalances.Compute([charged, added]).Select(account => (account.Account, account.Asset.ToString(), account.DebitMinusCredit)));
    }

    [Fact]
    public async Task WhatGoesStraightBack_LeavesNothingInTheBooks()
    {
        var returning = (await AtEachStepAsync())[TopUpStatus.Returning];

        var returned = WalletPostings.CardReturned(Issuer, returning, At.AddMinutes(4), At.AddMinutes(5));

        Assert.Equal(("WALLET_CARD_RETURNED", returning.TopUpId, At.AddMinutes(5)), (returned.Kind, returned.OrderId, returned.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, "card_1", In("USD", 61.01m), At.AddMinutes(4)), returned.External);
        Assert.All(
            LedgerBalances.Compute([WalletPostings.CardCharged(Issuer, returning, At), returned]), account => Assert.Equal(0m, account.DebitMinusCredit));
    }

    [Theory]
    [InlineData("2026-11-24T12:00:00Z", "2026-10-31T18:30:00Z")]
    [InlineData("2026-11-30T18:29:59Z", "2026-10-31T18:30:00Z")] // still November in India
    [InlineData("2026-11-30T18:30:00Z", "2026-11-30T18:30:00Z")] // December begins there while it is November in London
    [InlineData("2027-01-01T00:00:00+05:30", "2026-12-31T18:30:00Z")]
    public void AMonth_BeginsWhenItDoesInIndia(string at, string began)
    {
        var start = DaysInIndia.StartOfMonth(DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal((DateTimeOffset.Parse(began, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.Zero), (start, start.Offset));
    }

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static Money In(string currency, decimal amount) => new(amount, Fixtures.Catalog.Get(AssetId.Fiat(currency)));

    private static async Task<TopUpCost> CostAsync(decimal amount, string currency, TopUpTerms terms)
    {
        var card = Fixtures.Catalog.Get(AssetId.Fiat(currency));
        var prices = await new SandboxPriceFeed(new ManualTimeProvider(At)).GetRouteAsync(card.Id, Fixtures.Inr.Id, CancellationToken.None);
        return TopUpCost.Of(Inr(amount), card, prices, terms, At);
    }

    private static async Task<TopUp> OfferAsync() =>
        TopUp.Offer(Guid.NewGuid(), await CostAsync(5_000m, "USD", Terms), At, TimeSpan.FromMinutes(10));

    /// <summary>One top-up as it is at every step it can be at.</summary>
    private static async Task<Dictionary<TopUpStatus, TopUp>> AtEachStepAsync()
    {
        var offer = await OfferAsync();
        var started = offer.PayWith(Card, At, TimeSpan.FromMinutes(10));
        var approved = started.Approve("card_1", At);
        var taken = approved.Take(At.AddMinutes(1), At.AddMinutes(1));
        var returning = taken.SendBack("WALLET_FROZEN", At);
        return new TopUp[]
        {
            offer, started, started.AskForCode("card_1", 3, At), approved, taken, taken.PutIn(Guid.NewGuid(), At), started.End("DO_NOT_HONOR", At),
            returning, returning.GiveBack(At),
        }.ToDictionary(topUp => topUp.Status);
    }

    private static void AssertRefused(string code, Func<object> attempt) => Assert.Equal(code, Assert.Throws<GatewayRuleException>(attempt).Code);
}
