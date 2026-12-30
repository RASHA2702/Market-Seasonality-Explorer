using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The money people add with cards: what every store of it promises, kept in memory and in a real PostgreSQL alike, and then what only shows
/// when several copies of the gateway are asked at the same moment.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class TopUpStoreTests(PostgresFixture fixture)
{
    private const string Memory = "memory";
    private const string Postgres = "PostgreSQL";
    private const string Issuer = "test-issuer";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly AssetCatalog Catalog = SandboxAssets.CreateCatalog();
    private static readonly Asset Rupee = Catalog.Get(AssetId.Fiat("INR"));
    private static readonly Asset Dollar = Catalog.Get(AssetId.Fiat("USD"));
    private static readonly Asset Yen = Catalog.Get(AssetId.Fiat("JPY"));
    private static readonly string PasswordHash = PasswordHashing.Hash("monsoon in the western ghats");

    // As fine as the database keeps a time.
    private static readonly DateTimeOffset At = new(2062, 3, 1, 9, 30, 0, 123, 456, TimeSpan.Zero);
    private static readonly PaymentInstrument Visa = new(PaymentMethod.Card, "Visa ····0000", "Visa", "0000", "GB");

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task AnOffer_IsKeptToTheLastDetail_UntilTheNextOneTakesItsPlace(string kind)
    {
        await using var stores = Of(kind);
        var (maya, noah) = (await OpenAsync(stores), await OpenAsync(stores));
        var others = await stores.TopUps.OfferAsync(NewOffer(noah), None);
        var offer = TopUp.Offer(maya, Cost(Yen, 0.55432109m, 0.5487m), At.ToOffset(TimeSpan.FromHours(5.5)), TimeSpan.FromMinutes(10));

        var kept = await stores.TopUps.OfferAsync(offer, None);

        Assert.Equal(offer with { Version = 1 }, kept);
        Assert.Equal(kept, await stores.TopUps.FindAsync(offer.TopUpId, None));
        Assert.Null(await stores.TopUps.FindUnderWayAsync(maya, None));
        Assert.Null(await stores.TopUps.FindAsync(Guid.NewGuid(), None));

        var next = await stores.TopUps.OfferAsync(NewOffer(maya), None);
        Assert.Null(await stores.TopUps.FindAsync(offer.TopUpId, None));
        Assert.Equal(next, await stores.TopUps.FindAsync(next.TopUpId, None));
        Assert.Equal(others, await stores.TopUps.FindAsync(others.TopUpId, None));

        // An offer that was agreed to stays, whatever is offered after it.
        var started = await stores.TopUps.SaveAsync(next.PayWith(Visa, At.AddMinutes(1), TimeSpan.FromMinutes(10)), null, None);
        await stores.TopUps.OfferAsync(NewOffer(maya), None);
        Assert.Equal(started, await stores.TopUps.FindAsync(started.TopUpId, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task EveryStep_IsKept_AndOnlyTheWayIntoTheWalletIsUnderWay(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        var at = At.ToOffset(TimeSpan.FromHours(5.5));

        // Saves one step after another, and compares what is read back to the last detail.
        async Task<TopUp> WalkAsync(params Func<TopUp, TopUp>[] steps)
        {
            var topUp = await stores.TopUps.OfferAsync(NewOffer(maya, at), None);
            foreach (var step in steps)
            {
                at += TimeSpan.FromMicroseconds(1_000_001);
                var next = step(topUp);
                topUp = await stores.TopUps.SaveAsync(next, EntryOf(next, at), None);
                Assert.Equal(next with { Version = next.Version + 1 }, topUp);
                Assert.Equal(topUp, await stores.TopUps.FindAsync(topUp.TopUpId, None));
                Assert.Equal(topUp.IsUnderWay ? topUp : null, await stores.TopUps.FindUnderWayAsync(maya, None));
            }

            return topUp;
        }

        TopUp Pay(TopUp offer) => offer.PayWith(Visa, at, TimeSpan.FromMinutes(10));

        var returned = await WalkAsync(
            Pay,
            topUp => topUp.AskForCode($"card_{topUp.TopUpId:N}", 3, at),
            topUp => topUp.CodeWasWrong(at),
            topUp => topUp.Approve($"card_{topUp.TopUpId:N}", at),
            topUp => topUp.Take(at.AddMicroseconds(-7), at),
            topUp => topUp.SendBack("WALLET_FROZEN", at),
            topUp => topUp.GiveBack(at));
        Assert.Equal((TopUpStatus.Returned, 8, 2), (returned.Status, returned.Version, returned.Card!.TriesLeft));
        var refused = await WalkAsync(
            Pay, topUp => topUp.AskForCode($"card_{topUp.TopUpId:N}", 1, at), topUp => topUp.CodeWasWrong(at));
        Assert.Equal((TopUpStatus.NotTaken, "AUTHENTICATION_FAILED", 0), (refused.Status, refused.Reason, refused.Card!.TriesLeft));
        await WalkAsync(offer => offer.PayWith(new PaymentInstrument(PaymentMethod.Card, "Card", null, null), at, TimeSpan.FromSeconds(1)), topUp => topUp.End("TIMED_OUT", at));

        Assert.Equal(["WALLET_CARD_CHARGED", "WALLET_CARD_RETURNED"], (await stores.Ledger.ListAsync(returned.TopUpId, None)).Select(entry => entry.Kind));
        Assert.Empty(await stores.Ledger.ListAsync(refused.TopUpId, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task TheMoneyGoesIntoTheWallet_TogetherWithItsMovementAndItsEntry(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        var taken = await TakeAsync(stores, maya);
        var balance = await BalanceAsync(stores, maya);
        var movement = Move(balance, taken);
        var next = taken.PutIn(movement.MovementId, At);

        var added = await stores.TopUps.SaveAddedAsync(next, balance, movement, WalletPostings.For(balance, movement, taken), None);

        Assert.Equal(next with { Version = next.Version + 1 }, added);
        Assert.Equal(added, await stores.TopUps.FindAsync(taken.TopUpId, None));
        Assert.Null(await stores.TopUps.FindUnderWayAsync(maya, None));
        Assert.Equal(2, balance.Version); // it can be used for the next movement
        var kept = await BalanceAsync(stores, maya);
        Assert.Equal((new Money(5_000m, Rupee), 1, 2), (kept.Amount, kept.MovementCount, kept.Version));
        Assert.Equal([movement], await stores.Wallets.ListMovementsAsync(maya, Rupee.Id, null, 10, None));
        Assert.Equal("WALLET_MONEY_ADDED", Assert.Single(await stores.Ledger.ListAsync(movement.MovementId, None)).Kind);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task AStepFromAnOlderCopy_ChangesNothing(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        var offer = await stores.TopUps.OfferAsync(NewOffer(maya), None);
        var approved = await ApproveAsync(stores, offer);

        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.TopUps.SaveAsync(offer.PayWith(Visa, At, TimeSpan.FromMinutes(10)), null, None));
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.TopUps.SaveAsync(NewOffer(maya).PayWith(Visa, At, TimeSpan.FromMinutes(10)), null, None)); // never offered
        Assert.Equal(approved, await stores.TopUps.FindAsync(offer.TopUpId, None));

        // The money was taken and then put into the wallet, each by two copies of the gateway at once: once.
        var taken = approved.Take(At, At);
        var first = await stores.TopUps.SaveAsync(taken, WalletPostings.CardCharged(Issuer, taken, At), None);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.TopUps.SaveAsync(taken, WalletPostings.CardCharged(Issuer, taken, At), None));
        var (balance, another) = (await BalanceAsync(stores, maya), await BalanceAsync(stores, maya));
        var movement = Move(balance, first);
        await stores.TopUps.SaveAddedAsync(first.PutIn(movement.MovementId, At), balance, movement, WalletPostings.For(balance, movement, first), None);
        movement = Move(another, first);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() =>
            stores.TopUps.SaveAddedAsync(first.PutIn(movement.MovementId, At), another, movement, WalletPostings.For(another, movement, first), None));

        // Also when it was made from the balance as it is now.
        another = await BalanceAsync(stores, maya);
        movement = Move(another, first);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() =>
            stores.TopUps.SaveAddedAsync(first.PutIn(movement.MovementId, At), another, movement, WalletPostings.For(another, movement, first), None));

        Assert.Equal((new Money(5_000m, Rupee), 1), ((await BalanceAsync(stores, maya)).Amount, (await BalanceAsync(stores, maya)).MovementCount));
        Assert.Single(await stores.Ledger.ListAsync(offer.TopUpId, None));
        Assert.Empty(await stores.Ledger.ListAsync(movement.MovementId, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ASecondCard_CannotBeStarted_WhileOneIsUnderWay(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        var taken = await TakeAsync(stores, maya);
        var second = await stores.TopUps.OfferAsync(NewOffer(maya), None);

        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.TopUps.SaveAsync(second.PayWith(Visa, At, TimeSpan.FromMinutes(10)), null, None));
        Assert.Equal(second, await stores.TopUps.FindAsync(second.TopUpId, None));
        await TakeAsync(stores, await OpenAsync(stores)); // somebody else can

        await stores.TopUps.SaveAsync(taken.SendBack("WALLET_FULL", At), null, None);
        await stores.TopUps.SaveAsync(second.PayWith(Visa, At, TimeSpan.FromMinutes(10)), null, None);
        Assert.Equal(second.TopUpId, (await stores.TopUps.FindUnderWayAsync(maya, None))!.TopUpId);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task MoneyThatMayNotGoIntoTheWalletAnyMore_IsNotSavedThere(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        var taken = await TakeAsync(stores, maya);
        var balance = await BalanceAsync(stores, maya);
        var movement = Move(balance, taken);
        var holder = (await stores.Holders.FindAsync(maya, None))!;
        holder.Freeze(At);
        Assert.Null(await stores.Holders.SaveAsync(holder, None));

        await Assert.ThrowsAsync<WalletConcurrencyException>(() =>
            stores.TopUps.SaveAddedAsync(taken.PutIn(movement.MovementId, At), balance, movement, WalletPostings.For(balance, movement, taken), None));

        Assert.Equal(taken, await stores.TopUps.FindAsync(taken.TopUpId, None));
        Assert.Equal((Money.Zero(Rupee), 1, 1), ((await BalanceAsync(stores, maya)).Amount, (await BalanceAsync(stores, maya)).Version, balance.Version));
        await stores.TopUps.SaveAsync(taken.SendBack("WALLET_FROZEN", At), null, None);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task TriesAndMoney_AreCountedFromWhenTheCardWasGiven(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        await TakeAsync(stores, await OpenAsync(stores)); // somebody else's
        Assert.Equal(new TopUpActivity(0, Money.Zero(Rupee)), await ReadAsync(TimeSpan.Zero, TimeSpan.Zero));

        // One each minute, in the order of how far they get, and an offer at the end, for which no card was given.
        var amount = 100m;
        async Task<TopUp> StartAsync(int minute)
        {
            var offer = await stores.TopUps.OfferAsync(NewOffer(maya, At.AddMinutes(minute), amount *= 2), None);
            return await stores.TopUps.SaveAsync(offer.PayWith(Visa, At.AddMinutes(minute), TimeSpan.FromMinutes(10)), null, None);
        }

        await stores.TopUps.SaveAsync((await StartAsync(1)).End("DO_NOT_HONOR", At), null, None); // 200
        await PutInAsync(stores, await TakeAsync(stores, await StartAsync(2))); // 400
        await stores.TopUps.SaveAsync((await TakeAsync(stores, await StartAsync(3))).SendBack("WALLET_FULL", At), null, None); // 800
        var last = await StartAsync(4); // 1,600
        Assert.Equal(new TopUpActivity(4, Rupees(400m)), await ReadAsync(TimeSpan.Zero, TimeSpan.Zero));
        last = await stores.TopUps.SaveAsync(last.AskForCode($"card_{last.TopUpId:N}", 3, At), null, None);
        Assert.Equal(new TopUpActivity(4, Rupees(400m)), await ReadAsync(TimeSpan.Zero, TimeSpan.Zero));
        last = await stores.TopUps.SaveAsync(last.Approve($"card_{last.TopUpId:N}", At), null, None);
        Assert.Equal(new TopUpActivity(4, Rupees(2_000m)), await ReadAsync(TimeSpan.Zero, TimeSpan.Zero));
        await TakeAsync(stores, last);
        await stores.TopUps.OfferAsync(NewOffer(maya, At.AddMinutes(5)), None);
        Assert.Equal(new TopUpActivity(4, Rupees(2_000m)), await ReadAsync(TimeSpan.Zero, TimeSpan.Zero));

        // A try at that very moment is over, and money at that very moment counts.
        Assert.Equal(new TopUpActivity(2, Rupees(2_000m)), await ReadAsync(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2)));
        Assert.Equal(new TopUpActivity(3, Rupees(1_600m)), await ReadAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3)));
        Assert.Equal(new TopUpActivity(0, Rupees(2_000m)), await ReadAsync(TimeSpan.FromMinutes(4), TimeSpan.Zero));
        Assert.Equal(new TopUpActivity(4, Money.Zero(Rupee)), await ReadAsync(TimeSpan.Zero, TimeSpan.FromMinutes(5)));
        Assert.Equal(new TopUpActivity(4, Money.Zero(Dollar)), await stores.TopUps.ReadActivityAsync(maya, Dollar, At, At, None));

        Task<TopUpActivity> ReadAsync(TimeSpan tries, TimeSpan added) =>
            stores.TopUps.ReadActivityAsync(maya, Rupee, (At + tries).ToOffset(TimeSpan.FromHours(5.5)), (At + added).ToOffset(TimeSpan.FromHours(5.5)), None);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task WhatIsUnfinished_IsListedOldestFirst(string kind)
    {
        // Long before every other test, so that nothing of theirs is unfinished yet.
        var at = At.AddYears(kind == Memory ? -20 : -21);
        await using var stores = Of(kind);
        var topUps = new List<TopUp>();
        async Task<TopUp> StepAsync(int number, Func<TopUp, TopUp> step, DateTimeOffset? entryAt = null)
        {
            var next = step(topUps[number]);
            return topUps[number] = await stores.TopUps.SaveAsync(next, entryAt is null ? null : EntryOf(next, entryAt.Value), None);
        }

        for (var number = 0; number < 7; number++)
        {
            var now = at.AddMinutes(number);
            topUps.Add(await stores.TopUps.OfferAsync(NewOffer(await OpenAsync(stores), now), None));
            if (number < 6)
            {
                await StepAsync(number, offer => offer.PayWith(Visa, now, TimeSpan.FromMinutes(10)));
            }

            if (number is >= 1 and < 5)
            {
                await StepAsync(number, topUp => topUp.AskForCode($"card_{topUp.TopUpId:N}", 3, now));
            }

            if (number is >= 2 and < 5)
            {
                await StepAsync(number, topUp => topUp.Approve($"card_{topUp.TopUpId:N}", now));
            }

            if (number is >= 3 and < 5)
            {
                await StepAsync(number, topUp => topUp.Take(now, now), now);
            }

            if (number == 4)
            {
                await StepAsync(number, topUp => topUp.SendBack("WALLET_FULL", now));
            }
        }

        // 0 and 1 wait for an answer until minutes 10 and 11; 2, 3 and 4 are on their way since minutes 2, 3 and 4; 5 waits until minute 15; and
        // to 6 nobody has agreed.
        Assert.Empty(await ListAsync(now: 9, stuckSince: 1));
        Assert.Equal([topUps[0]], await ListAsync(now: 10, stuckSince: 1));
        Assert.Equal([topUps[2], topUps[3]], await ListAsync(now: 9, stuckSince: 3));
        Assert.Equal(topUps[..5], await ListAsync(now: 11, stuckSince: 4));
        Assert.Equal(topUps[..3], await ListAsync(now: 11, stuckSince: 4, limit: 3));
        Assert.Equal(topUps[..6], await ListAsync(now: 30, stuckSince: 30));

        // Nothing is left to do for these.
        await StepAsync(0, topUp => topUp.End("TIMED_OUT", at));
        await StepAsync(4, topUp => topUp.GiveBack(at), at);
        await PutInAsync(stores, topUps[3]);
        Assert.Equal([topUps[1], topUps[2], topUps[5]], await ListAsync(now: 30, stuckSince: 30));

        Task<IReadOnlyList<TopUp>> ListAsync(int now, int stuckSince, int limit = 100) =>
            stores.TopUps.ListUnfinishedAsync(at.AddMinutes(now).ToOffset(TimeSpan.FromHours(5.5)), at.AddMinutes(stuckSince).ToOffset(TimeSpan.FromHours(5.5)), limit, None);
    }

    [Fact]
    public async Task WhatTheDatabaseRefuses_IsNotTakenForAnotherCopyBeingFirst()
    {
        await using var stores = Of(Postgres);
        var maya = await OpenAsync(stores);
        var approved = await ApproveAsync(stores, await stores.TopUps.OfferAsync(NewOffer(maya), None));
        var taken = approved.Take(At, At);
        var less = taken with { Cost = taken.Cost with { Charged = new Money(1m, Dollar) } };

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => stores.TopUps.SaveAsync(taken, WalletPostings.CardCharged(Issuer, less, At), None));
        Assert.Equal("WA010", refusal.SqlState);
        refusal = await Assert.ThrowsAsync<PostgresException>(() => stores.TopUps.SaveAsync(taken, null, None));
        Assert.Equal("WA010", refusal.SqlState);
        refusal = await Assert.ThrowsAsync<PostgresException>(() => stores.TopUps.OfferAsync(NewOffer(Guid.NewGuid()), None));
        Assert.Equal("fk_top_up_balance", refusal.ConstraintName);
        var offer = await stores.TopUps.OfferAsync(NewOffer(await OpenAsync(stores)), None);
        refusal = await Assert.ThrowsAsync<PostgresException>(() => ApproveAsync(stores, offer, approved.Card!.RailReference)); // the payment of another
        Assert.Equal("top_up_rail_reference_key", refusal.ConstraintName);

        Assert.Equal(approved, await stores.TopUps.FindAsync(approved.TopUpId, None));
    }

    [Fact]
    public async Task ManyOffersAtOnce_LeaveOne_AndManyWhoPayForIt_PayOnce()
    {
        await using var one = fixture.BuildServices(time: null);
        await using var two = fixture.BuildServices(time: null);
        var services = new[] { one.GetRequiredService<TopUpService>(), two.GetRequiredService<TopUpService>() };
        var stores = new Stores(one);
        var now = one.GetRequiredService<TimeProvider>().GetUtcNow();
        var maya = await OpenAsync(stores, now);

        // Asked for from two copies of the gateway at the same moment.
        var offers = await Task.WhenAll(Enumerable.Range(0, 8).Select(number => services[number % 2].OfferAsync(maya, 5_000m, "GBP", None)));
        var kept = (await Task.WhenAll(offers.Select(offer => stores.TopUps.FindAsync(offer.TopUpId, None)))).OfType<TopUp>().ToList();
        var last = Assert.Single(kept);
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(number => services[number % 2].PayAsync(maya, last.TopUpId, Typed("4000008260000000", now), None)));

        Assert.Equal(TopUpStatus.Added, Assert.Single(answers.Distinct()).Status);
        Assert.Equal((Rupees(5_000m), 1), ((await BalanceAsync(stores, maya)).Amount, (await BalanceAsync(stores, maya)).MovementCount));
        Assert.Single(await stores.Ledger.ListAsync(last.TopUpId, None));
        Assert.All((await stores.Wallets.ReadBooksAsync(None)).Where(line => line.WalletId == maya), line => Assert.True(line.AddsUp));
    }

    [Fact]
    public async Task TwoSweepsAtOnce_EndEachOnce()
    {
        // Long before every other test, so that nothing of theirs is unfinished yet.
        var time = new ManualTimeProvider(At.AddYears(-22));
        await using var one = fixture.BuildServices(time);
        await using var two = fixture.BuildServices(time);
        var services = new[] { one.GetRequiredService<TopUpService>(), two.GetRequiredService<TopUpService>() };
        var stores = new Stores(one);
        var waiting = new List<TopUp>();
        for (var number = 0; number < 6; number++)
        {
            var offer = await services[0].OfferAsync(await OpenAsync(stores, time.GetUtcNow()), 5_000m, "EUR", None);
            waiting.Add(await services[0].PayAsync(offer.WalletId, offer.TopUpId, Typed("4000002760003184", time.GetUtcNow()), None));
            Assert.Equal(TopUpStatus.AwaitingCode, waiting[^1].Status);
        }

        time.Advance(TimeSpan.FromMinutes(10));
        var sweeps = await Task.WhenAll(services.Select(service => service.SweepAsync(None)));

        Assert.Equal((6, 0), (sweeps.Sum(sweep => sweep.Ended), sweeps.Sum(sweep => sweep.Total - sweep.Ended)));
        foreach (var topUp in waiting)
        {
            var ended = (await stores.TopUps.FindAsync(topUp.TopUpId, None))!;
            Assert.Equal((TopUpStatus.NotTaken, "TIMED_OUT", topUp.Version + 1), (ended.Status, ended.Reason, ended.Version));
        }
    }

    private static Money Rupees(decimal amount) => new(amount, Rupee);

    private static CardInput Typed(string number, DateTimeOffset now) => new(number, 12, now.Year + 3, "123", "Maya Testperson");

    /// <summary>5,000 rupees, or as many as are said, with a fee of 2% and the GST on it, at this rate.</summary>
    private static TopUpCost Cost(Asset card, decimal market, decimal rate, decimal amount = 5_000m)
    {
        var (fee, tax) = (Money.RoundUp(amount * 0.02m, Rupee), Money.RoundUp(amount * 0.0036m, Rupee));
        return new TopUpCost(Rupees(amount), fee, tax, market, rate, Money.RoundUp((amount + fee.Amount + tax.Amount) / rate, card));
    }

    private static TopUp NewOffer(Guid walletId, DateTimeOffset? at = null, decimal amount = 5_000m) =>
        TopUp.Offer(walletId, Cost(Dollar, 84.74576271m, 83.8983m, amount), at ?? At, TimeSpan.FromMinutes(10));

    /// <summary>The entry that the gateway makes with a step.</summary>
    private static JournalEntry? EntryOf(TopUp topUp, DateTimeOffset at) => topUp.Status switch
    {
        TopUpStatus.Taken => WalletPostings.CardCharged(Issuer, topUp, at),
        TopUpStatus.Returned => WalletPostings.CardReturned(Issuer, topUp, at, at),
        _ => null,
    };

    private static async Task<TopUp> ApproveAsync(Stores stores, TopUp topUp, string? reference = null)
    {
        if (topUp.Status == TopUpStatus.Offered)
        {
            topUp = await stores.TopUps.SaveAsync(topUp.PayWith(Visa, topUp.OfferedAt, TimeSpan.FromMinutes(10)), null, None);
        }

        return await stores.TopUps.SaveAsync(topUp.Approve(reference ?? $"card_{topUp.TopUpId:N}", topUp.Since), null, None);
    }

    private static async Task<TopUp> TakeAsync(Stores stores, Guid walletId) => await TakeAsync(stores, await stores.TopUps.OfferAsync(NewOffer(walletId), None));

    private static async Task<TopUp> TakeAsync(Stores stores, TopUp topUp)
    {
        var approved = topUp.Status == TopUpStatus.Approved ? topUp : await ApproveAsync(stores, topUp);
        var taken = approved.Take(approved.Since, approved.Since);
        return await stores.TopUps.SaveAsync(taken, WalletPostings.CardCharged(Issuer, taken, taken.Since), None);
    }

    private static async Task PutInAsync(Stores stores, TopUp taken)
    {
        var balance = await BalanceAsync(stores, taken.WalletId);
        var movement = Move(balance, taken);
        await stores.TopUps.SaveAddedAsync(taken.PutIn(movement.MovementId, taken.Since), balance, movement, WalletPostings.For(balance, movement, taken), None);
    }

    private static WalletMovement Move(WalletBalance balance, TopUp topUp) =>
        balance.Add(topUp.Cost.Amount, Rupees(200_000m), topUp.Card!.Instrument.Label, Guid.NewGuid().ToString("N"), topUp.Since.ToUniversalTime());

    private static async Task<WalletBalance> BalanceAsync(Stores stores, Guid walletId) => Assert.Single(await stores.Wallets.ListBalancesAsync(walletId, None));

    /// <summary>The wallet of somebody whose papers were approved until long after every test. It is another person each time.</summary>
    private static async Task<Guid> OpenAsync(Stores stores, DateTimeOffset? at = null)
    {
        var (id, opened) = (Guid.NewGuid(), at ?? At.AddYears(-30));
        var holder = WalletHolder.SignUp(id, $"top-up-{id:N}@example.com", PasswordHash, opened);
        Assert.True(await stores.Holders.AddAsync(holder, new PersonalWallet(id, opened), [WalletBalance.Open(id, Issuer, Rupee)], None));
        var papers = holder.SendPapers(
            Guid.NewGuid(),
            PapersNumber.ReadPassport("TEST12341"),
            PapersNumber.ReadVisa("VISA00030"),
            new PersonReport("a-company", "check-1", $"person-{id:N}", "Maya Testperson", "UTO", new DateOnly(2099, 12, 31), IsAdult: true, []),
            opened);
        Assert.Null(await stores.Holders.SaveAsync(holder, None));
        holder.ApprovePapers(papers.CheckId, "asha", "Saw both papers", opened);
        Assert.Null(await stores.Holders.SaveAsync(holder, None));
        return id;
    }

    private Stores Of(string kind)
    {
        if (kind == Postgres)
        {
            return new Stores(fixture.BuildServices(TimeProvider.System));
        }

        var ledger = new InMemoryLedgerStore();
        var wallets = new InMemoryWalletStore(ledger);
        return new Stores(new InMemoryTopUpStore(wallets, ledger), wallets, new InMemoryWalletHolderStore(wallets), ledger);
    }

    private sealed class Stores(
        ITopUpStore topUps, IWalletStore wallets, IWalletHolderStore holders, ILedgerStore ledger, ServiceProvider? services = null) : IAsyncDisposable
    {
        /// <summary>Those of one copy of the gateway with a real database. Disposing of them disposes of that copy.</summary>
        public Stores(ServiceProvider services)
            : this(
                services.GetRequiredService<ITopUpStore>(),
                services.GetRequiredService<IWalletStore>(),
                services.GetRequiredService<IWalletHolderStore>(),
                services.GetRequiredService<ILedgerStore>(),
                services) =>
            Assert.Equal("PostgresTopUpStore", TopUps.GetType().Name);

        public ITopUpStore TopUps { get; } = topUps;

        public IWalletStore Wallets { get; } = wallets;

        public IWalletHolderStore Holders { get; } = holders;

        public ILedgerStore Ledger { get; } = ledger;

        public ValueTask DisposeAsync() => services?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
