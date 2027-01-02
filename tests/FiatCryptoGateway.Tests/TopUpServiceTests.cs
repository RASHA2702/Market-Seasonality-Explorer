using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Adding money with a card: what it costs is shown first, the card's bank is asked once, and whatever happens on the way, the money ends up
/// in the wallet or on the card, and the books say so.
/// </summary>
public sealed class TopUpServiceTests
{
    private const string British = "4000008260000000";
    private const string American = "4000008400000001";
    private const string AsksForACode = "4000002760003184";
    private const string AsksAndIsEmpty = "4000008260003178";
    private const string Indian = "4111111111111111";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly InMemoryLedgerStore _ledger = new();
    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly WalletOptions _options = new();
    private readonly PricingOptions _pricing = new();
    private readonly ProcessorOptions _processor = new();
    private readonly LockWatch _locks = new(new InMemoryOrderLocks());
    private readonly LogSink _logs = new();
    private readonly InMemoryWalletStore _money;
    private readonly InMemoryWalletHolderStore _holders;
    private readonly WatchedTopUpStore _store;
    private readonly ScriptedCardNetwork _network;
    private readonly WalletService _wallets;
    private readonly TopUpService _topUps;

    public TopUpServiceTests()
    {
        _money = new InMemoryWalletStore(_ledger);
        _holders = new InMemoryWalletHolderStore(_money);
        _store = new WatchedTopUpStore(new InMemoryTopUpStore(_money, _ledger));
        _network = new ScriptedCardNetwork(_time);
        _wallets = new WalletService(_money, _holders, Fixtures.Catalog, Options.Create(_options), _time);
        _topUps = new TopUpService(
            _wallets,
            _store,
            new SandboxPriceFeed(_time),
            new PaymentRailSet([_network]),
            _locks,
            Fixtures.Catalog,
            Options.Create(_options),
            Options.Create(_pricing),
            Options.Create(_processor),
            _time,
            new CapturingLogger<TopUpService>(_logs));
    }

    [Fact]
    public async Task BeforeAnything_ThePersonIsToldWhatTheyCanAdd_AndWhatItCosts()
    {
        var wallet = await OpenAsync();

        var rules = await _topUps.GetRulesAsync(wallet, None);
        Assert.Equal(["USD", "GBP", "EUR", "AUD", "CAD"], rules.CardCurrencies.Select(currency => currency.Id.Code));
        Assert.Equal((Inr(500m), Inr(200_000m), Inr(200_000m), Inr(0)), (rules.LeastAtOnce, rules.MostNow, rules.MostInAMonth, rules.AddedThisMonth));
        Assert.Equal((200, 1_800), (rules.FeeBasisPoints, rules.TaxBasisPoints));

        await AddAsync(wallet, 60_000m);
        await _wallets.PayAsync(wallet, 10_000m, "Asha's Tea", "request-1", None);
        rules = await _topUps.GetRulesAsync(wallet, None);
        Assert.Equal((Inr(140_000m), Inr(60_000m)), (rules.MostNow, rules.AddedThisMonth)); // spending makes no new room in the month

        await _money.GiveAsync(wallet, Inr(100_000m), _time.GetUtcNow());
        Assert.Equal(Inr(50_000m), (await _topUps.GetRulesAsync(wallet, None)).MostNow); // and a full wallet has none at all
        _options.MostAddedInAMonth = 50_000m;
        Assert.Equal(Inr(0), (await _topUps.GetRulesAsync(wallet, None)).MostNow);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _topUps.GetRulesAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task AnOffer_SaysWhatTheCardWillPay_AndTakesThePlaceOfTheOneBefore()
    {
        var wallet = await OpenAsync();

        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);

        Assert.Equal((wallet, TopUpStatus.Offered, _time.GetUtcNow(), _time.GetUtcNow().AddMinutes(10), 1), (offer.WalletId, offer.Status, offer.OfferedAt, offer.HeldUntil, offer.Version));
        Assert.Equal((Inr(5_000m), Inr(100m), Inr(18m), 106.5508m, In("GBP", 48.04m)), (offer.Cost.Amount, offer.Cost.Fee, offer.Cost.Tax, offer.Cost.Rate, offer.Cost.Charged));
        Assert.Equal(offer, await _topUps.GetAsync(wallet, offer.TopUpId, None));
        Assert.Equal(Inr(0), await BalanceAsync(wallet));

        var another = await _topUps.OfferAsync(wallet, 6_000m, "USD", None);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _topUps.GetAsync(wallet, offer.TopUpId, None));
        Assert.Equal(another, await _topUps.GetAsync(wallet, another.TopUpId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _topUps.GetAsync(Guid.NewGuid(), another.TopUpId, None)); // it is this wallet's only
        Assert.Empty(_network.Asked);
    }

    [Fact]
    public async Task TheSettings_SayWhatItCosts()
    {
        (_options.FeeBasisPoints, _options.ExchangeMarginBasisPoints, _options.OfferMinutes, _pricing.GstBasisPoints) = (300, 0, 2, 1_000);

        var offer = await _topUps.OfferAsync(await OpenAsync(), 5_000m, "USD", None);

        Assert.Equal((Inr(150m), Inr(15m), 84.7457m, In("USD", 60.95m)), (offer.Cost.Fee, offer.Cost.Tax, offer.Cost.Rate, offer.Cost.Charged));
        Assert.Equal(_time.GetUtcNow().AddMinutes(2), offer.HeldUntil);

        _pricing.MaximumPriceAgeSeconds = 0; // the sandbox's prices are a second old
        await AssertRefusedAsync("PRICE_STALE", async () => await _topUps.OfferAsync(await OpenAsync(), 5_000m, "USD", None));
    }

