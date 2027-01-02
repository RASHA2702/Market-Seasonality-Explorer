using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Sending back what is left: somebody sees what each card gets first, agrees to all of it, and whatever happens then, the money has left the
/// wallet once, gets to the cards once, and the books say so.
/// </summary>
public sealed class SendBackServiceTests
{
    private const string British = "4000008260000000";
    private const string American = "4000008400000001";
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
    private readonly WatchedSendBackStore _store;
    private readonly ScriptedCardNetwork _network;
    private readonly WalletService _wallets;
    private readonly TopUpService _topUps;
    private readonly SendBackService _sendBacks;

    public SendBackServiceTests()
    {
        _money = new InMemoryWalletStore(_ledger);
        var topUps = new InMemoryTopUpStore(_money, _ledger);
        _holders = new InMemoryWalletHolderStore(_money);
        _store = new WatchedSendBackStore(new InMemorySendBackStore(_money, topUps, _ledger));
        _network = new ScriptedCardNetwork(_time);
        _wallets = new WalletService(_money, _holders, Fixtures.Catalog, Options.Create(_options), _time);
        var (rails, prices) = (new PaymentRailSet([_network]), new SandboxPriceFeed(_time));
        _topUps = new TopUpService(
            _wallets, topUps, prices, rails, _locks, Fixtures.Catalog, Options.Create(_options), Options.Create(_pricing), Options.Create(_processor), _time, NullLogger<TopUpService>.Instance);
        _sendBacks = new SendBackService(
            _wallets, _store, prices, rails, _locks, Options.Create(_options), Options.Create(_pricing), Options.Create(_processor), _time, new CapturingLogger<SendBackService>(_logs));
    }

    [Fact]
    public async Task WhatIsLeft_IsShownFirst_AndGoesToTheCardOnceTheyAgree()
    {
        var wallet = await OpenAsync();
        var topUp = await AddAsync(wallet, 5_000m, "GBP", British);
        await _wallets.PayAsync(wallet, 1_000m, "Asha's Tea", "request-1", None);
        _network.Asked.Clear();

        var offer = await _sendBacks.OfferAsync(wallet, None);

        var part = Assert.Single(offer.Parts);
        Assert.Equal((offer.OfferId, wallet, topUp.TopUpId, topUp.Card!.Instrument, topUp.Card.RailReference, 1), (part.OfferId, part.WalletId, part.TopUpId, part.Card, part.RailReference, part.Version));
        Assert.Equal(new SendBackCost(Inr(4_000m), 107.62711864m, 108.7034m, In("GBP", 36.79m)), part.Cost);
        Assert.Equal((SendBackStatus.Offered, Inr(4_000m), Inr(0), _time.GetUtcNow().AddMinutes(10)), (offer.Status, offer.Total, offer.Stays, part.HeldUntil));
        Assert.Equal(Inr(4_000m), await BalanceAsync(wallet));
        Assert.Empty(_network.Asked);
        AssertSame(offer with { Stays = null }, await _sendBacks.GetAsync(wallet, offer.OfferId, None));

        _time.Advance(TimeSpan.FromMinutes(1));
        _network.Clock = _time.GetUtcNow().AddSeconds(-3);
        var sent = await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None);

