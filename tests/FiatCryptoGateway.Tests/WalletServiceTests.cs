using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Showing a wallet, paying once for each request and only while money may move, the statement, and what staff check.</summary>
public sealed class WalletServiceTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly InMemoryLedgerStore _ledger = new();
    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly WalletOptions _options = new();
    private readonly InMemoryWalletStore _kept;
    private readonly BusyWalletStore _store;
    private readonly InMemoryWalletHolderStore _holders;
    private readonly WalletService _wallets;

    public WalletServiceTests()
    {
        _kept = new InMemoryWalletStore(_ledger);
        _holders = new InMemoryWalletHolderStore(_kept);
        _store = new BusyWalletStore(_kept);
        _wallets = new WalletService(_store, _holders, Fixtures.Catalog, Options.Create(_options), _time);
    }

    [Fact]
    public async Task AWallet_IsShownWithWhatIsInIt_WhatItMayHold_AndWhoseItIs()
    {
        var maya = await SignUpAsync();
        await OpenAsync();

        var (wallet, balances, most, holder) = await _wallets.GetAsync(maya.WalletId, None);

        Assert.Equal(new PersonalWallet(maya.WalletId, Fixtures.Start), wallet);
        var balance = Assert.Single(balances);
        Assert.Equal((maya.WalletId, "test-issuer", Inr(0), 0), (balance.WalletId, balance.Issuer, balance.Amount, balance.MovementCount));
        Assert.Equal(Inr(200_000m), most);
        Assert.Equal((maya.WalletId, maya.SignIn), (holder.WalletId, holder.SignIn));
        Assert.Equal("NOT_FOUND", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => _wallets.GetAsync(Guid.NewGuid(), None))).Code);
    }

    [Fact]
    public async Task AWalletFromBeforePeopleSignedUp_OpensForNobody_ButStaffStillCountIt()
    {
        var wallet = await OpenAsync();
        await GiveAsync(wallet, 100m);
        var nobody = new InMemoryWalletHolderStore(new InMemoryWalletStore(_ledger));
        var wallets = new WalletService(_store, nobody, Fixtures.Catalog, Options.Create(_options), _time);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => wallets.GetAsync(wallet, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => wallets.PayAsync(wallet, 1m, "Asha's Tea", "request-1", None));

        var check = await wallets.CheckBooksAsync(None);
        Assert.Equal((1, true), (check.Wallets, check.AddUp));
        Assert.Equal([Inr(100m)], check.Held);
    }

    [Fact]
    public async Task AShop_IsPaid_AndThatIsInTheBooks()
    {
        var wallet = await OpenAsync();
        await GiveAsync(wallet, 15_000m);
        _time.Advance(TimeSpan.FromMinutes(3));

        var paid = await _wallets.PayAsync(wallet, 480.50m, "Asha's Tea", "request-2", None);

        Assert.Equal(
            (false, 2, WalletMovementKind.Payment, Inr(480.50m), Inr(14_519.50m), "Asha's Tea", "request-2", Fixtures.Start.AddMinutes(3)),
            (paid.MadeBefore, paid.Movement.Number, paid.Movement.Kind, paid.Movement.Amount, paid.Movement.BalanceAfter, paid.Movement.Description, paid.Movement.RequestId, paid.Movement.At));
        Assert.Equal(Inr(14_519.50m), await BalanceAsync(wallet));
        Assert.Equal(
            [("assets:wallet_funds:test-issuer", 14_519.50m), ("liabilities:wallet_balances", -14_519.50m)],
            LedgerBalances.Compute(await _ledger.ListAsync(null, None)).Select(account => (account.Account, account.DebitMinusCredit)));
    }

    [Fact]
    public async Task WhatTheRulesRefuse_ChangesNothing()
    {
        var wallet = await OpenAsync();
        await GiveAsync(wallet, 900m);

        await AssertRefusedAsync("NOT_ENOUGH_MONEY", () => _wallets.PayAsync(wallet, 900.01m, "Asha's Tea", "request-1", None));
        await AssertRefusedAsync("INVALID_AMOUNT", () => _wallets.PayAsync(wallet, 0m, "Asha's Tea", "request-2", None));
        await AssertRefusedAsync("AMOUNT_PRECISION", () => _wallets.PayAsync(wallet, 0.001m, "Asha's Tea", "request-3", None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _wallets.PayAsync(Guid.NewGuid(), 1m, "Asha's Tea", "request-4", None));

        Assert.Equal(Inr(900m), await BalanceAsync(wallet));
        Assert.Single(await _ledger.ListAsync(null, None));
        Assert.Equal(2, (await _wallets.PayAsync(wallet, 900m, "Asha's Tea", "request-1", None)).Movement.Number); // what was refused may be asked for again
    }

    [Fact]
    public async Task TheSameRequest_IsDoneOnce_AndAnsweredTheSameAgain()
    {
        var wallet = await OpenAsync();
        var given = await GiveAsync(wallet, 100m);
        var paid = await _wallets.PayAsync(wallet, 100m, "Asha's Tea", "request-1", None);
        _time.Advance(TimeSpan.FromHours(1));

        Assert.False(paid.MadeBefore);
        Assert.Equal(new WalletMovementMade(paid.Movement, MadeBefore: true), await _wallets.PayAsync(wallet, 100.00m, "Asha's Tea", "request-1", None)); // though nothing is left

        await AssertRefusedAsync("IDEMPOTENCY_KEY_REUSED", () => _wallets.PayAsync(wallet, 101m, "Asha's Tea", "request-1", None));
        await AssertRefusedAsync("IDEMPOTENCY_KEY_REUSED", () => _wallets.PayAsync(wallet, 100m, "Bazaar Books", "request-1", None));
        await AssertRefusedAsync("IDEMPOTENCY_KEY_REUSED", () => _wallets.PayAsync(wallet, 100m, "Test money", given.RequestId, None)); // that was money coming in
        Assert.Equal(2, (await _wallets.ListMovementsAsync(wallet, null, null, None)).Movements.Count);

        var another = await OpenAsync(); // somebody else's request is another one
        await GiveAsync(another, 100m);
        Assert.False((await _wallets.PayAsync(another, 100m, "Asha's Tea", "request-1", None)).MadeBefore);
    }

    [Fact]
    public async Task WhenAnotherPaymentIsFirst_ThisOneIsMadeFromWhatIsLeft()
    {
        var wallet = await OpenAsync();
        await GiveAsync(wallet, 100m);

        _store.BeforeNextSave = () => _wallets.PayAsync(wallet, 30m, "Bazaar Books", "request-1", None);
        var paid = await _wallets.PayAsync(wallet, 70m, "Asha's Tea", "request-2", None);
        Assert.Equal((3, Inr(0)), (paid.Movement.Number, paid.Movement.BalanceAfter));

        await GiveAsync(wallet, 100m);
        _store.BeforeNextSave = () => _wallets.PayAsync(wallet, 30.01m, "Bazaar Books", "request-3", None);
        await AssertRefusedAsync("NOT_ENOUGH_MONEY", () => _wallets.PayAsync(wallet, 70m, "Asha's Tea", "request-4", None));
        Assert.Equal(Inr(69.99m), await BalanceAsync(wallet));
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);
    }

    [Fact]
    public async Task WhenTheSameRequestIsFirst_ItIsNotDoneAgain()
    {
        var wallet = await OpenAsync();
        await GiveAsync(wallet, 100m);

        WalletMovementMade? first = null;
        _store.BeforeNextSave = async () => first = await _wallets.PayAsync(wallet, 30m, "Asha's Tea", "request-2", None);
        var second = await _wallets.PayAsync(wallet, 30m, "Asha's Tea", "request-2", None);

        Assert.Equal((false, true), (first!.MadeBefore, second.MadeBefore));
        Assert.Equal(first.Movement, second.Movement);
        Assert.Equal(Inr(70m), await BalanceAsync(wallet));
    }

    [Fact]
    public async Task SomebodysMoney_MovesOnlyWhileTheirPapersAreApproved_AndNothingIsFrozen()
    {
        var maya = await SignUpAsync();
        await AssertNothingMovesAsync(maya.WalletId, "PAPERS_NOT_APPROVED");

        await ChangeAsync(maya, holder => holder.Approve(_time.GetUtcNow(), ReportFor(days: 3)));
        await GiveAsync(maya.WalletId, 100m);
        await _wallets.PayAsync(maya.WalletId, 40m, "Asha's Tea", "request-2", None);

        await ChangeAsync(maya, holder => holder.Freeze(_time.GetUtcNow()));
        await AssertNothingMovesAsync(maya.WalletId, "WALLET_FROZEN");
        await ChangeAsync(maya, holder => holder.LiftFreeze(_time.GetUtcNow()));
        await _wallets.PayAsync(maya.WalletId, 10m, "Asha's Tea", "request-3", None);
        await ChangeAsync(maya, holder => holder.FreezeByStaff("asha", "Reported stolen", _time.GetUtcNow()));
        await AssertNothingMovesAsync(maya.WalletId, "WALLET_FROZEN");
        await ChangeAsync(maya, holder => holder.LiftFreezeByStaff("asha", "Found again", _time.GetUtcNow()));

        _time.Advance(TimeSpan.FromDays(4));
        await AssertNothingMovesAsync(maya.WalletId, "VISA_OVER");
        _time.Advance(TimeSpan.FromDays(-4));
        await ChangeAsync(maya, holder => holder.RevokeApproval(holder.LatestPapers!.CheckId, "asha", "Learned more", _time.GetUtcNow()));
        await AssertNothingMovesAsync(maya.WalletId, "PAPERS_NOT_APPROVED");

        Assert.Equal(Inr(50m), await BalanceAsync(maya.WalletId));
        Assert.True((await _wallets.CheckBooksAsync(None)).AddUp);
    }

    [Fact]
    public async Task WhatWasPaidBeforeTheFreeze_IsAnsweredTheSameAfterIt()
    {
        var maya = await SignUpAsync();
        await ChangeAsync(maya, holder => holder.Approve(_time.GetUtcNow(), ReportFor(days: 3)));
        await GiveAsync(maya.WalletId, 100m);
        var paid = await _wallets.PayAsync(maya.WalletId, 30m, "Asha's Tea", "request-1", None);
        await ChangeAsync(maya, holder => holder.Freeze(_time.GetUtcNow()));

        Assert.Equal(new WalletMovementMade(paid.Movement, MadeBefore: true), await _wallets.PayAsync(maya.WalletId, 30m, "Asha's Tea", "request-1", None));
        await AssertRefusedAsync("IDEMPOTENCY_KEY_REUSED", () => _wallets.PayAsync(maya.WalletId, 31m, "Asha's Tea", "request-1", None));
    }

    [Fact]
    public async Task AFreezeThatComesBetweenLookingAndSaving_StopsThePayment()
    {
        var maya = await SignUpAsync();
        await ChangeAsync(maya, holder => holder.Approve(_time.GetUtcNow(), ReportFor(days: 3)));
        await GiveAsync(maya.WalletId, 100m);

        _store.BeforeNextSave = () => ChangeAsync(maya, holder => holder.Freeze(_time.GetUtcNow()));
        await AssertRefusedAsync("WALLET_FROZEN", () => _wallets.PayAsync(maya.WalletId, 70m, "Asha's Tea", "request-1", None));

        Assert.Equal(Inr(100m), await BalanceAsync(maya.WalletId));
        Assert.Equal(1, _store.Saves);
    }

    [Fact]
    public async Task AWalletThatNeverStandsStill_IsGivenUp()
    {
        var wallet = await OpenAsync();
        await GiveAsync(wallet, 100m);
        _store.AlwaysBusy = true;
        await AssertRefusedAsync("WALLET_BUSY", () => _wallets.PayAsync(wallet, 1m, "Asha's Tea", "request-1", None));
        Assert.Equal(20, _store.Saves);
        _store.AlwaysBusy = false;
        Assert.False((await _wallets.PayAsync(wallet, 1m, "Asha's Tea", "request-1", None)).MadeBefore); // nothing had been done
    }

    [Fact]
    public async Task TheStatement_ComesInPages_TheLatestFirst()
    {
        var wallet = await OpenAsync();
        for (var number = 1; number <= 45; number++)
        {
            await GiveAsync(wallet, number);
        }

        var first = await _wallets.ListMovementsAsync(wallet, before: null, limit: null, None);
        Assert.Equal(Enumerable.Range(26, 20).Reverse(), first.Movements.Select(movement => movement.Number));
        var second = await _wallets.ListMovementsAsync(wallet, first.Next, limit: null, None);
        Assert.Equal(Enumerable.Range(6, 20).Reverse(), second.Movements.Select(movement => movement.Number));
        var last = await _wallets.ListMovementsAsync(wallet, second.Next, limit: null, None);
        Assert.Equal(Enumerable.Range(1, 5).Reverse(), last.Movements.Select(movement => movement.Number));
        Assert.Null(last.Next);

        Assert.Equal((45, 1), ((await _wallets.ListMovementsAsync(wallet, null, 100, None)).Movements.Count, (await _wallets.ListMovementsAsync(wallet, null, 1, None)).Movements.Count));
        Assert.Null((await _wallets.ListMovementsAsync(wallet, null, 45, None)).Next); // exactly all of them
        Assert.Equal(2, (await _wallets.ListMovementsAsync(wallet, null, 44, None)).Next);
        await AssertRefusedAsync("INVALID_LIMIT", () => _wallets.ListMovementsAsync(wallet, null, 0, None));
        await AssertRefusedAsync("INVALID_LIMIT", () => _wallets.ListMovementsAsync(wallet, null, 101, None));
        await AssertRefusedAsync("INVALID_POSITION", () => _wallets.ListMovementsAsync(wallet, 0, null, None));
        Assert.Empty((await _wallets.ListMovementsAsync(wallet, 1, null, None)).Movements);
    }

    [Fact]
    public async Task Staff_SeeWhatTheWalletsHoldTogether_AndWhatDoesNotAddUp()
    {
        var none = await _wallets.CheckBooksAsync(None);
        Assert.Equal((0, true), (none.Wallets, none.AddUp));
        Assert.Empty(none.Held);

        var wallet = await OpenAsync();
        var another = await OpenAsync();
        await OpenAsync();
        await GiveAsync(wallet, 100m);
        var given = await GiveAsync(another, 50m);
        var check = await _wallets.CheckBooksAsync(None);
        Assert.Equal((3, true), (check.Wallets, check.AddUp));
        Assert.Equal([Inr(150m)], check.Held);

        await _ledger.AppendAsync(
            new JournalEntryBuilder()
                .Debit(LedgerAccount.WalletFunds("test-issuer", Fixtures.Inr.Id), Inr(5m))
                .Credit(LedgerAccount.WalletBalances(Fixtures.Inr.Id), Inr(5m))
                .Build("TEST", null, _time.GetUtcNow()),
            None);
        check = await _wallets.CheckBooksAsync(None);
        Assert.Equal((3, false), (check.Wallets, check.AddUp));
        Assert.Equal([Inr(150m)], check.Held);
        Assert.Equal([new WalletBooksLine(null, Fixtures.Inr.Id, 0m, 5m)], check.Differences);

        // And when the books say more about one wallet than is in it, what is held is still what the wallets say.
        await _ledger.AppendAsync(
            new JournalEntryBuilder()
                .Debit(LedgerAccount.WalletFunds("test-issuer", Fixtures.Inr.Id), Inr(7m))
                .Credit(LedgerAccount.WalletBalances(Fixtures.Inr.Id), Inr(7m))
                .Build("TEST", given.MovementId, _time.GetUtcNow()),
            None);
        check = await _wallets.CheckBooksAsync(None);
        Assert.Equal([Inr(150m)], check.Held);
        Assert.Equal([new WalletBooksLine(another, Fixtures.Inr.Id, 50m, 57m), new WalletBooksLine(null, Fixtures.Inr.Id, 0m, 5m)], check.Differences);
    }

    [Theory]
    [InlineData("INR", 200_000, 30, null)]
    [InlineData("SGD", 5_000, 1, null)]
    [InlineData("INR", 500, 1000, null)]
    [InlineData("", 200_000, 30, "Currency must be a currency")]
    [InlineData("inr", 200_000, 30, "Currency must be a currency")]
    [InlineData("XXX", 200_000, 30, "Currency must be a currency")]
    [InlineData("USDC", 200_000, 30, "Currency must be a currency")]
    [InlineData("INR", 0, 30, "MostItMayHold must be more than 0")]
    [InlineData("INR", -1, 30, "MostItMayHold must be more than 0")]
    [InlineData("INR", 0.001, 30, "MostItMayHold must be more than 0")]
    [InlineData("INR", 200_000, 0, "SandboxRequestsPerMinute must be from 1 to 1000")]
    [InlineData("INR", 200_000, 1001, "SandboxRequestsPerMinute must be from 1 to 1000")]
    public void Settings_AreCheckedWhenTheGatewayStarts(string currency, double most, int requests, string? problem)
    {
        var options = new WalletOptions { Currency = currency, MostItMayHold = (decimal)most, SandboxRequestsPerMinute = requests };

        var result = new WalletOptionsValidator(Fixtures.Catalog).Validate(null, options);

        Assert.Equal(problem is null, result.Succeeded);
        if (problem is not null)
        {
            Assert.Contains($"Gateway:Wallet:{problem}", Assert.Single(result.Failures!), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheSettingsForAddingMoneyByCard_AreCheckedToo()
    {
        AssertProblem(null, options => options.CardCurrencies = " JPY , USD ");
        AssertProblem(null, options => (options.LeastAddedAtOnce, options.MostAddedInAMonth, options.MostItMayHold) = (500.50m, 500.50m, 500.50m));
        AssertProblem(null, options => options.RefusedCardCountries = string.Empty);
        AssertProblem(null, options => (options.FeeBasisPoints, options.ExchangeMarginBasisPoints, options.OfferMinutes, options.MostCardTriesInADay) = (0, 0, 1, 1));
        AssertProblem(null, options => (options.FeeBasisPoints, options.ExchangeMarginBasisPoints, options.OfferMinutes, options.MostCardTriesInADay) = (2_000, 2_000, 60, 100));

        foreach (var currencies in new[] { "", " , ", "usd", "USD,XXX", "USD,USDC", "USD;GBP" })
        {
            AssertProblem("CardCurrencies must be currencies the gateway supports", options => options.CardCurrencies = currencies);
        }

        foreach (var countries in new[] { "in", "IND", "IN,I", "I1" })
        {
            AssertProblem("RefusedCardCountries must be ISO 3166 two-letter codes", options => options.RefusedCardCountries = countries);
        }

        foreach (var least in new[] { 0m, -1m, 0.001m, 200_000.01m })
        {
            AssertProblem("LeastAddedAtOnce must be more than 0 and no more than", options => options.LeastAddedAtOnce = least);
        }

        AssertProblem("LeastAddedAtOnce must be more than 0 and no more than", options => options.MostItMayHold = 499.99m);
        AssertProblem("LeastAddedAtOnce must be more than 0 and no more than", options => options.MostAddedInAMonth = 499.99m);
        AssertProblem("LeastAddedAtOnce must be more than 0 and no more than", options => options.MostAddedInAMonth = 600.001m);
        AssertProblem("FeeBasisPoints must be from 0 to 2000", options => options.FeeBasisPoints = -1);
        AssertProblem("FeeBasisPoints must be from 0 to 2000", options => options.FeeBasisPoints = 2_001);
        AssertProblem("ExchangeMarginBasisPoints must be from 0 to 2000", options => options.ExchangeMarginBasisPoints = -1);
        AssertProblem("ExchangeMarginBasisPoints must be from 0 to 2000", options => options.ExchangeMarginBasisPoints = 2_001);
        AssertProblem("OfferMinutes must be from 1 to 60", options => options.OfferMinutes = 0);
        AssertProblem("OfferMinutes must be from 1 to 60", options => options.OfferMinutes = 61);
        AssertProblem("MostCardTriesInADay must be from 1 to 100", options => options.MostCardTriesInADay = 0);
        AssertProblem("MostCardTriesInADay must be from 1 to 100", options => options.MostCardTriesInADay = 101);
    }

    [Fact]
    public void TheUsualSettings_AreTheOnesTheDocumentsName()
    {
        var usual = new WalletOptions();

        Assert.Equal(("INR", 200_000m, 30), (usual.Currency, usual.MostItMayHold, usual.SandboxRequestsPerMinute));
        Assert.Equal(("USD,GBP,EUR,AUD,CAD", "IN", 100, 200), (usual.CardCurrencies, usual.RefusedCardCountries, usual.ExchangeMarginBasisPoints, usual.FeeBasisPoints));
        Assert.Equal((500m, 200_000m, 10, 10), (usual.LeastAddedAtOnce, usual.MostAddedInAMonth, usual.OfferMinutes, usual.MostCardTriesInADay));
        Assert.True(new WalletOptionsValidator(Fixtures.Catalog).Validate(null, usual).Succeeded);
    }

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static void AssertProblem(string? problem, Action<WalletOptions> change)
    {
        var options = new WalletOptions();
        change(options);
        var result = new WalletOptionsValidator(Fixtures.Catalog).Validate(null, options);
        Assert.Equal(problem is null, result.Succeeded);
        if (problem is not null)
        {
            Assert.StartsWith($"Gateway:Wallet:{problem}", Assert.Single(result.Failures!), StringComparison.Ordinal);
        }
    }

    private static async Task AssertRefusedAsync(string code, Func<Task> attempt) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<GatewayRuleException>(attempt)).Code);

    private PersonReport ReportFor(int days) =>
        TestPeople.Report() with { VisaUntil = DaysInIndia.Of(_time.GetUtcNow()).AddDays(days) };

    /// <summary>The wallet of somebody whose papers are approved, another person each time.</summary>
    private async Task<Guid> OpenAsync() => (await _holders.OpenApprovedAsync(_time.GetUtcNow(), Fixtures.Inr)).WalletId;

    private async Task<WalletHolder> SignUpAsync()
    {
        var maya = TestPeople.Maya(_time.GetUtcNow());
        var wallet = new PersonalWallet(maya.WalletId, _time.GetUtcNow());
        Assert.True(await _holders.AddAsync(maya, wallet, [WalletBalance.Open(maya.WalletId, "test-issuer", Fixtures.Inr)], None));
        return maya;
    }

    private async Task ChangeAsync(WalletHolder holder, Action<WalletHolder> change)
    {
        change(holder);
        Assert.Null(await _holders.SaveAsync(holder, None));
    }

    private Task<WalletMovement> GiveAsync(Guid wallet, decimal amount) => _kept.GiveAsync(wallet, Inr(amount), _time.GetUtcNow());

    private Task AssertNothingMovesAsync(Guid wallet, string code) =>
        AssertRefusedAsync(code, () => _wallets.PayAsync(wallet, 1m, "Asha's Tea", "request-9", None));

    private async Task<Money> BalanceAsync(Guid wallet) => Assert.Single((await _wallets.GetAsync(wallet, None)).Balances).Amount;

    /// <summary>A store in which something else can be saved first, at the worst moment.</summary>
    private sealed class BusyWalletStore(IWalletStore store) : IWalletStore
    {
        public Func<Task>? BeforeNextSave { get; set; }

        public bool AlwaysBusy { get; set; }

        public int Saves { get; private set; }

        public async Task SaveMovementAsync(WalletBalance balance, WalletMovement movement, JournalEntry entry, CancellationToken cancellationToken)
        {
            Saves++;
            if (AlwaysBusy)
            {
                throw new WalletConcurrencyException();
            }

            if (BeforeNextSave is { } first)
            {
                BeforeNextSave = null;
                await first();
            }

            await store.SaveMovementAsync(balance, movement, entry, cancellationToken);
        }

        public Task<PersonalWallet?> FindAsync(Guid walletId, CancellationToken cancellationToken) => store.FindAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<WalletBalance>> ListBalancesAsync(Guid walletId, CancellationToken cancellationToken) =>
            store.ListBalancesAsync(walletId, cancellationToken);

        public Task<WalletMovement?> FindMovementAsync(Guid walletId, string requestId, CancellationToken cancellationToken) =>
            store.FindMovementAsync(walletId, requestId, cancellationToken);

        public Task<IReadOnlyList<WalletMovement>> ListMovementsAsync(
            Guid walletId, AssetId currency, int? before, int limit, CancellationToken cancellationToken) =>
            store.ListMovementsAsync(walletId, currency, before, limit, cancellationToken);

        public Task<IReadOnlyList<WalletBooksLine>> ReadBooksAsync(CancellationToken cancellationToken) => store.ReadBooksAsync(cancellationToken);
    }
}
