using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The in-memory wallet store keeps the promises the database keeps: a movement is saved with its balance and its entry in the books or not
/// at all, only over the balance it was made from, and once for a request; and what it gives out can be changed without changing what it keeps.
/// </summary>
public sealed class InMemoryWalletStoreTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset At = Fixtures.Start;
    private readonly InMemoryLedgerStore _ledger = new();
    private readonly InMemoryWalletStore _store;

    public InMemoryWalletStoreTests() => _store = new InMemoryWalletStore(_ledger);

    [Fact]
    public async Task AWallet_IsKeptWithItsBalances_InTheOrderOfTheirCodes()
    {
        var wallet = await OpenAsync(Fixtures.Usd, Fixtures.Inr);

        Assert.Equal(wallet, await _store.FindAsync(wallet.WalletId, None));
        var balances = await _store.ListBalancesAsync(wallet.WalletId, None);
        Assert.Equal([(Money.Zero(Fixtures.Inr), 0, 1), (Money.Zero(Fixtures.Usd), 0, 1)], balances.Select(balance => (balance.Amount, balance.MovementCount, balance.Version)));
        Assert.All(balances, balance => Assert.Equal((wallet.WalletId, "test-issuer"), (balance.WalletId, balance.Issuer)));

        balances[0].Add(Inr(5), Inr(10), "Test money", "request-1", At); // a balance that was given out is a copy
        Assert.Equal(Inr(0), (await BalanceAsync(wallet)).Amount);
        Assert.Null(await _store.FindAsync(Guid.NewGuid(), None));
        Assert.Empty(await _store.ListBalancesAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task ABalanceThatWasSaved_CanBeUsedOn_WithoutChangingWhatIsKept()
    {
        var wallet = new PersonalWallet(Guid.NewGuid(), "Test visitor 0001", At);
        var balance = WalletBalance.Open(wallet.WalletId, "test-issuer", Fixtures.Inr);
        await _store.AddAsync(
            wallet, [balance], new WalletSession(Guid.NewGuid(), TokenOf(wallet), wallet.WalletId, At, At.AddDays(30), EndedAt: null), None);

        balance.Add(Inr(5m), Inr(10m), "Test money", "request-1", At); // not saved

        Assert.Equal(1, balance.Version); // the store counted the first time it was saved
        var stored = await BalanceAsync(wallet);
        Assert.Equal((Inr(0m), 0, 1), (stored.Amount, stored.MovementCount, stored.Version));
    }

    [Fact]
    public async Task AMovement_IsSavedWithItsBalanceAndItsEntry()
    {
        var wallet = await OpenAsync(Fixtures.Inr);
        var balance = await BalanceAsync(wallet);

        var (movement, entry) = await AddAsync(balance, 100m, "request-1");

        Assert.Equal(2, balance.Version); // it can be used for the next movement
        var stored = await BalanceAsync(wallet);
        Assert.Equal((Inr(100m), 1, 2), (stored.Amount, stored.MovementCount, stored.Version));
        Assert.Equal(movement, await _store.FindMovementAsync(wallet.WalletId, "request-1", None));
        Assert.Equal([entry.EntryId], (await _ledger.ListAsync(movement.MovementId, None)).Select(saved => saved.EntryId));

        balance.Add(Inr(1m), Inr(1_000m), "Test money", "request-2", At); // not saved
        Assert.Equal(Inr(100m), (await BalanceAsync(wallet)).Amount);
    }

    [Fact]
    public async Task AMovementMadeFromAnOlderBalance_ChangesNothing()
    {
        var wallet = await OpenAsync(Fixtures.Inr);
        var older = await BalanceAsync(wallet);
        var (first, _) = await AddAsync(await BalanceAsync(wallet), 100m, "request-1");

        await Assert.ThrowsAsync<WalletConcurrencyException>(() => AddAsync(older, 50m, "request-2"));

        var stored = await BalanceAsync(wallet);
        Assert.Equal((Inr(100m), 1, 2), (stored.Amount, stored.MovementCount, stored.Version));
        Assert.Equal([first], await _store.ListMovementsAsync(wallet.WalletId, Fixtures.Inr.Id, null, 10, None));
        Assert.Null(await _store.FindMovementAsync(wallet.WalletId, "request-2", None));
        Assert.Single(await _ledger.ListAsync(null, None));

        var nobodys = WalletBalance.Open(Guid.NewGuid(), "test-issuer", Fixtures.Inr);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => AddAsync(nobodys, 50m, "request-3"));
    }

    [Fact]
    public async Task ARequest_MakesOneMovementOfAWallet_WhicheverBalanceItWasFor()
    {
        var wallet = await OpenAsync(Fixtures.Inr, Fixtures.Usd);
        var another = await OpenAsync(Fixtures.Inr);
        var (first, _) = await AddAsync(await BalanceAsync(wallet), 100m, "request-1");

        var dollars = (await _store.ListBalancesAsync(wallet.WalletId, None))[1];
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => AddAsync(dollars, 5m, "request-1"));
        Assert.Equal(Money.Zero(Fixtures.Usd), (await _store.ListBalancesAsync(wallet.WalletId, None))[1].Amount);
        Assert.Single(await _ledger.ListAsync(null, None));

        var (others, _) = await AddAsync(await BalanceAsync(another), 7m, "request-1"); // somebody else's request is another one
        Assert.Equal(first, await _store.FindMovementAsync(wallet.WalletId, "request-1", None));
        Assert.Equal(others, await _store.FindMovementAsync(another.WalletId, "request-1", None));
        Assert.Null(await _store.FindMovementAsync(wallet.WalletId, "REQUEST-1", None));
    }

    [Fact]
    public async Task Movements_AreListedLatestFirst_OnePageAfterAnother()
    {
        var wallet = await OpenAsync(Fixtures.Inr, Fixtures.Usd);
        var another = await OpenAsync(Fixtures.Inr);
        await AddAsync(await BalanceAsync(another), 7m, "request-1");
        await AddAsync((await _store.ListBalancesAsync(wallet.WalletId, None))[1], 7m, "request-usd");
        var balance = await BalanceAsync(wallet);
        for (var request = 1; request <= 5; request++)
        {
            await AddAsync(balance, request, $"request-{request}");
        }

        Assert.Equal([5, 4, 3, 2, 1], await NumbersAsync(before: null, limit: 10));
        Assert.Equal([5, 4], await NumbersAsync(before: null, limit: 2));
        Assert.Equal([3, 2], await NumbersAsync(before: 4, limit: 2));
        Assert.Equal([1], await NumbersAsync(before: 2, limit: 2));
        Assert.Empty(await NumbersAsync(before: 1, limit: 2));

        async Task<IEnumerable<int>> NumbersAsync(int? before, int limit)
        {
            var movements = await _store.ListMovementsAsync(wallet.WalletId, Fixtures.Inr.Id, before, limit, None);
            Assert.All(movements, movement => Assert.Equal((wallet.WalletId, Inr(movement.Number)), (movement.WalletId, movement.Amount)));
            return movements.Select(movement => movement.Number);
        }
    }

    [Fact]
    public async Task ASession_IsFoundByTheHashOfItsToken_AndEndsOnce()
    {
        var wallet = await OpenAsync(Fixtures.Inr);
        var another = await OpenAsync(Fixtures.Inr);
        var session = (await _store.FindSessionAsync(TokenOf(wallet), None))!;
        Assert.Equal(new WalletSession(session.SessionId, TokenOf(wallet), wallet.WalletId, At, At.AddDays(30), null), session);
        Assert.Null(await _store.FindSessionAsync(new string('0', 64), None));

        await _store.EndSessionAsync(session.SessionId, At.AddDays(1), None);
        await _store.EndSessionAsync(session.SessionId, At.AddDays(2), None);

        Assert.Equal(session with { EndedAt = At.AddDays(1) }, await _store.FindSessionAsync(TokenOf(wallet), None));
        Assert.Null((await _store.FindSessionAsync(TokenOf(another), None))!.EndedAt);
    }

    [Fact]
    public async Task TheBooks_AreReadNextToEveryBalance_AndWhatBelongsToNoWalletIsShown()
    {
        var later = await OpenAsync(At.AddMinutes(1), Fixtures.Inr);
        var wallet = await OpenAsync(At, Fixtures.Inr, Fixtures.Usd);
        var balance = await BalanceAsync(wallet);
        await AddAsync(balance, 100m, "request-1");
        var paid = balance.Pay(Inr(40m), "Asha's Tea", "request-2", At);
        await _store.SaveMovementAsync(balance, paid, WalletPostings.For(balance, paid), None);
        await AddAsync((await _store.ListBalancesAsync(wallet.WalletId, None))[1], 3m, "request-3");

        var lines = await _store.ReadBooksAsync(None);
        Assert.Equal(
            [
                new WalletBooksLine(wallet.WalletId, Fixtures.Inr.Id, 60m, 60m),
                new WalletBooksLine(wallet.WalletId, Fixtures.Usd.Id, 3m, 3m),
                new WalletBooksLine(later.WalletId, Fixtures.Inr.Id, 0m, 0m),
            ],
            lines);
        Assert.All(lines, line => Assert.True(line.AddsUp));

        // The database refuses what follows. Here it says what staff would be shown.
        await _ledger.AppendAsync(Entry(paid.MovementId, 1m), None);
        await _ledger.AppendAsync(Entry(Guid.NewGuid(), 5m), None);
        await _ledger.AppendAsync(Entry(null, 2m), None);
        lines = await _store.ReadBooksAsync(None);
        Assert.Equal([new WalletBooksLine(wallet.WalletId, Fixtures.Inr.Id, 60m, 61m), new WalletBooksLine(null, Fixtures.Inr.Id, 0m, 7m)], lines.Where(line => !line.AddsUp));
        Assert.Null(lines[^1].WalletId);

        // What belongs to no wallet and comes to nothing is not worth a line.
        await _ledger.AppendAsync(
            new JournalEntryBuilder()
                .Debit(LedgerAccount.WalletBalances(Fixtures.Inr.Id), Inr(7m))
                .Credit(LedgerAccount.WalletFunds("test-issuer", Fixtures.Inr.Id), Inr(7m))
                .Build("TEST", null, At),
            None);
        Assert.DoesNotContain(await _store.ReadBooksAsync(None), line => line.WalletId is null);
    }

    private static JournalEntry Entry(Guid? movement, decimal amount) =>
        new JournalEntryBuilder()
            .Debit(LedgerAccount.WalletFunds("test-issuer", Fixtures.Inr.Id), Inr(amount))
            .Credit(LedgerAccount.WalletBalances(Fixtures.Inr.Id), Inr(amount))
            .Build("TEST", movement, At);

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static string TokenOf(PersonalWallet wallet) => wallet.WalletId.ToString("N") + new string('a', 32);

    private Task<PersonalWallet> OpenAsync(params Asset[] currencies) => OpenAsync(At, currencies);

    private async Task<PersonalWallet> OpenAsync(DateTimeOffset at, params Asset[] currencies)
    {
        var wallet = new PersonalWallet(Guid.NewGuid(), "Test visitor 0001", at);
        await _store.AddAsync(
            wallet,
            [.. currencies.Select(currency => WalletBalance.Open(wallet.WalletId, "test-issuer", currency))],
            new WalletSession(Guid.NewGuid(), TokenOf(wallet), wallet.WalletId, at, at.AddDays(30), EndedAt: null),
            None);
        return wallet;
    }

    /// <summary>The wallet's first balance, as it is kept.</summary>
    private async Task<WalletBalance> BalanceAsync(PersonalWallet wallet) => (await _store.ListBalancesAsync(wallet.WalletId, None))[0];

    private async Task<(WalletMovement Movement, JournalEntry Entry)> AddAsync(WalletBalance balance, decimal amount, string request)
    {
        var currency = balance.Amount.Asset;
        var movement = balance.Add(new Money(amount, currency), new Money(1_000m, currency), "Test money", request, At);
        var entry = WalletPostings.For(balance, movement);
        await _store.SaveMovementAsync(balance, movement, entry, None);
        return (movement, entry);
    }
}