    [Fact]
    public async Task WhatCannotBeAdded_IsNotOffered()
    {
        var wallet = await OpenAsync();

        foreach (var currency in new[] { null, "", "usd", "JPY", "INR", "USDC" })
        {
            var refusal = await AssertRefusedAsync("CURRENCY_NOT_ACCEPTED", () => _topUps.OfferAsync(wallet, 5_000m, currency, None));
            Assert.Equal("currency must be the one the card is in: USD, GBP, EUR, AUD, CAD.", refusal.Message);
        }

        await AssertRefusedAsync("AMOUNT_TOO_SMALL", () => _topUps.OfferAsync(wallet, 499.99m, "USD", None));
        await AssertRefusedAsync("AMOUNT_TOO_SMALL", () => _topUps.OfferAsync(wallet, decimal.MinValue, "USD", None));
        await AssertRefusedAsync("AMOUNT_PRECISION", () => _topUps.OfferAsync(wallet, 5_000.001m, "USD", None));
        await _topUps.OfferAsync(wallet, 500m, "USD", None);
        await AssertRefusedAsync("WALLET_FULL", () => _topUps.OfferAsync(wallet, 200_000.01m, "USD", None));
        await AssertRefusedAsync("WALLET_FULL", () => _topUps.OfferAsync(wallet, decimal.MaxValue, "USD", None));
        await _topUps.OfferAsync(wallet, 200_000m, "USD", None);
        _options.MostItMayHold = 300_000m;
        var tooMuch = await AssertRefusedAsync("MONTHLY_LIMIT", () => _topUps.OfferAsync(wallet, 200_000.01m, "USD", None));
        Assert.Equal("At most 200000.00 INR can be added in a month. This month it was 0.00 INR so far.", tooMuch.Message);

        await ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));
        await AssertRefusedAsync("WALLET_FROZEN", () => _topUps.OfferAsync(wallet, 500m, "USD", None));
        await ChangeAsync(wallet, holder => holder.LiftFreeze(_time.GetUtcNow()));
        _time.Advance(TimeSpan.FromDays(31));
        await AssertRefusedAsync("VISA_OVER", () => _topUps.OfferAsync(wallet, 500m, "USD", None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _topUps.OfferAsync(Guid.NewGuid(), 500m, "USD", None));
    }

    [Fact]
    public async Task ACardThatIsApproved_PutsTheMoneyIntoTheWallet()
    {
        var wallet = await OpenAsync();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        _time.Advance(TimeSpan.FromMinutes(1));

        var added = await PayAsync(offer, British);

        Assert.Equal((TopUpStatus.Added, null, _time.GetUtcNow()), (added.Status, added.Reason, added.Since));
        Assert.Equal(
            new TopUpCard(
                new PaymentInstrument(PaymentMethod.Card, "Visa ····0000", "Visa", "0000", "GB"),
                _time.GetUtcNow(),
                _time.GetUtcNow().AddMinutes(10),
                $"card_{offer.TopUpId:N}",
                TakenAt: _time.GetUtcNow()),
            added.Card);
        Assert.Equal(added, await _topUps.GetAsync(wallet, offer.TopUpId, None));
        Assert.Equal([$"start {offer.TopUpId:N} 48.04 GBP", $"capture card_{offer.TopUpId:N} 48.04 GBP"], _network.Asked);

        Assert.Equal(Inr(5_000m), await BalanceAsync(wallet));
        var movement = Assert.Single((await _wallets.ListMovementsAsync(wallet, null, null, None)).Movements);
        Assert.Equal((added.MovementId, WalletMovementKind.MoneyAdded, Inr(5_000m), "Visa ····0000"), (movement.MovementId, movement.Kind, movement.Amount, movement.Description));
        Assert.Equal(
            [
                ("assets:receivable_from_wallet_issuer:test-issuer", "INR", 118m),
                ("assets:wallet_funds:test-issuer", "INR", 5_000m),
                ("liabilities:wallet_balances", "INR", -5_000m),
                ("liabilities:wallet_gst_payable", "INR", -18m),
                ("revenue:wallet_fees", "INR", -100m),
            ],
            await BooksAsync());
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);
    }

    [Fact]
    public async Task ABankThatAsksForACode_GetsIt_BeforeAnythingIsTaken()
    {
        var wallet = await OpenAsync();
        _processor.AuthenticationTries = 2;
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "EUR", None);

        var asked = await PayAsync(offer, AsksForACode);
        Assert.Equal((TopUpStatus.AwaitingCode, 2, $"card_{offer.TopUpId:N}"), (asked.Status, asked.Card!.TriesLeft, asked.Card.RailReference));

        var wrong = await _topUps.AnswerAsync(wallet, offer.TopUpId, "000000", None);
        Assert.Equal((TopUpStatus.AwaitingCode, 1), (wrong.Status, wrong.Card!.TriesLeft));
        Assert.DoesNotContain(_network.Asked, call => call.StartsWith("capture", StringComparison.Ordinal));
        Assert.Empty(await _ledger.ListAsync(null, None));

        var added = await _topUps.AnswerAsync(wallet, offer.TopUpId, $" {SandboxTestInstruments.Otp} ", None);
        Assert.Equal(TopUpStatus.Added, added.Status);
        Assert.Equal(Inr(5_000m), await BalanceAsync(wallet));

        // Typed again, because no answer came: nothing happens twice.
        Assert.Equal(added, await _topUps.AnswerAsync(wallet, offer.TopUpId, SandboxTestInstruments.Otp, None));
        Assert.Equal(1, _network.Asked.Count(call => call.StartsWith("capture", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WhenTheBankSaysNo_NothingIsTaken()
    {
        var wallet = await OpenAsync();
        _processor.AuthenticationTries = 2;

        var empty = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), AsksAndIsEmpty);
        empty = await _topUps.AnswerAsync(wallet, empty.TopUpId, SandboxTestInstruments.Otp, None);
        Assert.Equal((TopUpStatus.NotTaken, "INSUFFICIENT_FUNDS"), (empty.Status, empty.Reason));

        var guessed = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);
        await _topUps.AnswerAsync(wallet, guessed.TopUpId, "000000", None);
        guessed = await _topUps.AnswerAsync(wallet, guessed.TopUpId, "000001", None);
        Assert.Equal((TopUpStatus.NotTaken, "AUTHENTICATION_FAILED"), (guessed.Status, guessed.Reason));

        _network.Answer = RailResponse.Declined("DO_NOT_HONOR");
        var declined = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "USD", None), American);
        Assert.Equal((TopUpStatus.NotTaken, "DO_NOT_HONOR"), (declined.Status, declined.Reason));

        Assert.DoesNotContain(_network.Asked, call => call.StartsWith("capture", StringComparison.Ordinal));
        Assert.Empty(await _ledger.ListAsync(null, None));
        Assert.Equal((Inr(0), Inr(0)), (await BalanceAsync(wallet), (await _topUps.GetRulesAsync(wallet, None)).AddedThisMonth));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("123456789012345678901")]
    public async Task WhatCannotBeACode_IsNoTry(string? code)
    {
        var wallet = await OpenAsync();
        var asked = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);

        await AssertRefusedAsync("INVALID_CODE", () => _topUps.AnswerAsync(wallet, asked.TopUpId, code, None));

        Assert.Equal(asked, await _topUps.GetAsync(wallet, asked.TopUpId, None));
        Assert.Single(_network.Asked);

        var tried = await _topUps.AnswerAsync(wallet, asked.TopUpId, " 12345678901234567890 ", None); // one that could be, and is not
        Assert.Equal((TopUpStatus.AwaitingCode, asked.Card!.TriesLeft - 1, 2), (tried.Status, tried.Card!.TriesLeft, _network.Asked.Count));
    }

    [Fact]
    public async Task ACardThatIsRefusedHere_LeavesTheOfferStanding_AndItsBankIsNeverAsked()
    {
        var wallet = await OpenAsync();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "USD", None);

        await AssertRefusedAsync("INVALID_CARD_NUMBER", () => PayAsync(offer, "4000008260000001"));
        await AssertRefusedAsync("TEST_CARDS_ONLY", () => PayAsync(offer, "4012888888881881"));
        await AssertRefusedAsync("INVALID_EXPIRY", () => _topUps.PayAsync(wallet, offer.TopUpId, new CardInput(British, 1, 2020, "123", null), None));
        var fromIndia = await AssertRefusedAsync("CARD_COUNTRY_NOT_ACCEPTED", () => PayAsync(offer, Indian));
        Assert.Contains("Use a card from abroad. Nothing was charged.", fromIndia.Message, StringComparison.Ordinal);
        _network.Country = null;
        await AssertRefusedAsync("CARD_COUNTRY_NOT_ACCEPTED", () => PayAsync(offer, British)); // it may be from anywhere
        _network.Country = "US";
        _options.RefusedCardCountries = "IN, US";
        await AssertRefusedAsync("CARD_COUNTRY_NOT_ACCEPTED", () => PayAsync(offer, British));

        Assert.Empty(_network.Asked);
        Assert.Equal(offer, await _topUps.GetAsync(wallet, offer.TopUpId, None));
        _options.RefusedCardCountries = string.Empty;
        Assert.Equal(TopUpStatus.Added, (await PayAsync(offer, British)).Status);
    }

    [Fact]
    public async Task AnOffer_IsAcceptedOnce_InTime_AndByItsOwnerOnly()
    {
        var wallet = await OpenAsync();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        await Assert.ThrowsAsync<ResourceNotFoundException>(async () => await _topUps.PayAsync(await OpenAsync(), offer.TopUpId, Typed(British), None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(async () => await _topUps.AnswerAsync(await OpenAsync(), offer.TopUpId, "123456", None));
        Assert.Equal(offer, await _topUps.AnswerAsync(wallet, offer.TopUpId, "123456", None)); // nobody waits for a code

        var added = await PayAsync(offer, British);
        Assert.Equal(added, await PayAsync(offer, British));
        Assert.Equal(added, await PayAsync(offer, American)); // however it is asked again, the first card has paid
        Assert.Equal(2, _network.Asked.Count);
        Assert.Equal(Inr(5_000m), await BalanceAsync(wallet));

        var late = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        _time.Advance(TimeSpan.FromMinutes(10));
        await AssertRefusedAsync("OFFER_OVER", () => PayAsync(late, British));
        Assert.Equal(2, _network.Asked.Count);
    }

    [Fact]
    public async Task WhatChangedSinceTheOffer_IsLookedAtBeforeTheBankIsAsked()
    {
        var wallet = await OpenAsync();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);

        await ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));
        await AssertRefusedAsync("WALLET_FROZEN", () => PayAsync(offer, British));
        await ChangeAsync(wallet, holder => holder.LiftFreeze(_time.GetUtcNow()));
        await _money.GiveAsync(wallet, Inr(195_000.01m), _time.GetUtcNow());
        await AssertRefusedAsync("WALLET_FULL", () => PayAsync(offer, British));
        await _wallets.PayAsync(wallet, 100_000m, "Asha's Tea", "request-1", None);
        _options.MostAddedInAMonth = 4_999.99m;
        await AssertRefusedAsync("MONTHLY_LIMIT", () => PayAsync(offer, British));
        _options.MostAddedInAMonth = 5_000m;

        Assert.Empty(_network.Asked);
        Assert.Equal(TopUpStatus.Added, (await PayAsync(offer, British)).Status);
    }

    [Fact]
    public async Task CardsCanBeTriedAFewTimesADay()
    {
        var wallet = await OpenAsync();
        _options.MostCardTriesInADay = 2;
        _network.Answer = RailResponse.Declined("DO_NOT_HONOR");
        await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);
        _time.Advance(TimeSpan.FromHours(1));
        await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);

        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        var refusal = await AssertRefusedAsync("TOO_MANY_CARD_TRIES", () => PayAsync(offer, British));
        Assert.Equal("A card can be tried 2 times in 24 hours. Try again tomorrow.", refusal.Message);
        Assert.Equal(2, _network.Asked.Count);
        Assert.Equal(TopUpStatus.NotTaken, (await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "GBP", None), British)).Status); // somebody else can

        _time.Advance(TimeSpan.FromHours(23)); // the first is a day ago now
        Assert.Equal(TopUpStatus.NotTaken, (await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British)).Status);
    }

    [Fact]
    public async Task AnotherCard_EndsTheOneThatWasWaitingForACode()
    {
        var wallet = await OpenAsync();
        var waiting = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);
        var offer = await _topUps.OfferAsync(wallet, 6_000m, "GBP", None);
        Assert.Equal(waiting, await _topUps.GetAsync(wallet, waiting.TopUpId, None)); // looking at another offer does not end it

        await AssertRefusedAsync("CARD_COUNTRY_NOT_ACCEPTED", () => PayAsync(offer, Indian));
        _options.MostCardTriesInADay = 1;
        await AssertRefusedAsync("TOO_MANY_CARD_TRIES", () => PayAsync(offer, British));
        Assert.Equal(waiting, await _topUps.GetAsync(wallet, waiting.TopUpId, None)); // nor does a card that is refused
        _options.MostCardTriesInADay = 10;

        Assert.Equal(TopUpStatus.Added, (await PayAsync(offer, British)).Status);
        var ended = await _topUps.AnswerAsync(wallet, waiting.TopUpId, SandboxTestInstruments.Otp, None);
        Assert.Equal((TopUpStatus.NotTaken, "SUPERSEDED"), (ended.Status, ended.Reason));
        Assert.Equal(Inr(6_000m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task AWalletThatIsFrozenWhileTheBankIsAsked_IsNotCharged()
    {
        var wallet = await OpenAsync();
        _network.WhileAsked = () => ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));

        var ended = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);

        Assert.Equal((TopUpStatus.NotTaken, "WALLET_FROZEN"), (ended.Status, ended.Reason));
        Assert.DoesNotContain(_network.Asked, call => call.StartsWith("capture", StringComparison.Ordinal));
        Assert.Empty(await _ledger.ListAsync(null, None));
    }

    [Fact]
    public async Task AWalletThatIsFrozenOnceTheMoneyWasTaken_SendsAllOfItBack()
    {
        var wallet = await OpenAsync();
        _network.WhileCapturing = () => ChangeAsync(wallet, holder => holder.FreezeByStaff("asha", "Reported stolen", _time.GetUtcNow()));
        _network.Clock = _time.GetUtcNow().AddSeconds(-3);

        var returned = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);

        Assert.Equal((TopUpStatus.Returned, "WALLET_FROZEN", null), (returned.Status, returned.Reason, returned.MovementId));
        Assert.Equal($"refund card_{returned.TopUpId:N} 48.04 GBP top-up-{returned.TopUpId:N}", _network.Asked[^1]);
        var entries = await _ledger.ListAsync(null, None);
        Assert.Equal(["WALLET_CARD_CHARGED", "WALLET_CARD_RETURNED"], entries.Select(entry => entry.Kind));
        Assert.All(entries, entry => Assert.Equal((_time.GetUtcNow(), _network.Clock), (entry.PostedAt, entry.External!.OccurredAt))); // the network has its own clock
        Assert.Empty(await BooksAsync());
        Assert.Equal(Inr(0), await BalanceAsync(wallet));

        await ChangeAsync(wallet, holder => holder.LiftFreezeByStaff("asha", "Found again", _time.GetUtcNow()));
        Assert.Equal(Inr(0), (await _topUps.GetRulesAsync(wallet, None)).AddedThisMonth); // it never was in the wallet
    }

    [Fact]
    public async Task MoneyForWhichTheWalletHasNoRoomAnyMore_GoesBackToo()
    {
        var wallet = await OpenAsync();
        _network.WhileCapturing = () => _money.GiveAsync(wallet, Inr(195_000.01m), _time.GetUtcNow());

        var returned = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);

        Assert.Equal((TopUpStatus.Returned, "WALLET_FULL"), (returned.Status, returned.Reason));
        Assert.Equal(Inr(195_000.01m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task AFreezeThatComesBetweenLookingAndSaving_SendsItBack_AndAPaymentThenIsNoReasonTo()
    {
        var frozen = await OpenAsync();
        _store.BeforeAdding = () => ChangeAsync(frozen, holder => holder.Freeze(_time.GetUtcNow()));
        var returned = await PayAsync(await _topUps.OfferAsync(frozen, 5_000m, "GBP", None), British);
        Assert.Equal((TopUpStatus.Returned, "WALLET_FROZEN"), (returned.Status, returned.Reason));

        var busy = await OpenAsync();
        await _money.GiveAsync(busy, Inr(100m), _time.GetUtcNow());
        _store.BeforeAdding = () => _wallets.PayAsync(busy, 40m, "Asha's Tea", "request-1", None);
        Assert.Equal(TopUpStatus.Added, (await PayAsync(await _topUps.OfferAsync(busy, 5_000m, "GBP", None), British)).Status);
        Assert.Equal(Inr(5_060m), await BalanceAsync(busy));
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);
    }

    [Fact]
    public async Task ANetworkThatGivesNoAnswer_TookNothing()
    {
        var wallet = await OpenAsync();

        _network.WhileAsked = () => throw new HttpRequestException("unreachable");
        var unreachable = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);
        Assert.Equal((TopUpStatus.NotTaken, "RAIL_UNAVAILABLE"), (unreachable.Status, unreachable.Reason));
        var told = Assert.Single(_logs.Lines);
        Assert.StartsWith($"Warning: The card network gave no answer for top-up {unreachable.TopUpId}. It ends, and nothing is taken.", told, StringComparison.Ordinal);
        Assert.Contains("unreachable", told, StringComparison.Ordinal); // and why

        _network.WhileAsked = null;
        var asked = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);
        _network.WhileAsked = () => throw new TaskCanceledException("timed out"); // what a client that ran out of time throws
        var silent = await _topUps.AnswerAsync(wallet, asked.TopUpId, SandboxTestInstruments.Otp, None);
        Assert.Equal((TopUpStatus.NotTaken, "RAIL_UNAVAILABLE"), (silent.Status, silent.Reason));

        _network.WhileAsked = null;
        foreach (var nonsense in new[]
                 {
                     new RailResponse(RailOutcome.Approved), // without saying for which payment
                     new RailResponse(RailOutcome.ChallengeRequired, "card_1", Challenge: ChallengeKind.UpiApproval),
                     new RailResponse(RailOutcome.AuthenticationRejected),
                     new RailResponse(RailOutcome.Failed),
                 })
        {
            _network.Answer = nonsense;
            var ended = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);
            Assert.Equal((TopUpStatus.NotTaken, "RAIL_UNAVAILABLE"), (ended.Status, ended.Reason));
        }

        _network.Answer = new RailResponse(RailOutcome.Declined);
        Assert.Equal("DO_NOT_HONOR", (await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British)).Reason);

        _network.Answer = null;
        asked = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);
        _network.AnswerToCode = RailResponse.Approved("card_of_somebody_else");
        var mistaken = await _topUps.AnswerAsync(wallet, asked.TopUpId, SandboxTestInstruments.Otp, None);
        Assert.Equal((TopUpStatus.NotTaken, "RAIL_UNAVAILABLE"), (mistaken.Status, mistaken.Reason));

        asked = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);
        _network.AnswerToCode = new RailResponse(RailOutcome.ChallengeRequired, asked.Card!.RailReference, Challenge: ChallengeKind.Otp); // it asks once
        mistaken = await _topUps.AnswerAsync(wallet, asked.TopUpId, SandboxTestInstruments.Otp, None);
        Assert.Equal((TopUpStatus.NotTaken, "RAIL_UNAVAILABLE"), (mistaken.Status, mistaken.Reason));
        Assert.Empty(await _ledger.ListAsync(null, None));
    }

    [Fact]
    public async Task ARequestThatIsGivenUp_IsNotTakenForAnAnswer()
    {
        var wallet = await OpenAsync();
        using var gone = new CancellationTokenSource();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        _network.WhileAsked = () => GiveUpAsync(gone);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _topUps.PayAsync(wallet, offer.TopUpId, Typed(British), gone.Token));

        Assert.Equal(TopUpStatus.Started, (await _topUps.GetAsync(wallet, offer.TopUpId, None)).Status); // nobody knows what the bank said
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(new TopUpSweep(Ended: 1, 0, 0, 0), await _topUps.SweepAsync(None));
        var ended = await _topUps.GetAsync(wallet, offer.TopUpId, None);
        Assert.Equal((TopUpStatus.NotTaken, "TIMED_OUT"), (ended.Status, ended.Reason));
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task ARequestThatIsGivenUp_IsNotTakenForAFailure()
    {
        var wallet = await OpenAsync();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        using var gone = new CancellationTokenSource();
        using var stopped = new CancellationTokenSource();

        _network.WhileCapturing = () => GiveUpAsync(gone);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _topUps.PayAsync(wallet, offer.TopUpId, Typed(British), gone.Token));
        Assert.Equal(TopUpStatus.Approved, (await _topUps.GetAsync(wallet, offer.TopUpId, None)).Status); // the sweep does the rest

        _time.Advance(TimeSpan.FromMinutes(2));
        _network.WhileCapturing = () => GiveUpAsync(stopped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _topUps.SweepAsync(stopped.Token)); // the gateway is being stopped

        Assert.Empty(_logs.Lines);
        Assert.Equal(new TopUpSweep(0, Added: 1, 0, 0), await _topUps.SweepAsync(None));
    }

    [Fact]
    public async Task MoneyThatCannotBeTakenYet_IsUnderWay_AndTheSweepFinishesIt()
    {
        var wallet = await OpenAsync();
        _network.FailCaptures = true;

        var approved = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);
        Assert.Equal((TopUpStatus.Approved, true), (approved.Status, approved.IsUnderWay));
        var told = $"Warning: Top-up {approved.TopUpId} is not finished yet (the card network or the database failed). It is tried again.";
        Assert.StartsWith(told, Assert.Single(_logs.Lines), StringComparison.Ordinal);
        Assert.Equal(Inr(5_000m), (await _topUps.GetRulesAsync(wallet, None)).AddedThisMonth); // it counts already

        var another = await _topUps.OfferAsync(wallet, 6_000m, "GBP", None);
        await AssertRefusedAsync("TOP_UP_IN_PROGRESS", () => PayAsync(another, British));

        _time.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(new TopUpSweep(0, 0, 0, 0), await _topUps.SweepAsync(None)); // whoever is on it now may still do it
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new TopUpSweep(0, 0, 0, Failed: 1), await _topUps.SweepAsync(None));
        Assert.Equal(3, _logs.Lines.Count(line => line.StartsWith(told, StringComparison.Ordinal) && line.Contains("unreachable", StringComparison.Ordinal))); // the other card tried too
        _network.FailCaptures = false;
        var sweep = await _topUps.SweepAsync(None);
        Assert.Equal((new TopUpSweep(0, Added: 1, 0, 0), 1), (sweep, sweep.Total));

        Assert.Equal(TopUpStatus.Added, (await _topUps.GetAsync(wallet, approved.TopUpId, None)).Status);
        Assert.Equal(TopUpStatus.Added, (await PayAsync(another, British)).Status);
        Assert.Equal(Inr(11_000m), await BalanceAsync(wallet));
        Assert.Equal(new TopUpSweep(0, 0, 0, 0), await _topUps.SweepAsync(None));
    }

    [Fact]
    public async Task AnotherCard_FinishesTheOneBefore_WhenItsMoneyIsOnTheWay()
    {
        var wallet = await OpenAsync();
        _network.FailCaptures = true;
        var approved = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);
        _network.FailCaptures = false;

        var added = await PayAsync(await _topUps.OfferAsync(wallet, 6_000m, "GBP", None), British);

        Assert.Equal(TopUpStatus.Added, added.Status);
        Assert.Equal(TopUpStatus.Added, (await _topUps.GetAsync(wallet, approved.TopUpId, None)).Status);
        Assert.Equal(Inr(11_000m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task AnotherCard_TakesThePlaceOfOneWhoseBankNeverAnswered()
    {
        var wallet = await OpenAsync();
        var offer = await _topUps.OfferAsync(wallet, 5_000m, "GBP", None);
        using var gone = new CancellationTokenSource();
        _network.WhileAsked = () => GiveUpAsync(gone);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _topUps.PayAsync(wallet, offer.TopUpId, Typed(British), gone.Token));
        _network.WhileAsked = null;

        await AddAsync(wallet, 6_000m);

        var ended = await _topUps.GetAsync(wallet, offer.TopUpId, None);
        Assert.Equal((TopUpStatus.NotTaken, "SUPERSEDED"), (ended.Status, ended.Reason));
        Assert.Equal(Inr(6_000m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task MoneyThatCannotGoBackYet_IsSentAgainByTheSweep_AndAnotherCardDoesNotWaitForIt()
    {
        var wallet = await OpenAsync();
        _network.WhileCapturing = () => ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));
        _network.FailRefunds = true;
        var returning = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);
        Assert.Equal((TopUpStatus.Returning, "WALLET_FROZEN"), (returning.Status, returning.Reason));

        await ChangeAsync(wallet, holder => holder.LiftFreeze(_time.GetUtcNow()));
        Assert.Equal(TopUpStatus.Added, (await PayAsync(await _topUps.OfferAsync(wallet, 6_000m, "GBP", None), British)).Status);

        _network.FailRefunds = false;
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(new TopUpSweep(0, 0, Returned: 1, 0), await _topUps.SweepAsync(None));
        Assert.Equal((TopUpStatus.Returned, "WALLET_FROZEN"), (await StatusAsync(returning), (await _topUps.GetAsync(wallet, returning.TopUpId, None)).Reason));
        Assert.Equal(Inr(6_000m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task WhoeverWalksAway_LeavesNothingOpen()
    {
        var waiting = await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "EUR", None), AsksForACode);
        _time.Advance(TimeSpan.FromMinutes(5));
        var later = await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "EUR", None), AsksForACode);
        var offer = await _topUps.OfferAsync(await OpenAsync(), 5_000m, "EUR", None);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(new TopUpSweep(Ended: 1, 0, 0, 0), await _topUps.SweepAsync(None));

        var ended = await _topUps.GetAsync(waiting.WalletId, waiting.TopUpId, None);
        Assert.Equal((TopUpStatus.NotTaken, "TIMED_OUT"), (ended.Status, ended.Reason));
        Assert.Equal((TopUpStatus.AwaitingCode, TopUpStatus.Offered), (await StatusAsync(later), await StatusAsync(offer)));

        // And a code that comes too late is not shown to the bank any more.
        _time.Advance(TimeSpan.FromMinutes(5));
        var asked = _network.Asked.Count;
        ended = await _topUps.AnswerAsync(later.WalletId, later.TopUpId, SandboxTestInstruments.Otp, None);
        Assert.Equal((TopUpStatus.NotTaken, "TIMED_OUT", asked), (ended.Status, ended.Reason, _network.Asked.Count));

        for (var number = 0; number < 3; number++)
        {
            await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "EUR", None), AsksForACode);
        }

        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(new TopUpSweep(Ended: 3, 0, 0, 0), await _topUps.SweepAsync(None));
    }

    [Fact]
    public async Task OneThatFails_DoesNotKeepTheSweepFromTheOthers()
    {
        _network.FailCaptures = true;
        var stuck = new List<TopUp>();
        for (var number = 0; number < 3; number++)
        {
            stuck.Add(await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "GBP", None), British));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        _network.FailCaptures = false;
        _network.FailCaptureOf = stuck[0].Card!.RailReference;
        _time.Advance(TimeSpan.FromMinutes(2));
        _processor.SweepBatchSize = 2;
        Assert.Equal(new TopUpSweep(0, Added: 1, 0, Failed: 1), await _topUps.SweepAsync(None)); // the oldest two
        Assert.Equal(new TopUpSweep(0, Added: 1, 0, Failed: 1), await _topUps.SweepAsync(None));
        Assert.Equal((TopUpStatus.Approved, TopUpStatus.Added, TopUpStatus.Added), (await StatusAsync(stuck[0]), await StatusAsync(stuck[1]), await StatusAsync(stuck[2])));
    }

    [Fact]
    public async Task CardsThatWereLeftHalfDone_NeverKeepTheSweepFromTheMoney()
    {
        _processor.SweepBatchSize = 1;
        var left = new List<TopUp>();
        for (var number = 0; number < 2; number++)
        {
            left.Add(await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "EUR", None), AsksForACode));
        }

        _network.FailCaptures = true;
        var stuck = await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "GBP", None), British);
        _network.FailCaptures = false;
        _time.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(new TopUpSweep(Ended: 1, Added: 1, 0, 0), await _topUps.SweepAsync(None));

        Assert.Equal(TopUpStatus.Added, await StatusAsync(stuck));
        Assert.Equal(new TopUpSweep(Ended: 1, 0, 0, 0), await _topUps.SweepAsync(None));
        Assert.Equal((TopUpStatus.NotTaken, TopUpStatus.NotTaken), (await StatusAsync(left[0]), await StatusAsync(left[1])));
    }

    [Fact]
    public async Task TheSweep_LeavesAloneWhatItsOwnerWasFirstTo()
    {
        var waiting = await PayAsync(await _topUps.OfferAsync(await OpenAsync(), 5_000m, "EUR", None), AsksForACode);
        _time.Advance(TimeSpan.FromMinutes(10).Add(TimeSpan.FromTicks(-1)));
        _store.AfterListing = () => _topUps.AnswerAsync(waiting.WalletId, waiting.TopUpId, SandboxTestInstruments.Otp, None);
        _store.ListAsIf = TimeSpan.FromTicks(1); // the sweep's clock is ahead of the one that answers

        Assert.Equal(new TopUpSweep(0, 0, 0, 0), await _topUps.SweepAsync(None));

        Assert.Equal(TopUpStatus.Added, await StatusAsync(waiting));
    }

    [Fact]
    public async Task TheMonth_IsCountedAsItIsInIndia()
    {
        _time.Advance(new DateTimeOffset(2026, 11, 30, 18, 20, 0, TimeSpan.Zero) - _time.GetUtcNow()); // ten to midnight in India, on the last day
        var wallet = await OpenAsync();
        _options.MostItMayHold = 1_000_000m;
        await AddAsync(wallet, 150_000m);
        await AssertRefusedAsync("MONTHLY_LIMIT", () => _topUps.OfferAsync(wallet, 50_000.01m, "GBP", None));
        await AddAsync(wallet, 50_000m);
        await AssertRefusedAsync("MONTHLY_LIMIT", () => _topUps.OfferAsync(wallet, 500m, "GBP", None));

        _time.Advance(TimeSpan.FromMinutes(10)); // and now it is December there
        Assert.Equal((Inr(0), Inr(200_000m)), ((await _topUps.GetRulesAsync(wallet, None)).AddedThisMonth, (await _topUps.GetRulesAsync(wallet, None)).MostNow));
        await AddAsync(wallet, 200_000m);
        Assert.Equal(Inr(400_000m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task OneThingAtATime_IsDoneWithTheCardsOfAWallet_ButAFreezeNeverWaitsForThem()
    {
        var wallet = await OpenAsync();
        var held = new List<bool>();
        _network.WhileAsked = async () =>
        {
            held.Add(_locks.IsHeld(OrderLockKeys.WalletCards(wallet)));
            await ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));
        };

        await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "GBP", None), British);

        Assert.Equal([true], held);
        Assert.False(_locks.IsHeld(OrderLockKeys.WalletCards(wallet)));
        Assert.NotEqual(OrderLockKeys.WalletCards(wallet), OrderLockKeys.WalletCards(Guid.NewGuid()));
        Assert.NotEqual(wallet, OrderLockKeys.WalletCards(wallet));
    }

    [Fact]
    public async Task OneThingAtATime_IsDoneWithTheCardsOfAWallet_FromTheOfferToTheSweep()
    {
        var wallet = await OpenAsync();
        var held = new List<bool>();
        void Look() => held.Add(_locks.IsHeld(OrderLockKeys.WalletCards(wallet)));
        Task LookAsync()
        {
            Look();
            return Task.CompletedTask;
        }

        _store.BeforeOffering = Look;
        _network.WhileAsked = LookAsync;
        _network.FailCaptures = true;
        var asked = await PayAsync(await _topUps.OfferAsync(wallet, 5_000m, "EUR", None), AsksForACode);
        Assert.Equal(TopUpStatus.Approved, (await _topUps.AnswerAsync(wallet, asked.TopUpId, SandboxTestInstruments.Otp, None)).Status);
        _network.FailCaptures = false;
        _network.WhileCapturing = LookAsync;
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(new TopUpSweep(0, Added: 1, 0, 0), await _topUps.SweepAsync(None));

        Assert.Equal([true, true, true, true], held); // the offer, the card, the code, and what the sweep takes
        Assert.False(_locks.IsHeld(OrderLockKeys.WalletCards(wallet)));
    }

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static Money In(string currency, decimal amount) => new(amount, Fixtures.Catalog.Get(AssetId.Fiat(currency)));

    private static CardInput Typed(string number) => new(number, 12, 2030, "123", "Maya Testperson");

    private static async Task<GatewayRuleException> AssertRefusedAsync(string code, Func<Task> attempt)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(attempt);
        Assert.Equal(code, refusal.Code);
        return refusal;
    }

    /// <summary>What happens when whoever asked does not wait any longer.</summary>
    private static async Task GiveUpAsync(CancellationTokenSource request)
    {
        await request.CancelAsync();
        request.Token.ThrowIfCancellationRequested();
    }

    private async Task<Guid> OpenAsync() => (await _holders.OpenApprovedAsync(_time.GetUtcNow(), Fixtures.Inr)).WalletId;

    private Task<TopUp> PayAsync(TopUp offer, string card) => _topUps.PayAsync(offer.WalletId, offer.TopUpId, Typed(card), None);

    private async Task AddAsync(Guid wallet, decimal amount) =>
        Assert.Equal(TopUpStatus.Added, (await PayAsync(await _topUps.OfferAsync(wallet, amount, "GBP", None), British)).Status);

    private async Task<TopUpStatus> StatusAsync(TopUp topUp) => (await _topUps.GetAsync(topUp.WalletId, topUp.TopUpId, None)).Status;

    private async Task<Money> BalanceAsync(Guid wallet) => Assert.Single((await _wallets.GetAsync(wallet, None)).Balances).Amount;

    /// <summary>What is on each account, without those that are empty.</summary>
    private async Task<IEnumerable<(string Account, string Currency, decimal Amount)>> BooksAsync() =>
        LedgerBalances.Compute(await _ledger.ListAsync(null, None))
            .Where(account => account.DebitMinusCredit != 0)
            .Select(account => (account.Account, account.Asset.ToString(), account.DebitMinusCredit));

    private async Task ChangeAsync(Guid wallet, Action<WalletHolder> change)
    {
        var holder = (await _holders.FindAsync(wallet, None))!;
        change(holder);
        Assert.Null(await _holders.SaveAsync(holder, None));
    }

    /// <summary>A store in which something else can happen first, at the worst moment.</summary>
    private sealed class WatchedTopUpStore(ITopUpStore store) : ITopUpStore
    {
        public Func<Task>? BeforeAdding { get; set; }

        public Action? BeforeOffering { get; set; }

        public Func<Task>? AfterListing { get; set; }

        public TimeSpan ListAsIf { get; set; }

        public async Task<TopUp> SaveAddedAsync(
            TopUp topUp, WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken)
        {
            if (BeforeAdding is { } first)
            {
                BeforeAdding = null;
                await first();
            }

            return await store.SaveAddedAsync(topUp, balance, movement, entry, cancellationToken);
        }

        public async Task<IReadOnlyList<TopUp>> ListUnansweredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
        {
            var listed = await store.ListUnansweredAsync(now + ListAsIf, limit, cancellationToken);
            if (AfterListing is { } then)
            {
                await then();
            }

            return listed;
        }

        public Task<TopUp?> FindAsync(Guid topUpId, CancellationToken cancellationToken) => store.FindAsync(topUpId, cancellationToken);

        public Task<TopUp?> FindUnderWayAsync(Guid walletId, CancellationToken cancellationToken) => store.FindUnderWayAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<TopUp>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken) =>
            store.ListUnfinishedAsync(stuckSince, limit, cancellationToken);

        public Task<IReadOnlyList<TopUp>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken) =>
            store.ListLatestAsync(walletId, limit, cancellationToken);

        public Task<TopUp> OfferAsync(TopUp offer, CancellationToken cancellationToken)
        {
            BeforeOffering?.Invoke();
            return store.OfferAsync(offer, cancellationToken);
        }

        public Task<TopUp> SaveAsync(TopUp topUp, JournalEntry? entry, CancellationToken cancellationToken) => store.SaveAsync(topUp, entry, cancellationToken);

        public Task<TopUpActivity> ReadActivityAsync(
            Guid walletId, Asset currency, DateTimeOffset triesSince, DateTimeOffset addedSince, CancellationToken cancellationToken) =>
            store.ReadActivityAsync(walletId, currency, triesSince, addedSince, cancellationToken);
    }
}
