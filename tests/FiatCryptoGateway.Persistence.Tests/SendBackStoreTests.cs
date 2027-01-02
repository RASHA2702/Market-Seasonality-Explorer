using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static FiatCryptoGateway.Persistence.Tests.CardMoneyStores;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The money that goes from wallets back to cards: what every store of it promises, kept in memory and in a real PostgreSQL alike, and then
/// what only shows when several copies of the gateway are asked at the same moment.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class SendBackStoreTests(PostgresFixture fixture)
{
    // What the three currencies are worth when the money goes back, and what a person pays for one of each.
    private static readonly Dictionary<AssetId, SendBackRate> Rates = new()
    {
        [Dollar.Id] = new SendBackRate(84.74576271m, 85.5933m),
        [Yen.Id] = new SendBackRate(0.55432109m, 0.5599m),
    };

    private static readonly TimeSpan India = TimeSpan.FromHours(5.5);

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task AnOffer_IsKeptToTheLastDetail_UntilTheNextOneTakesItsPlace(string kind)
    {
        await using var stores = Of(kind);
        var (maya, noah) = (await OpenAsync(stores), await OpenAsync(stores));
        var yen = await AddAsync(stores, maya, At.AddMinutes(1), currency: Yen, card: new PaymentInstrument(PaymentMethod.Card, "Card", null, null));
        var dollars = await AddAsync(stores, maya, At.AddMinutes(2));
        await AddAsync(stores, noah, At);
        var others = await OfferAsync(stores, noah);
        var offer = SendBack.Offer(maya, Rupees(7_000m), await stores.SendBacks.ListChargesAsync(maya, None), Rates, At.AddHours(1).ToOffset(India), TimeSpan.FromMinutes(10));

        var kept = await stores.SendBacks.OfferAsync(offer, None);

        Assert.Equal(offer.Select(part => part with { Version = 1 }), kept);
        Assert.Equal([(dollars.TopUpId, 5_000m, 58.41m), (yen.TopUpId, 2_000m, 3_572m)], kept.Select(part => (part.TopUpId, part.Cost.Amount.Amount, part.Cost.Returned.Amount)));
        Assert.Equal(kept, await stores.SendBacks.ListAsync(kept[0].OfferId, None));
        Assert.Equal(kept[1], await stores.SendBacks.FindAsync(kept[1].SendBackId, None));
        Assert.Empty(await stores.SendBacks.ListAsync(kept[0].SendBackId, None));
        Assert.Null(await stores.SendBacks.FindAsync(kept[0].OfferId, None));

        var next = await OfferAsync(stores, maya);
        Assert.Empty(await stores.SendBacks.ListAsync(kept[0].OfferId, None));
        Assert.Null(await stores.SendBacks.FindAsync(kept[0].SendBackId, None));
        Assert.Equal(next, await stores.SendBacks.ListAsync(next[0].OfferId, None));
        Assert.Equal(others, await stores.SendBacks.ListAsync(others[0].OfferId, None));

        // What was agreed to stays, whatever is offered after it.
        var agreed = await TakeOutAsync(stores, next);
        await AddAsync(stores, maya, At.AddMinutes(3));
        await OfferAsync(stores, maya);
        Assert.Equal(agreed, await stores.SendBacks.ListAsync(next[0].OfferId, None));
    }

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task WhatCardsPaid_IsListedLastFirst_LessWhatWentBack(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        Assert.Empty(await stores.SendBacks.ListChargesAsync(maya, None));
        await AddAsync(stores, await OpenAsync(stores), At); // somebody else's
        var first = await AddAsync(stores, maya, At.AddMinutes(1), 1_000m);
        var second = await AddAsync(stores, maya, At.AddMinutes(2), 2_000m, Yen);
        await stores.TopUps.SaveAsync((await TakeAsync(stores, maya)).SendBack("WALLET_FULL", At), null, None);
        await TakeAsync(stores, maya);
        await stores.TopUps.OfferAsync(NewOffer(maya), None);

        Assert.Equal([ChargeOf(second), ChargeOf(first)], await stores.SendBacks.ListChargesAsync(maya, None));

        // An offer changes nothing. Once somebody agrees, it does, whether the card has the money already or not.
        var offer = await OfferAsync(stores, maya, 2_500m);
        Assert.Equal([ChargeOf(second), ChargeOf(first)], await stores.SendBacks.ListChargesAsync(maya, None));
        var agreed = await TakeOutAsync(stores, offer);
        var left = ChargeOf(first) with { Amount = Rupees(500m), Charged = new Money(6.37m, Dollar) };
        Assert.Equal((12.21m, 5.84m), (first.Cost.Charged.Amount, agreed[1].Cost.Returned.Amount));
        Assert.Equal([left], await stores.SendBacks.ListChargesAsync(maya, None));
        await ReturnAsync(stores, agreed[1]);
        Assert.Equal([left], await stores.SendBacks.ListChargesAsync(maya, None));

        // The rupee has risen, so that the card has all it paid back before all the rupees are gone.
        var rest = await TakeOutAsync(stores, await OfferAsync(stores, maya, dollar: new SendBackRate(60m, 60m)));
        Assert.Equal((Rupees(382.2m), new Money(6.37m, Dollar)), (rest.Single().Cost.Amount, rest.Single().Cost.Returned));
        Assert.Equal(Rupees(117.8m), (await BalanceAsync(stores, maya)).Amount);
        Assert.Empty(await stores.SendBacks.ListChargesAsync(maya, None));
    }

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task AllThatWasAgreedTo_LeavesTheWalletTogether_AndEachArrivesOnItsOwn(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        await AddAsync(stores, maya, At.AddMinutes(1));
        await AddAsync(stores, maya, At.AddMinutes(2), 2_000m, Yen);
        var offer = await OfferAsync(stores, maya, 6_000m);
        var balance = await BalanceAsync(stores, maya);
        var parts = Agree(balance, offer);

        var kept = await stores.SendBacks.SaveTakenOutAsync(balance, parts, None);

        Assert.Equal(parts.Select(part => part.SendBack with { Version = 2 }), kept);
        Assert.Equal(kept, await stores.SendBacks.ListAsync(offer[0].OfferId, None));
        Assert.Equal(4, balance.Version); // it can be used for the next movement
        var after = await BalanceAsync(stores, maya);
        Assert.Equal((Rupees(1_000m), 4, 4), (after.Amount, after.MovementCount, after.Version));
        Assert.Equal([parts[1].Movement, parts[0].Movement], await stores.Wallets.ListMovementsAsync(maya, Rupee.Id, null, 2, None));
        foreach (var part in parts)
        {
            Assert.Equal(["WALLET_SENT_BACK"], (await stores.Ledger.ListAsync(part.Movement.MovementId, None)).Select(entry => entry.Kind));
            Assert.Empty(await stores.Ledger.ListAsync(part.SendBack.SendBackId, None));
        }

        var next = kept[1].GiveBack(At.AddHours(3).ToOffset(India));
        var arrived = await stores.SendBacks.SaveReturnedAsync(next, WalletPostings.CardReturned(Issuer, kept[1], At.AddHours(2), At.AddHours(3)), None);

        Assert.Equal(next with { Version = 3 }, arrived);
        Assert.Equal([kept[0], arrived], await stores.SendBacks.ListAsync(offer[0].OfferId, None));
        Assert.Equal(arrived, await stores.SendBacks.FindAsync(arrived.SendBackId, None));
        Assert.Equal(["WALLET_CARD_RETURNED"], (await stores.Ledger.ListAsync(arrived.SendBackId, None)).Select(entry => entry.Kind));
        Assert.All((await stores.Wallets.ReadBooksAsync(None)).Where(line => line.WalletId == maya), line => Assert.True(line.AddsUp));
    }

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task AStepFromAnOlderCopy_ChangesNothing(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        await AddAsync(stores, maya, At.AddMinutes(1), 9_000m);
        await AddAsync(stores, maya, At.AddMinutes(2), 1_000m);
        var replaced = await OfferAsync(stores, maya, 2_000m);
        var offer = await OfferAsync(stores, maya, 2_000m);

        // An offer that is not there any more, and one of which a part was changed in the meantime: nothing of it leaves the wallet.
        await AssertNothingLeavesAsync(replaced);
        await AssertNothingLeavesAsync([offer[0], offer[1] with { Version = 7 }]);

        // Two copies of the gateway do it at once: once. Also when the second one then looks at the balance again.
        var (one, two) = (await BalanceAsync(stores, maya), await BalanceAsync(stores, maya));
        var agreed = await stores.SendBacks.SaveTakenOutAsync(one, Agree(one, offer), None);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.SendBacks.SaveTakenOutAsync(two, Agree(two, offer), None));
        two = await BalanceAsync(stores, maya);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.SendBacks.SaveTakenOutAsync(two, Agree(two, offer), None));
        Assert.Equal((Rupees(8_000m), 4), ((await BalanceAsync(stores, maya)).Amount, (await BalanceAsync(stores, maya)).MovementCount));

        var arrived = await ReturnAsync(stores, agreed[0]);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => ReturnAsync(stores, agreed[0]));
        Assert.Equal(arrived, await stores.SendBacks.FindAsync(arrived.SendBackId, None));
        Assert.Single(await stores.Ledger.ListAsync(arrived.SendBackId, None));

        async Task AssertNothingLeavesAsync(IReadOnlyList<SendBack> stale)
        {
            var balance = await BalanceAsync(stores, maya);
            var parts = Agree(balance, stale);
            await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.SendBacks.SaveTakenOutAsync(balance, parts, None));

            var now = await BalanceAsync(stores, maya);
            Assert.Equal((Rupees(10_000m), 2, 3), (now.Amount, now.MovementCount, now.Version));
            Assert.Equal(offer, await stores.SendBacks.ListAsync(offer[0].OfferId, None));
            Assert.Empty(await stores.Ledger.ListAsync(parts[0].Movement.MovementId, None));
        }
    }

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task MoneyGoesBack_AlsoAfterTheVisa_ButNotWhenTheWalletWasFrozenOrTheApprovalTakenBackMeanwhile(string kind)
    {
        await using var stores = Of(kind);
        var holder = await SignUpAsync(stores, At.AddDays(-20));
        var papers = SendPapers(holder, At.AddDays(-20), DateOnly.FromDateTime(At.AddDays(-5).Date));
        await SaveAsync();
        holder.ApprovePapers(papers.CheckId, "asha", "Saw both papers", At.AddDays(-20));
        await SaveAsync();
        await AddAsync(stores, holder.WalletId, At.AddDays(-10));
        var offer = await OfferAsync(stores, holder.WalletId);

        holder.Freeze(At);
        await SaveAsync();
        await AssertItStaysAsync();
        holder.LiftFreeze(At);
        holder.FreezeByStaff("asha", "A stolen phone", At);
        await SaveAsync();
        await AssertItStaysAsync();
        holder.LiftFreezeByStaff("asha", "It was found", At);
        await SaveAsync();
        var sent = await TakeOutAsync(stores, offer);

        Assert.Equal((SendBackStatus.Returning, Rupees(0m)), (sent.Single().Status, (await BalanceAsync(stores, holder.WalletId)).Amount));

        // Somebody else, whose visa still runs, is no longer approved of.
        var noah = (await stores.Holders.FindAsync(await OpenAsync(stores), None))!;
        await AddAsync(stores, noah.WalletId, At);
        offer = await OfferAsync(stores, noah.WalletId);
        noah.RevokeApproval(noah.LatestPapers!.CheckId, "asha", "The passport is not theirs", At);
        holder = noah;
        await SaveAsync();
        await AssertItStaysAsync();

        async Task SaveAsync() => Assert.Null(await stores.Holders.SaveAsync(holder, None));

        async Task AssertItStaysAsync()
        {
            var balance = await BalanceAsync(stores, holder.WalletId);
            await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.SendBacks.SaveTakenOutAsync(balance, Agree(balance, offer), None));
            Assert.Equal((Rupees(5_000m), 2), ((await BalanceAsync(stores, holder.WalletId)).Amount, (await BalanceAsync(stores, holder.WalletId)).Version));
            Assert.Equal(offer, await stores.SendBacks.ListAsync(offer[0].OfferId, None));
        }
    }

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task WhatIsOnItsWay_IsListedOldestFirst(string kind)
    {
        // Long before every other test, so that nothing of theirs is on its way yet.
        var at = At.AddYears(kind == InMemory ? -25 : -26);
        await using var stores = Of(kind);
        var parts = new List<SendBack>();
        for (var number = 0; number < 4; number++)
        {
            var whose = await OpenAsync(stores);
            await AddAsync(stores, whose, at);
            var offer = await OfferAsync(stores, whose, at: at);
            parts.Add((number == 3 ? offer : await TakeOutAsync(stores, offer, at.AddMinutes(number)))[0]); // to the last one nobody agrees
        }

        Assert.Empty(await ListAsync(-1));
        Assert.Equal([parts[0]], await ListAsync(0));
        Assert.Equal(parts[..3], await ListAsync(60));
        Assert.Equal(parts[..2], await ListAsync(60, limit: 2));
        await ReturnAsync(stores, parts[1]);
        Assert.Equal([parts[0], parts[2]], await ListAsync(60));

        Task<IReadOnlyList<SendBack>> ListAsync(int stuckSince, int limit = 100) =>
            stores.SendBacks.ListUnfinishedAsync(at.AddMinutes(stuckSince).ToOffset(India), limit, None);
    }

    [Theory]
    [InlineData(InMemory)]
    [InlineData(InPostgres)]
    public async Task WhatSomebodySentBack_IsListedLastFirst_AndOffersAreNot(string kind)
    {
        await using var stores = Of(kind);
        var maya = await OpenAsync(stores);
        await AddAsync(stores, maya, At.AddMinutes(1));
        Assert.Empty(await stores.SendBacks.ListLatestAsync(maya, 10, None));
        var first = await TakeOutAsync(stores, await OfferAsync(stores, maya, 1_000m, at: At.AddMinutes(2)));
        var arrived = await ReturnAsync(stores, first[0]);
        var second = await TakeOutAsync(stores, await OfferAsync(stores, maya, 500m, at: At.AddMinutes(3)));
        await OfferAsync(stores, maya, at: At.AddMinutes(4)); // nobody agrees to this one
        var noah = await OpenAsync(stores);
        await AddAsync(stores, noah, At);
        await TakeOutAsync(stores, await OfferAsync(stores, noah, at: At.AddMinutes(5)));

        Assert.Equal([second[0], arrived], await stores.SendBacks.ListLatestAsync(maya, 10, None));
        Assert.Equal([second[0]], await stores.SendBacks.ListLatestAsync(maya, 1, None));

        // What goes back for several payments at once stays in the order it was offered in.
        for (var payment = 0; payment < 5; payment++)
        {
            await AddAsync(stores, maya, At.AddMinutes(10 + payment), 1_000m);
        }

        var together = await TakeOutAsync(stores, await OfferAsync(stores, maya, at: At.AddMinutes(20)));
        Assert.Equal(6, together.Count);
        Assert.Equal([.. together, second[0], arrived], await stores.SendBacks.ListLatestAsync(maya, 10, None));
        Assert.Equal(together.Take(3), await stores.SendBacks.ListLatestAsync(maya, 3, None));
    }

    [Fact]
    public async Task WhatTheDatabaseRefuses_IsNotTakenForAnotherCopyBeingFirst()
    {
        await using var stores = Of(InPostgres);
        var maya = await OpenAsync(stores);
        await AddAsync(stores, maya, At.AddMinutes(1), 9_000m);
        await AddAsync(stores, maya, At.AddMinutes(2), 1_000m);
        var offer = await OfferAsync(stores, maya, 2_000m);
        await AssertRefusedAsync("only a part", balance => stores.SendBacks.SaveTakenOutAsync(balance, Agree(balance, [offer[0]]), None));

        var agreed = await TakeOutAsync(stores, offer);
        var less = agreed[0] with { Cost = agreed[0].Cost with { Returned = new Money(1m, Dollar) } };
        await AssertRefusedAsync("is RETURNED, but the books say", _ => stores.SendBacks.SaveReturnedAsync(agreed[0].GiveBack(At), WalletPostings.CardReturned(Issuer, less, At, At), None));

        // All that the last card paid has gone back, and somebody offers it again. The wallet still has the money of the other one.
        var again = agreed[0] with { SendBackId = Guid.NewGuid(), OfferId = Guid.NewGuid(), Status = SendBackStatus.Offered, MovementId = null, Version = 0 };
        var second = await stores.SendBacks.OfferAsync([again], None);
        await AssertRefusedAsync("more than the card paid", balance => stores.SendBacks.SaveTakenOutAsync(balance, Agree(balance, second), None));
        await AssertRefusedAsync("no card put such money", _ => stores.SendBacks.OfferAsync([again with { TopUpId = Guid.NewGuid() }], None));

        Assert.Equal(agreed, await stores.SendBacks.ListAsync(offer[0].OfferId, None));

        async Task AssertRefusedAsync(string words, Func<WalletBalance, Task> save)
        {
            var (before, balance) = (await BalanceAsync(stores, maya), await BalanceAsync(stores, maya));
            var refusal = await Assert.ThrowsAsync<PostgresException>(() => save(balance));
            Assert.Equal("WA011", refusal.SqlState);
            Assert.Contains(words, refusal.MessageText, StringComparison.Ordinal);
            Assert.Equal((before.Amount, before.MovementCount), ((await BalanceAsync(stores, maya)).Amount, (await BalanceAsync(stores, maya)).MovementCount));
        }
    }

    [Fact]
    public async Task OfTwoCopiesThatOfferAtTheSameMoment_OneIsToldThatTheOtherWasFirst()
    {
        await using var stores = Of(InPostgres);
        var maya = await OpenAsync(stores);
        await AddAsync(stores, maya, At);
        await OfferAsync(stores, maya);

        var outcomes = await stores.OfferTwiceAtOnceAsync("wallet.send_back", maya, () => OfferAsync(stores, maya));

        Assert.Equal(["another was first", "offered"], outcomes);
    }

    [Fact]
    public async Task WhetherMoneyMayGoBack_IsTheSameInTheDatabaseAsInTheRules()
    {
        await using var stores = Of(InPostgres);
        var random = new Random(20620301);
        var answers = new List<bool>();
        for (var person = 0; person < 6; person++)
        {
            var now = At.AddYears(-29);
            var holder = await SignUpAsync(stores, now);
            for (var step = 0; step < 40; step++)
            {
                now = now.AddDays(random.Next(1, 4));
                try
                {
                    TakeAStep(holder, random, now);
                }
                catch (GatewayRuleException)
                {
                    continue; // such papers cannot be approved, or the visa has not ended yet
                }

                Assert.Null(await stores.Holders.SaveAsync(holder, None));
                Assert.Equal(holder.Standing, await stores.Holders.FindStandingAsync(holder.WalletId, None));
                answers.Add(holder.Standing.MoneyMayGoBack);
                if (holder.LatestPapers is { Status: PersonCheckStatus.UnderReview })
                {
                    Assert.Equal(holder.Standing, (await stores.Holders.ListWaitingAsync(None)).Single(waiting => waiting.WalletId == holder.WalletId).Standing);
                }
            }

            // The staff's list of the latest says the same, in one go.
            Assert.Equal(holder.Standing, (await stores.Holders.ListLatestAsync(int.MaxValue, None)).Single(one => one.WalletId == holder.WalletId).Standing);
        }

        Assert.True(answers.Count(yes => yes) > 25 && answers.Count(yes => !yes) > 25, $"{answers.Count(yes => yes)} of {answers.Count}");

        static void TakeAStep(WalletHolder holder, Random random, DateTimeOffset now)
        {
            PersonFinding[][] findings = [[], [], [PersonFinding.HoldsPublicOffice], [PersonFinding.PassportReportedLost], [PersonFinding.HoldsPublicOffice, PersonFinding.OnSanctionsList]];
            switch (holder.LatestPapers)
            {
                case { Status: PersonCheckStatus.UnderReview } waiting when random.Next(3) > 0:
                    holder.ApprovePapers(waiting.CheckId, "asha", "Saw both papers", now);
                    break;
                case { Status: PersonCheckStatus.UnderReview } waiting:
                    holder.RejectPapers(waiting.CheckId, "asha", "The picture is not clear", now);
                    break;
                case { Status: PersonCheckStatus.Approved } approved when random.Next(4) == 0:
                    holder.RevokeApproval(approved.CheckId, "asha", "The passport is not theirs", now);
                    break;
                default:
                    SendPapers(holder, now, DateOnly.FromDateTime(now.Date).AddDays(random.Next(2, 9)), findings[random.Next(findings.Length)]);
                    break;
            }
        }
    }

    [Fact]
    public async Task ManyWhoAgreeAtOnce_SendItBackOnce_OrAShopIsPaidInstead()
    {
        await using var one = fixture.BuildServices(time: null);
        await using var two = fixture.BuildServices(time: null);
        var copies = new[] { one, two };
        var stores = new CardMoneyStores(one);
        var now = one.GetRequiredService<TimeProvider>().GetUtcNow();
        for (var round = 0; round < 4; round++)
        {
            var maya = await OpenAsync(stores, now);
            var paid = await one.GetRequiredService<TopUpService>().OfferAsync(maya, 5_000m, "GBP", None);
            await one.GetRequiredService<TopUpService>().PayAsync(maya, paid.TopUpId, Typed("4000008260000000", now), None);

            // Asked for from two copies of the gateway at the same moment: the last offer is the one that counts.
            var offers = await Task.WhenAll(Enumerable.Range(0, 6).Select(number => copies[number % 2].GetRequiredService<SendBackService>().OfferAsync(maya, None)));
            var kept = await Task.WhenAll(offers.Select(offer => stores.SendBacks.ListAsync(offer.OfferId, None)));
            var last = Assert.Single(kept, parts => parts.Count > 0);

            // Now all of them agree to it, and a shop is paid at the same moment. There is only enough for one of the two.
            var shop = TryAsync(async () => (await two.GetRequiredService<WalletService>().PayAsync(maya, 1_000m, "Asha's Tea", "request-1", None)).Movement.Kind.ToString());
            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(number =>
                TryAsync(async () => (await copies[number % 2].GetRequiredService<SendBackService>().ConfirmAsync(maya, last[0].OfferId, None)).Status.ToString())));

            var (answer, balance) = (Assert.Single(answers.Distinct()), await BalanceAsync(stores, maya));
            Assert.Equal(2, balance.MovementCount);
            Assert.Contains((answer, await shop, balance.Amount), new[] { ("Returned", "NOT_ENOUGH_MONEY", Rupees(0m)), ("NOT_ENOUGH_MONEY", "Payment", Rupees(4_000m)) });
            Assert.Equal(answer == "Returned" ? 1 : 0, (await stores.Ledger.ListAsync(last[0].SendBackId, None)).Count);
            Assert.All((await stores.Wallets.ReadBooksAsync(None)).Where(line => line.WalletId == maya), line => Assert.True(line.AddsUp));
        }

        static async Task<string> TryAsync(Func<Task<string>> ask)
        {
            try
            {
                return await ask();
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        }
    }

    [Fact]
    public async Task TwoSweepsAtOnce_BringEachToItsCardOnce()
    {
        // Long before every other test, so that nothing of theirs is on its way yet.
        var time = new ManualTimeProvider(At.AddYears(-27));
        await using var one = fixture.BuildServices(time);
        await using var two = fixture.BuildServices(time);
        var stores = new CardMoneyStores(one);
        var parts = new List<SendBack>();
        for (var number = 0; number < 6; number++)
        {
            var whose = await OpenAsync(stores);
            await AddAsync(stores, whose, time.GetUtcNow());
            parts.AddRange(await TakeOutAsync(stores, await OfferAsync(stores, whose, at: time.GetUtcNow()), time.GetUtcNow()));
        }

        time.Advance(TimeSpan.FromMinutes(10));
        var sweeps = await Task.WhenAll(new[] { one, two }.Select(copy => copy.GetRequiredService<SendBackService>().SweepAsync(None)));

        Assert.Equal((6, 0), (sweeps.Sum(sweep => sweep.Returned), sweeps.Sum(sweep => sweep.Failed)));
        foreach (var part in parts)
        {
            var arrived = (await stores.SendBacks.FindAsync(part.SendBackId, None))!;
            Assert.Equal((SendBackStatus.Returned, 3, time.GetUtcNow()), (arrived.Status, arrived.Version, arrived.Since));
            Assert.Single(await stores.Ledger.ListAsync(part.SendBackId, None));
        }
    }

    private static CardCharge ChargeOf(TopUp topUp) =>
        new(topUp.TopUpId, topUp.Card!.Instrument, topUp.Card.RailReference!, topUp.Cost.Amount, topUp.Cost.Charged);

    /// <summary>What a card put into this wallet: 5,000 rupees for dollars, unless something else is said.</summary>
    private static async Task<TopUp> AddAsync(
        CardMoneyStores stores, Guid walletId, DateTimeOffset at, decimal amount = 5_000m, Asset? currency = null, PaymentInstrument? card = null)
    {
        var cost = currency == Yen ? Cost(Yen, 0.55432109m, 0.5487m, amount) : Cost(Dollar, 84.74576271m, 83.8983m, amount);
        var offer = await stores.TopUps.OfferAsync(TopUp.Offer(walletId, cost, at, TimeSpan.FromMinutes(10)), None);
        var started = await stores.TopUps.SaveAsync(offer.PayWith(card ?? Visa, at, TimeSpan.FromMinutes(10)), null, None);
        return await PutInAsync(stores, await TakeAsync(stores, started));
    }

    /// <summary>What is offered to somebody who has as much as this, or all that is in their wallet.</summary>
    private static async Task<IReadOnlyList<SendBack>> OfferAsync(
        CardMoneyStores stores, Guid walletId, decimal? left = null, SendBackRate? dollar = null, DateTimeOffset? at = null)
    {
        var all = left is null ? (await BalanceAsync(stores, walletId)).Amount : Rupees(left.Value);
        var rates = new Dictionary<AssetId, SendBackRate>(Rates) { [Dollar.Id] = dollar ?? Rates[Dollar.Id] };
        var charges = await stores.SendBacks.ListChargesAsync(walletId, None);
        return await stores.SendBacks.OfferAsync(SendBack.Offer(walletId, all, charges, rates, at ?? At.AddHours(1), TimeSpan.FromMinutes(10)), None);
    }

    /// <summary>What the gateway saves when somebody agrees to all of this.</summary>
    private static List<MoneyTakenOut> Agree(WalletBalance balance, IReadOnlyList<SendBack> offer, DateTimeOffset? at = null)
    {
        var parts = new List<MoneyTakenOut>();
        foreach (var part in offer)
        {
            var now = at ?? part.OfferedAt.AddMinutes(1);
            var movement = balance.SendBack(part.Cost.Amount, part.Card.Label, Guid.NewGuid().ToString("N"), now);
            var returning = part.TakeOut(movement.MovementId, now);
            parts.Add(new MoneyTakenOut(returning, movement, WalletPostings.For(balance, movement, returning)));
        }

        return parts;
    }

    private static async Task<IReadOnlyList<SendBack>> TakeOutAsync(CardMoneyStores stores, IReadOnlyList<SendBack> offer, DateTimeOffset? at = null)
    {
        var balance = await BalanceAsync(stores, offer[0].WalletId);
        return await stores.SendBacks.SaveTakenOutAsync(balance, Agree(balance, offer, at), None);
    }

    private static Task<SendBack> ReturnAsync(CardMoneyStores stores, SendBack part) =>
        stores.SendBacks.SaveReturnedAsync(part.GiveBack(part.Since), WalletPostings.CardReturned(Issuer, part, part.Since, part.Since), None);

    private CardMoneyStores Of(string kind) => CardMoneyStores.Of(kind, fixture);
}