        Assert.Equal((SendBackStatus.Returned, Inr(4_000m), null), (sent.Status, sent.Total, sent.Stays));
        AssertSame(sent, await _sendBacks.GetAsync(wallet, offer.OfferId, None));
        Assert.Equal([$"refund {part.RailReference} 36.79 GBP {part.RefundKey}"], _network.Asked);
        Assert.Equal(Inr(0), await BalanceAsync(wallet));
        var movement = (await _wallets.ListMovementsAsync(wallet, null, null, None)).Movements[0];
        Assert.Equal(
            (sent.Parts[0].MovementId, 3, WalletMovementKind.SentBack, Inr(4_000m), "Visa ····0000", _time.GetUtcNow()),
            (movement.MovementId, movement.Number, movement.Kind, movement.Amount, movement.Description, movement.At));
        var entries = (await _ledger.ListAsync(null, None)).TakeLast(2).ToList();
        Assert.Equal(["WALLET_SENT_BACK", "WALLET_CARD_RETURNED"], entries.Select(entry => entry.Kind));
        Assert.Equal((_time.GetUtcNow(), _network.Clock), (entries[1].PostedAt, entries[1].External!.OccurredAt)); // the network has its own clock
        Assert.Equal(
            [
                ("assets:receivable_from_wallet_issuer:test-issuer", "INR", 118m), // the fee for adding the money stays with us
                ("liabilities:wallet_gst_payable", "INR", -18m),
                ("revenue:wallet_fees", "INR", -100m),
            ],
            await BooksAsync());
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);
    }

    [Fact]
    public async Task SeveralCards_GetTheirsBackTogether_TheLastOneFirst()
    {
        var wallet = await OpenAsync();
        var first = await AddAsync(wallet, 5_000m, "GBP", British);
        var second = await AddAsync(wallet, 6_000m, "USD", American);
        await _wallets.PayAsync(wallet, 2_000m, "Asha's Tea", "request-1", None);

        var offer = await _sendBacks.OfferAsync(wallet, None);
        Assert.Equal(
            [(second.TopUpId, Inr(6_000m), In("USD", 70.09m)), (first.TopUpId, Inr(3_000m), In("GBP", 27.59m))],
            offer.Parts.Select(part => (part.TopUpId, part.Cost.Amount, part.Cost.Returned)));
        Assert.Equal((Inr(9_000m), Inr(0)), (offer.Total, offer.Stays));

        // One of the two arrives, and the other has to be tried again.
        _network.FailRefundOf = second.Card!.RailReference;
        var sent = await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None);

        Assert.Equal([SendBackStatus.Returning, SendBackStatus.Returned], sent.Parts.Select(part => part.Status));
        Assert.Equal(SendBackStatus.Returning, sent.Status); // it is as far as the last of them
        AssertSame(sent, await _sendBacks.GetAsync(wallet, offer.OfferId, None));
        Assert.Equal(Inr(0), await BalanceAsync(wallet));
        Assert.Equal(
            [(5, Inr(3_000m), Inr(0)), (4, Inr(6_000m), Inr(3_000m))],
            (await _wallets.ListMovementsAsync(wallet, null, 2, None)).Movements.Select(movement => (movement.Number, movement.Amount, movement.BalanceAfter)));
        Assert.Contains(("liabilities:wallet_card_money", "USD", -70.09m), await BooksAsync());
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);

        _network.FailRefundOf = null;
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(new SendBackSweep(Returned: 1, Failed: 0), await _sendBacks.SweepAsync(None));
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.GetAsync(wallet, offer.OfferId, None)).Status);
        Assert.DoesNotContain(await BooksAsync(), account => account.Account is "liabilities:wallet_card_money" or "assets:wallet_funds:test-issuer");
    }

    [Fact]
    public async Task WhatNoCardCanTake_StaysInTheWallet()
    {
        var wallet = await OpenAsync();
        await AssertRefusedAsync("NOTHING_TO_SEND_BACK", () => _sendBacks.OfferAsync(wallet, None));
        await _money.GiveAsync(wallet, Inr(300m), _time.GetUtcNow()); // as the gateway did before cards came
        await AssertRefusedAsync("NOTHING_TO_SEND_BACK", () => _sendBacks.OfferAsync(wallet, None));
        await AddAsync(wallet, 5_000m, "GBP", British);

        var offer = await _sendBacks.OfferAsync(wallet, None);
        Assert.Equal((Inr(5_000m), Inr(300m)), (offer.Total, offer.Stays));
        await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None);

        Assert.Equal(Inr(300m), await BalanceAsync(wallet));
        var refusal = await AssertRefusedAsync("NOTHING_TO_SEND_BACK", () => _sendBacks.OfferAsync(wallet, None)); // the card has had it all
        Assert.Equal("There is nothing in the wallet that can go back to a card.", refusal.Message);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _sendBacks.OfferAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task ACard_GetsWhatItHasNotHadBackYet()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        await _wallets.PayAsync(wallet, 4_000m, "Asha's Tea", "request-1", None);
        await _sendBacks.ConfirmAsync(wallet, (await _sendBacks.OfferAsync(wallet, None)).OfferId, None); // 1,000 of its 5,000
        await AssertRefusedAsync("NOTHING_TO_SEND_BACK", () => _sendBacks.OfferAsync(wallet, None)); // the wallet is empty now
        await _money.GiveAsync(wallet, Inr(10_000m), _time.GetUtcNow());

        var offer = await _sendBacks.OfferAsync(wallet, None);

        Assert.Equal((Inr(4_000m), Inr(6_000m), In("GBP", 36.79m)), (offer.Total, offer.Stays, offer.Parts[0].Cost.Returned));
        await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None);
        await AssertRefusedAsync("NOTHING_TO_SEND_BACK", () => _sendBacks.OfferAsync(wallet, None));
    }

    [Fact]
    public async Task AnotherOffer_TakesThePlaceOfTheOneBefore_AndIsItsOwnersOnly()
    {
        var (wallet, another) = (await OpenAsync(), await OpenAsync());
        await AddAsync(wallet, 5_000m, "GBP", British);
        await AddAsync(another, 5_000m, "GBP", British);
        var others = await _sendBacks.OfferAsync(another, None);
        var first = await _sendBacks.OfferAsync(wallet, None);

        var second = await _sendBacks.OfferAsync(wallet, None);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _sendBacks.GetAsync(wallet, first.OfferId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _sendBacks.ConfirmAsync(wallet, first.OfferId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _sendBacks.GetAsync(wallet, others.OfferId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _sendBacks.ConfirmAsync(wallet, others.OfferId, None));
        AssertSame(others with { Stays = null }, await _sendBacks.GetAsync(another, others.OfferId, None));
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.ConfirmAsync(wallet, second.OfferId, None)).Status);
        Assert.Equal(Inr(5_000m), await BalanceAsync(another));
    }

    [Fact]
    public async Task AnOffer_IsAgreedToOnce_AndInTime()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        var late = await _sendBacks.OfferAsync(wallet, None);
        _time.Advance(TimeSpan.FromMinutes(10));
        await AssertRefusedAsync("OFFER_OVER", () => _sendBacks.ConfirmAsync(wallet, late.OfferId, None));
        Assert.Equal((Inr(5_000m), SendBackStatus.Offered), (await BalanceAsync(wallet), (await _sendBacks.GetAsync(wallet, late.OfferId, None)).Status));

        var offer = await _sendBacks.OfferAsync(wallet, None);
        _network.FailRefunds = true;
        var sent = await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None);
        _network.FailRefunds = false;
        AssertSame(sent, await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None)); // sent again because no answer came: it says how far it is
        Assert.Equal(SendBackStatus.Returning, sent.Status);
        Assert.DoesNotContain(_network.Asked, call => call.StartsWith("refund", StringComparison.Ordinal));
        _time.Advance(TimeSpan.FromMinutes(20));
        await _sendBacks.SweepAsync(None);
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None)).Status); // also long after it was held
        Assert.Single(_network.Asked, call => call.StartsWith("refund", StringComparison.Ordinal));
        Assert.Equal((Inr(0), 2), (await BalanceAsync(wallet), (await _wallets.ListMovementsAsync(wallet, null, null, None)).Movements.Count));
    }

    [Fact]
    public async Task MoneyThatWasSpentMeanwhile_CannotGoBackAsWell()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 3_000m, "GBP", British);
        await AddAsync(wallet, 2_000m, "GBP", British);
        var offer = await _sendBacks.OfferAsync(wallet, None);
        await _wallets.PayAsync(wallet, 100m, "Asha's Tea", "request-1", None);

        var refusal = await AssertRefusedAsync("NOT_ENOUGH_MONEY", () => _sendBacks.ConfirmAsync(wallet, offer.OfferId, None));

        Assert.Equal("The wallet has 4900.00 INR in it, which is less than 5000.00 INR.", refusal.Message);
        Assert.Equal((Inr(4_900m), SendBackStatus.Offered), (await BalanceAsync(wallet), (await _sendBacks.GetAsync(wallet, offer.OfferId, None)).Status));
        offer = await _sendBacks.OfferAsync(wallet, None);
        Assert.Equal([Inr(2_000m), Inr(2_900m)], offer.Parts.Select(part => part.Cost.Amount));
        await _money.GiveAsync(wallet, Inr(50m), _time.GetUtcNow()); // more in it is no reason to refuse
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None)).Status);
        Assert.Equal(Inr(50m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task OnceTheVisaIsOver_MoneyStillGoesBack_ButNotOutOfAFrozenWallet_NorAfterTheApprovalWasTakenBack()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        await AddAsync(wallet, 1_000m, "GBP", British);
        _time.Advance(TimeSpan.FromDays(31));
        await AssertRefusedAsync("VISA_OVER", () => _wallets.PayAsync(wallet, 1m, "Asha's Tea", "request-1", None));

        await ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));
        await AssertRefusedAsync("WALLET_FROZEN", () => _sendBacks.OfferAsync(wallet, None));
        await ChangeAsync(wallet, holder => holder.LiftFreeze(_time.GetUtcNow()));
        var offer = await _sendBacks.OfferAsync(wallet, None);
        await ChangeAsync(wallet, holder => holder.FreezeByStaff("asha", "Reported stolen", _time.GetUtcNow()));
        await AssertRefusedAsync("WALLET_FROZEN", () => _sendBacks.ConfirmAsync(wallet, offer.OfferId, None));
        await ChangeAsync(wallet, holder => holder.LiftFreezeByStaff("asha", "Found again", _time.GetUtcNow()));
        await ChangeAsync(wallet, holder => holder.RevokeApproval(holder.LatestPapers!.CheckId, "asha", "Not theirs", _time.GetUtcNow()));
        await AssertRefusedAsync("PAPERS_NOT_APPROVED", () => _sendBacks.ConfirmAsync(wallet, offer.OfferId, None));
        await AssertRefusedAsync("PAPERS_NOT_APPROVED", () => _sendBacks.OfferAsync(wallet, None));
        Assert.Equal(Inr(6_000m), await BalanceAsync(wallet));

        var visitor = await OpenAsync();
        await AddAsync(visitor, 5_000m, "GBP", British);
        _time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.ConfirmAsync(visitor, (await _sendBacks.OfferAsync(visitor, None)).OfferId, None)).Status);
        Assert.Equal(Inr(0), await BalanceAsync(visitor));
    }

    [Fact]
    public async Task WhatHappensAtTheSameMoment_IsLookedAtAgain()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        await _money.GiveAsync(wallet, Inr(100m), _time.GetUtcNow());
        var offer = await _sendBacks.OfferAsync(wallet, None);

        _store.BeforeTakingOut = () => ChangeAsync(wallet, holder => holder.Freeze(_time.GetUtcNow()));
        await AssertRefusedAsync("WALLET_FROZEN", () => _sendBacks.ConfirmAsync(wallet, offer.OfferId, None));
        await ChangeAsync(wallet, holder => holder.LiftFreeze(_time.GetUtcNow()));
        Assert.Equal(Inr(5_100m), await BalanceAsync(wallet));

        _store.BeforeTakingOut = () => _wallets.PayAsync(wallet, 40m, "Asha's Tea", "request-2", None);
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None)).Status);
        Assert.Equal(Inr(60m), await BalanceAsync(wallet));
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);
    }

    [Fact]
    public async Task AWalletThatIsNeverStill_IsSaidToBeBusy()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        var offer = await _sendBacks.OfferAsync(wallet, None);
        _store.IsAlwaysTooLate = true;

        await AssertRefusedAsync("WALLET_BUSY", () => _sendBacks.ConfirmAsync(wallet, offer.OfferId, None));

        Assert.Equal((20, Inr(5_000m)), (_store.TimesTakenOut, await BalanceAsync(wallet)));
        _store.IsAlwaysTooLate = false;
        Assert.Equal(SendBackStatus.Returned, (await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None)).Status);
    }

    [Fact]
    public async Task WhatDoesNotArrive_IsSentAgainByTheSweep_UntilItDoes()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        _network.FailRefunds = true;
        var offer = await _sendBacks.OfferAsync(wallet, None);
        Assert.Equal(SendBackStatus.Returning, (await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None)).Status);
        Assert.Equal(Inr(0), await BalanceAsync(wallet)); // nobody can spend it meanwhile
        var told = $"Warning: Money that was sent back ({offer.Parts[0].SendBackId}) is not on the card yet (the card network or the database failed). It is tried again.";
        Assert.StartsWith(told, Assert.Single(_logs.Lines), StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(new SendBackSweep(0, 0), await _sendBacks.SweepAsync(None)); // whoever is on it now may still do it
        _time.Advance(TimeSpan.FromSeconds(1));
        var sweep = await _sendBacks.SweepAsync(None);
        Assert.Equal((new SendBackSweep(0, Failed: 1), 1), (sweep, sweep.Total));
        Assert.Equal(2, _logs.Lines.Count(line => line.StartsWith(told, StringComparison.Ordinal) && line.Contains("unreachable", StringComparison.Ordinal)));
        _network.FailRefunds = false;
        Assert.Equal(new SendBackSweep(Returned: 1, 0), await _sendBacks.SweepAsync(None));

        var part = Assert.Single((await _sendBacks.GetAsync(wallet, offer.OfferId, None)).Parts);
        Assert.Equal((SendBackStatus.Returned, _time.GetUtcNow()), (part.Status, part.Since));
        Assert.Equal($"refund {part.RailReference} 45.99 GBP {part.RefundKey}", _network.Asked[^1]);
        Assert.Equal(new SendBackSweep(0, 0), await _sendBacks.SweepAsync(None));
        Assert.DoesNotContain(await BooksAsync(), account => account.Account == "liabilities:wallet_card_money");
    }

    [Fact]
    public async Task OneThatFails_DoesNotKeepTheSweepFromTheOthers_NorDoesOneThatIsDone()
    {
        _network.FailRefunds = true;
        var stuck = new List<SendBack>();
        for (var number = 0; number < 3; number++)
        {
            var wallet = await OpenAsync();
            await AddAsync(wallet, 5_000m, "GBP", British);
            stuck.AddRange((await _sendBacks.ConfirmAsync(wallet, (await _sendBacks.OfferAsync(wallet, None)).OfferId, None)).Parts);
        }

        _network.FailRefunds = false;
        _network.FailRefundOf = stuck[0].RailReference;
        _time.Advance(TimeSpan.FromMinutes(2));
        _processor.SweepBatchSize = 2;
        Assert.Equal(new SendBackSweep(Returned: 1, Failed: 1), await _sendBacks.SweepAsync(None)); // the oldest two

        // Between reading the list and getting to it, another copy of the gateway was first.
        _network.FailRefundOf = null;
        var asked = _network.Asked.Count;
        _store.AfterListing = async () =>
        {
            _store.AfterListing = null;
            Assert.Equal(new SendBackSweep(Returned: 2, 0), await _sendBacks.SweepAsync(None));
        };
        Assert.Equal(new SendBackSweep(0, 0), await _sendBacks.SweepAsync(None));
        Assert.Equal(asked + 2, _network.Asked.Count);
        Assert.Empty(await _store.ListUnfinishedAsync(_time.GetUtcNow(), 10, None));
    }

    [Fact]
    public async Task ARequestThatIsGivenUp_IsNotTakenForAFailure()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        var offer = await _sendBacks.OfferAsync(wallet, None);
        using var gone = new CancellationTokenSource();
        _network.WhileRefunding = () =>
        {
            gone.Cancel();
            gone.Token.ThrowIfCancellationRequested();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sendBacks.ConfirmAsync(wallet, offer.OfferId, gone.Token));
        Assert.Equal(SendBackStatus.Returning, (await _sendBacks.GetAsync(wallet, offer.OfferId, None)).Status); // the sweep does the rest
        _time.Advance(TimeSpan.FromMinutes(2));
        using var stopped = new CancellationTokenSource();
        _network.WhileRefunding = () =>
        {
            stopped.Cancel();
            stopped.Token.ThrowIfCancellationRequested();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sendBacks.SweepAsync(stopped.Token));
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task TheSettings_SayTheRate_AndForHowLongItHolds()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "USD", American);
        (_options.ExchangeMarginBasisPoints, _options.OfferMinutes) = (0, 2);

        var part = Assert.Single((await _sendBacks.OfferAsync(wallet, None)).Parts);
        Assert.Equal((84.7458m, In("USD", 58.99m), _time.GetUtcNow().AddMinutes(2)), (part.Cost.Rate, part.Cost.Returned, part.HeldUntil));

        _options.CardCurrencies = "GBP"; // what a card paid goes back in its own currency, whatever is accepted by now
        Assert.Equal(In("USD", 58.99m), Assert.Single((await _sendBacks.OfferAsync(wallet, None)).Parts).Cost.Returned);
        _pricing.MaximumPriceAgeSeconds = 0; // the sandbox's prices are a second old
        await AssertRefusedAsync("PRICE_STALE", () => _sendBacks.OfferAsync(wallet, None));
    }

    [Fact]
    public async Task MoneyThatWentBack_MakesNoNewRoomInTheMonth()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 60_000m, "GBP", British);

        await _sendBacks.ConfirmAsync(wallet, (await _sendBacks.OfferAsync(wallet, None)).OfferId, None);

        var rules = await _topUps.GetRulesAsync(wallet, None);
        Assert.Equal((Inr(60_000m), Inr(140_000m)), (rules.AddedThisMonth, rules.MostNow));
    }

    [Fact]
    public async Task OneThingAtATime_IsDoneWithTheCardsOfAWallet()
    {
        var wallet = await OpenAsync();
        await AddAsync(wallet, 5_000m, "GBP", British);
        var held = new List<bool>();
        void Look() => held.Add(_locks.IsHeld(OrderLockKeys.WalletCards(wallet)));
        _store.BeforeOffering = Look;
        _network.WhileRefunding = Look;

        var offer = await _sendBacks.OfferAsync(wallet, None);
        await _sendBacks.ConfirmAsync(wallet, offer.OfferId, None);
        await AddAsync(wallet, 5_000m, "GBP", British);
        _network.FailRefunds = true;
        await _sendBacks.ConfirmAsync(wallet, (await _sendBacks.OfferAsync(wallet, None)).OfferId, None);
        _network.FailRefunds = false;
        _time.Advance(TimeSpan.FromMinutes(2));
        await _sendBacks.SweepAsync(None);

        Assert.Equal([true, true, true, true], held); // an offer, a refund, an offer, and the sweep's refund
        Assert.False(_locks.IsHeld(OrderLockKeys.WalletCards(wallet)));
    }

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static Money In(string currency, decimal amount) => new(amount, Fixtures.Catalog.Get(AssetId.Fiat(currency)));

    /// <summary>Two answers are the same when their parts are.</summary>
    private static void AssertSame(SendBackOffer expected, SendBackOffer actual) =>
        Assert.Equal((string.Join('\n', expected.Parts), expected.Stays), (string.Join('\n', actual.Parts), actual.Stays));

    private static async Task<GatewayRuleException> AssertRefusedAsync(string code, Func<Task> attempt)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(attempt);
        Assert.Equal(code, refusal.Code);
        return refusal;
    }

    private async Task<Guid> OpenAsync() => (await _holders.OpenApprovedAsync(_time.GetUtcNow(), Fixtures.Inr)).WalletId;

    /// <summary>Adds money with a card. A second later than whatever was done before.</summary>
    private async Task<TopUp> AddAsync(Guid wallet, decimal amount, string currency, string card)
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        var offer = await _topUps.OfferAsync(wallet, amount, currency, None);
        var added = await _topUps.PayAsync(wallet, offer.TopUpId, new CardInput(card, 12, 2030, "123", "Maya Testperson"), None);
        Assert.Equal(TopUpStatus.Added, added.Status);
        return added;
    }

    private async Task<Money> BalanceAsync(Guid wallet) => Assert.Single((await _wallets.GetAsync(wallet, None)).Balances).Amount;

    /// <summary>What is on each account, without those that are empty.</summary>
    private async Task<IReadOnlyList<(string Account, string Currency, decimal Amount)>> BooksAsync() =>
        [.. LedgerBalances.Compute(await _ledger.ListAsync(null, None))
            .Where(account => account.DebitMinusCredit != 0)
            .Select(account => (account.Account, account.Asset.ToString(), account.DebitMinusCredit))];

    private async Task ChangeAsync(Guid wallet, Action<WalletHolder> change)
    {
        var holder = (await _holders.FindAsync(wallet, None))!;
        change(holder);
        Assert.Null(await _holders.SaveAsync(holder, None));
    }

    /// <summary>A store in which something else can happen first, at the worst moment.</summary>
    private sealed class WatchedSendBackStore(ISendBackStore store) : ISendBackStore
    {
        public Action? BeforeOffering { get; set; }

        /// <summary>What happens, once, before the money is taken out of the wallet.</summary>
        public Func<Task>? BeforeTakingOut { get; set; }

        public Func<Task>? AfterListing { get; set; }

        public bool IsAlwaysTooLate { get; set; }

        public int TimesTakenOut { get; private set; }

        public Task<IReadOnlyList<SendBack>> OfferAsync(IReadOnlyList<SendBack> parts, CancellationToken cancellationToken)
        {
            BeforeOffering?.Invoke();
            return store.OfferAsync(parts, cancellationToken);
        }

        public async Task<IReadOnlyList<SendBack>> SaveTakenOutAsync(
            WalletBalance balance, IReadOnlyList<MoneyTakenOut> parts, CancellationToken cancellationToken)
        {
            TimesTakenOut++;
            if (IsAlwaysTooLate)
            {
                throw new WalletConcurrencyException();
            }

            if (BeforeTakingOut is { } first)
            {
                BeforeTakingOut = null;
                await first();
            }

            return await store.SaveTakenOutAsync(balance, parts, cancellationToken);
        }

        public async Task<IReadOnlyList<SendBack>> ListUnfinishedAsync(DateTimeOffset stuckSince, int limit, CancellationToken cancellationToken)
        {
            var listed = await store.ListUnfinishedAsync(stuckSince, limit, cancellationToken);
            if (AfterListing is { } then)
            {
                await then();
            }

            return listed;
        }

        public Task<IReadOnlyList<CardCharge>> ListChargesAsync(Guid walletId, CancellationToken cancellationToken) => store.ListChargesAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<SendBack>> ListAsync(Guid offerId, CancellationToken cancellationToken) => store.ListAsync(offerId, cancellationToken);

        public Task<SendBack?> FindAsync(Guid sendBackId, CancellationToken cancellationToken) => store.FindAsync(sendBackId, cancellationToken);

        public Task<IReadOnlyList<SendBack>> ListLatestAsync(Guid walletId, int limit, CancellationToken cancellationToken) =>
            store.ListLatestAsync(walletId, limit, cancellationToken);

        public Task<SendBack> SaveReturnedAsync(SendBack sendBack, JournalEntry entry, CancellationToken cancellationToken) =>
            store.SaveReturnedAsync(sendBack, entry, cancellationToken);
    }
}
