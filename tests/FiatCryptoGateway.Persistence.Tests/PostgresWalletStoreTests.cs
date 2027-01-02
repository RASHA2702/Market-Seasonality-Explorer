using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// People's wallets on the real database: a movement is saved with its balance and its entry in the books or not at all, only over the balance
/// it was made from, and once for a request, also when several copies of the gateway are asked at the same moment.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresWalletStoreTests(PostgresFixture fixture)
{
    private const string Issuer = "test-issuer";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly AssetCatalog Catalog = SandboxAssets.CreateCatalog();
    private static readonly Asset Rupee = Catalog.Get(AssetId.Fiat("INR"));
    private static readonly Asset Dollar = Catalog.Get(AssetId.Fiat("USD"));
    private static readonly DateTimeOffset At = new(2061, 3, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly string PasswordHash = PasswordHashing.Hash("monsoon in the western ghats");

    [Fact]
    public async Task AWallet_IsKeptWhole_AndReadByAnotherCopyOfTheGateway()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        await using var another = fixture.BuildServices(TimeProvider.System);
        var at = At.AddTicks(1_234_560); // as fine as the database keeps a time

        var wallet = await OpenAsync(services, at.ToOffset(TimeSpan.FromHours(5.5)), Dollar, Rupee);

        var store = Store(another);
        Assert.Equal(wallet with { OpenedAt = at }, await store.FindAsync(wallet.WalletId, None));
        var kept = await store.ListBalancesAsync(wallet.WalletId, None);
        Assert.Equal([(Money.Zero(Rupee), 0, 1), (Money.Zero(Dollar), 0, 1)], kept.Select(balance => (balance.Amount, balance.MovementCount, balance.Version)));
        Assert.All(kept, balance => Assert.Equal((wallet.WalletId, Issuer), (balance.WalletId, balance.Issuer)));
        Assert.Null(await store.FindAsync(Guid.NewGuid(), None));
        Assert.Empty(await store.ListBalancesAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task AMovement_IsSavedWithItsBalanceAndItsEntry()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var wallet = await OpenAsync(services, Rupee);
        var given = await GiveAsync(services, wallet, 15_000m);
        var balance = await BalanceAsync(store, wallet);

        var paid = balance.Pay(new Money(480.50m, Rupee), "Asha's Tea – Fort", "request-1", At.AddMinutes(1).ToOffset(TimeSpan.FromHours(5.5)));
        await store.SaveMovementAsync(balance, paid, WalletPostings.For(balance, paid), None);

        Assert.Equal(3, balance.Version); // it can be used for the next movement
        var kept = await BalanceAsync(store, wallet);
        Assert.Equal((new Money(14_519.50m, Rupee), 2, 3), (kept.Amount, kept.MovementCount, kept.Version));
        Assert.Equal(given, await store.FindMovementAsync(wallet.WalletId, given.RequestId, None));
        Assert.Equal(paid with { At = At.AddMinutes(1) }, await store.FindMovementAsync(wallet.WalletId, "request-1", None));
        Assert.Null(await store.FindMovementAsync(wallet.WalletId, "REQUEST-1", None));

        var entry = Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(paid.MovementId, None));
        Assert.Equal(("WALLET_PAYMENT", new ExternalReference(Issuer, $"sbx_wm_{paid.MovementId:N}", new Money(480.50m, Rupee), At.AddMinutes(1))), (entry.Kind, entry.External));
        Assert.Equal(
            [("assets:wallet_funds:test-issuer", EntrySide.Credit, 480.50m), ("liabilities:wallet_balances", EntrySide.Debit, 480.50m)],
            entry.Lines.OrderBy(line => line.Account.Code, StringComparer.Ordinal).Select(line => (line.Account.Code, line.Side, line.Amount.Amount)));
        Assert.True((await LineAsync(store, wallet)).AddsUp);
    }

    [Fact]
    public async Task AMovementMadeFromAnOlderBalance_ChangesNothing()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var wallet = await OpenAsync(services, Rupee);
        var given = await GiveAsync(services, wallet, 100m);
        var older = await BalanceAsync(store, wallet);
        var first = await PayAsync(store, await BalanceAsync(store, wallet), 30m, "request-1");

        await Assert.ThrowsAsync<WalletConcurrencyException>(() => PayAsync(store, older, 50m, "request-2"));

        Assert.Equal(2, older.Version);
        var kept = await BalanceAsync(store, wallet);
        Assert.Equal((new Money(70m, Rupee), 2, 3), (kept.Amount, kept.MovementCount, kept.Version));
        Assert.Equal([first, given], await store.ListMovementsAsync(wallet.WalletId, Rupee.Id, null, 10, None));
        Assert.Equal(new WalletBooksLine(wallet.WalletId, Rupee.Id, 70m, 70m), await LineAsync(store, wallet));

        var nobodys = WalletBalance.Restore(Guid.NewGuid(), Issuer, new Money(100m, Rupee), movementCount: 1, version: 2);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => PayAsync(store, nobodys, 50m, "request-3"));
    }

    [Fact]
    public async Task ARequest_MakesOneMovementOfAWallet_WhicheverBalanceItWasFor()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var wallet = await OpenAsync(services, Rupee, Dollar);
        var another = await OpenAsync(services, Rupee);
        await GiveAsync(services, wallet, 100m);
        await GiveAsync(services, wallet, 5m, Dollar);
        await GiveAsync(services, another, 7m);
        var first = await PayAsync(store, await BalanceAsync(store, wallet), 100m, "request-1");
        var dollars = (await store.ListBalancesAsync(wallet.WalletId, None))[1];

        await Assert.ThrowsAsync<WalletConcurrencyException>(() => PayAsync(store, dollars, 5m, "request-1"));

        Assert.Equal((new Money(5m, Dollar), 2), ((await store.ListBalancesAsync(wallet.WalletId, None))[1].Amount, dollars.Version));
        var others = await PayAsync(store, await BalanceAsync(store, another), 7m, "request-1"); // somebody else's request is another one
        Assert.Equal(first, await store.FindMovementAsync(wallet.WalletId, "request-1", None));
        Assert.Equal(others, await store.FindMovementAsync(another.WalletId, "request-1", None));
    }

    [Fact]
    public async Task WhatTheDatabaseRefuses_IsNotTakenForAnotherMovement()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var wallet = await OpenAsync(services, Rupee);
        await GiveAsync(services, wallet, 100m);
        var balance = await BalanceAsync(store, wallet);
        var movement = balance.Pay(new Money(60m, Rupee), "Asha's Tea", "request-1", At);
        var less = movement with { Amount = new Money(59m, Rupee) };

        // The books would say 59 where the balance says 60.
        var refusal = await Assert.ThrowsAsync<PostgresException>(() => store.SaveMovementAsync(balance, movement, WalletPostings.For(balance, less), None));

        Assert.Equal("WA004", refusal.SqlState);
        await AssertNothingWasKeptAsync();

        // Money that no card paid for; a movement that cannot be right by itself; and one with an identifier that another movement already has.
        var untouched = await BalanceAsync(store, wallet);
        var fromNowhere = untouched.Add(new Money(100m, Rupee), new Money(200m, Rupee), "Test money", "request-1", At);
        refusal = await Assert.ThrowsAsync<PostgresException>(() => store.SaveMovementAsync(untouched, fromNowhere, WalletPostings.For(untouched, fromNowhere), None));
        Assert.Equal("WA012", refusal.SqlState);
        await AssertNothingWasKeptAsync();
        var nameless = movement with { Description = " " };
        refusal = await Assert.ThrowsAsync<PostgresException>(() => store.SaveMovementAsync(balance, nameless, WalletPostings.For(balance, nameless), None));
        Assert.Equal("23514", refusal.SqlState);
        await AssertNothingWasKeptAsync();
        var another = await OpenAsync(services, Rupee);
        await GiveAsync(services, another, 5m);
        var made = await PayAsync(store, await BalanceAsync(store, another), 5m, "request-1");
        var same = movement with { MovementId = made.MovementId };
        refusal = await Assert.ThrowsAsync<PostgresException>(() => store.SaveMovementAsync(balance, same, WalletPostings.For(balance, same), None));
        Assert.Equal("movement_pkey", refusal.ConstraintName);
        await AssertNothingWasKeptAsync();

        async Task AssertNothingWasKeptAsync()
        {
            Assert.Equal(2, balance.Version);
            var kept = await BalanceAsync(store, wallet);
            Assert.Equal((new Money(100m, Rupee), 1, 2), (kept.Amount, kept.MovementCount, kept.Version));
            Assert.Null(await store.FindMovementAsync(wallet.WalletId, "request-1", None));
        }
    }

    [Fact]
    public async Task Movements_AreListedLatestFirst_OnePageAfterAnother()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var wallet = await OpenAsync(services, Rupee, Dollar);
        var another = await OpenAsync(services, Rupee);
        await GiveAsync(services, another, 7m);
        await GiveAsync(services, wallet, 7m, Dollar);
        var made = new List<WalletMovement> { await GiveAsync(services, wallet, 10m) };
        var balance = await BalanceAsync(store, wallet);
        for (var request = 1; request <= 4; request++)
        {
            made.Insert(0, await PayAsync(store, balance, request, $"request-{request}"));
        }

        Assert.Equal(made, await PageAsync(before: null, limit: 10));
        Assert.Equal(made[..2], await PageAsync(before: null, limit: 2));
        Assert.Equal(made[2..4], await PageAsync(before: 4, limit: 2));
        Assert.Equal(made[4..], await PageAsync(before: 2, limit: 2));
        Assert.Empty(await PageAsync(before: 1, limit: 2));

        Task<IReadOnlyList<WalletMovement>> PageAsync(int? before, int limit) => store.ListMovementsAsync(wallet.WalletId, Rupee.Id, before, limit, None);
    }

    [Fact]
    public async Task AWalletFromBeforePeopleSignedUp_StaysInTheBooks_AndItsMoneyStaysWhereItIs()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var (id, movement, entry) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        // As an earlier version of the gateway left it: opened with one press, for nobody, with 100 rupees in it.
        await WithoutRulesAsync(
            $"""
            INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES ('{id}', '2026-12-28T10:00:00Z');
            INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version) VALUES ('{id}', 'INR', 'test-issuer', 100, 1, 2);
            INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
            VALUES ('{movement}', '{id}', 'INR', 1, 'MONEY_ADDED', 100, 100, 'Test money', 'request-1', '2026-12-28T10:00:00Z');
            INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at) VALUES ('{entry}', 'TEST', '{movement}', '2026-12-28T10:00:00Z');
            INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
            VALUES ('{entry}', 1, 'assets:wallet_funds:test-issuer', 'INR', 'DEBIT', 100), ('{entry}', 2, 'liabilities:wallet_balances', 'INR', 'CREDIT', 100)
            """);

        var wallet = (await store.FindAsync(id, None))!;
        Assert.Equal(new WalletBooksLine(id, Rupee.Id, 100m, 100m), await LineAsync(store, wallet));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => services.GetRequiredService<WalletService>().GetAsync(id, None));

        await Assert.ThrowsAsync<WalletConcurrencyException>(async () => await PayAsync(store, await BalanceAsync(store, wallet), 1m, "request-2"));
        Assert.Equal(new WalletBooksLine(id, Rupee.Id, 100m, 100m), await LineAsync(store, wallet));
    }

    [Fact]
    public async Task ManyPaymentsAtOnce_NeverSpendMoreThanThereIs()
    {
        await using var one = fixture.BuildServices(time: null);
        await using var two = fixture.BuildServices(time: null);
        var services = new[] { one.GetRequiredService<WalletService>(), two.GetRequiredService<WalletService>() };
        var now = one.GetRequiredService<TimeProvider>().GetUtcNow();
        var wallet = await OpenAsync(one, now, Rupee);
        await GiveAsync(one, wallet, 100m, at: now);

        // Twelve payments of 30 out of 100, asked for at the same moment from two copies of the gateway: three fit.
        var answers = await Task.WhenAll(Enumerable.Range(1, 12).Select(async request =>
        {
            try
            {
                await services[request % 2].PayAsync(wallet.WalletId, 30m, "Asha's Tea", $"request-{request}", None);
                return "PAID";
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        }));

        Assert.Equal((3, 9), (answers.Count(answer => answer == "PAID"), answers.Count(answer => answer == "NOT_ENOUGH_MONEY")));
        var store = Store(one);
        Assert.Equal((new Money(10m, Rupee), 4), ((await BalanceAsync(store, wallet)).Amount, (await BalanceAsync(store, wallet)).MovementCount));
        Assert.Equal([10m, 40m, 70m, 100m], (await store.ListMovementsAsync(wallet.WalletId, Rupee.Id, null, 100, None)).Select(movement => movement.BalanceAfter.Amount));
        Assert.Equal(new WalletBooksLine(wallet.WalletId, Rupee.Id, 10m, 10m), await LineAsync(store, wallet));
    }

    [Fact]
    public async Task TwoMovementsMadeFromTheSameAmountAtOnce_AreNeverBothKept_WhateverTheCodeDoes()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var wallet = await OpenAsync(services, Rupee);
        await GiveAsync(services, wallet, 100m);

        // Both pay all there is and look at no version, as code with a mistake in it would. The second is made while the first is not saved
        // yet, so it waits for the first.
        await using var one = await ConnectAsync();
        await using var two = await ConnectAsync();
        await using var first = await one.BeginTransactionAsync();
        await using var second = await two.BeginTransactionAsync();
        await ExecuteAsync(one, Payment("request-2"));
        var waiting = ExecuteAsync(two, Payment("request-3"));
        await UntilItWaitsAsync(two.ProcessID);
        await first.CommitAsync();

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => waiting);
        Assert.Equal("ux_movement_number", refusal.ConstraintName);
        await second.RollbackAsync();
        Assert.Equal((Money.Zero(Rupee), 2), ((await BalanceAsync(store, wallet)).Amount, (await BalanceAsync(store, wallet)).MovementCount));
        Assert.Equal(new WalletBooksLine(wallet.WalletId, Rupee.Id, 0m, 0m), await LineAsync(store, wallet));

        string Payment(string request)
        {
            var (movement, entry) = (Guid.NewGuid(), Guid.NewGuid());
            return $"""
                INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
                VALUES ('{movement}', '{wallet.WalletId}', 'INR', 2, 'PAYMENT', -100, 0, 'Asha''s Tea', '{request}', '2061-03-01T10:00:00Z');
                INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at) VALUES ('{entry}', 'TEST', '{movement}', '2061-03-01T10:00:00Z');
                INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
                VALUES ('{entry}', 1, 'liabilities:wallet_balances', 'INR', 'DEBIT', 100), ('{entry}', 2, 'assets:wallet_funds:test-issuer', 'INR', 'CREDIT', 100);
                UPDATE wallet.balance SET amount = 0, movement_count = 2, row_version = row_version + 1 WHERE wallet_id = '{wallet.WalletId}'
                """;
        }
    }

    [Fact]
    public async Task TheSameRequestManyTimesAtOnce_IsDoneOnce()
    {
        await using var one = fixture.BuildServices(time: null);
        await using var two = fixture.BuildServices(time: null);
        var services = new[] { one.GetRequiredService<WalletService>(), two.GetRequiredService<WalletService>() };
        var now = one.GetRequiredService<TimeProvider>().GetUtcNow();
        var wallet = await OpenAsync(one, now, Rupee);
        await GiveAsync(one, wallet, 100m, at: now);

        var answers = await Task.WhenAll(Enumerable.Range(1, 10).Select(copy =>
            services[copy % 2].PayAsync(wallet.WalletId, 30m, "Asha's Tea", "request-1", None)));

        Assert.Single(answers, answer => !answer.MadeBefore);
        Assert.Single(answers.Select(answer => answer.Movement).Distinct());
        Assert.Equal(new Money(70m, Rupee), (await BalanceAsync(Store(one), wallet)).Amount);
    }

    [Fact]
    public async Task WhatDoesNotAddUp_IsShownToStaff()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = Store(services);
        var later = await OpenAsync(services, At.AddYears(1).AddMinutes(1), Rupee);
        var wallet = await OpenAsync(services, At.AddYears(1), Rupee, Dollar);
        await GiveAsync(services, wallet, 60m, at: At.AddYears(1));
        await GiveAsync(services, wallet, 3m, Dollar, At.AddYears(1));

        // Other tests leave wallets too, all of them opened earlier.
        var lines = await store.ReadBooksAsync(None);
        Assert.Equal(
            [
                new WalletBooksLine(wallet.WalletId, Rupee.Id, 60m, 60m),
                new WalletBooksLine(wallet.WalletId, Dollar.Id, 3m, 3m),
                new WalletBooksLine(later.WalletId, Rupee.Id, 0m, 0m),
            ],
            lines.TakeLast(3));
        Assert.All(lines, line => Assert.True(line.AddsUp));

        // The database refuses all of this. So its rules are switched off for a moment, to see what staff would be shown.
        var stray = Guid.NewGuid();
        await WithoutRulesAsync(
            $"UPDATE wallet.balance SET amount = 61 WHERE wallet_id = '{wallet.WalletId}' AND asset_key = 'INR'",
            $"""
            INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at) VALUES ('{stray}', 'TEST', NULL, '2061-03-01T00:00:00Z');
            INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
            VALUES ('{stray}', 1, 'assets:wallet_funds:test-issuer', 'INR', 'DEBIT', 5), ('{stray}', 2, 'liabilities:wallet_balances', 'INR', 'CREDIT', 5),
                   ('{stray}', 3, 'liabilities:wallet_balances', 'USD', 'DEBIT', 2), ('{stray}', 4, 'liabilities:wallet_balances', 'USD', 'CREDIT', 2)
            """);
        try
        {
            lines = await store.ReadBooksAsync(None);
        }
        finally
        {
            await WithoutRulesAsync(
                $"UPDATE wallet.balance SET amount = 60 WHERE wallet_id = '{wallet.WalletId}' AND asset_key = 'INR'",
                $"DELETE FROM ledger.journal_line WHERE entry_id = '{stray}'; DELETE FROM ledger.journal_entry WHERE entry_id = '{stray}'");
        }

        Assert.Equal(
            [new WalletBooksLine(wallet.WalletId, Rupee.Id, 61m, 60m), new WalletBooksLine(null, Rupee.Id, 0m, 5m)],
            lines.Where(line => !line.AddsUp));
        Assert.Null(lines[^1].WalletId); // what belongs to nobody comes last, and only what does not come to nothing
        Assert.Single(lines, line => line.WalletId is null);
        Assert.All(await store.ReadBooksAsync(None), line => Assert.True(line.AddsUp));
    }

    private static IWalletStore Store(IServiceProvider services)
    {
        var store = services.GetRequiredService<IWalletStore>();
        Assert.Equal("PostgresWalletStore", store.GetType().Name);
        return store;
    }

    private static Task<PersonalWallet> OpenAsync(IServiceProvider services, params Asset[] currencies) => OpenAsync(services, At, currencies);

    /// <summary>The wallet of somebody who signed up, and whose papers were approved until long after every test. It is another person each time.</summary>
    private static async Task<PersonalWallet> OpenAsync(IServiceProvider services, DateTimeOffset at, params Asset[] currencies)
    {
        var holders = services.GetRequiredService<IWalletHolderStore>();
        var id = Guid.NewGuid();
        var holder = WalletHolder.SignUp(id, $"pg-{id:N}@example.com", PasswordHash, at);
        var wallet = new PersonalWallet(id, at);
        Assert.True(await holders.AddAsync(holder, wallet, [.. currencies.Select(currency => WalletBalance.Open(id, Issuer, currency))], None));
        var papers = holder.SendPapers(
            Guid.NewGuid(),
            PapersNumber.ReadPassport("TEST12341"),
            PapersNumber.ReadVisa("VISA00030"),
            new PersonReport("a-company", "check-1", $"person-{id:N}", "Maya Testperson", "UTO", new DateOnly(2099, 12, 31), IsAdult: true, []),
            at);
        Assert.Null(await holders.SaveAsync(holder, None));
        holder.ApprovePapers(papers.CheckId, "asha", "Saw both papers", at);
        Assert.Null(await holders.SaveAsync(holder, None));
        return wallet;
    }

    /// <summary>The wallet's balance in rupees, as it is kept.</summary>
    private static async Task<WalletBalance> BalanceAsync(IWalletStore store, PersonalWallet wallet) =>
        (await store.ListBalancesAsync(wallet.WalletId, None)).Single(balance => balance.Amount.Asset == Rupee);

    private static async Task<WalletBooksLine> LineAsync(IWalletStore store, PersonalWallet wallet) =>
        Assert.Single(await store.ReadBooksAsync(None), line => line.WalletId == wallet.WalletId);

    /// <summary>Puts money into the wallet with a card, in rupees unless told otherwise.</summary>
    private static Task<WalletMovement> GiveAsync(ServiceProvider services, PersonalWallet wallet, decimal amount, Asset? currency = null, DateTimeOffset? at = null) =>
        CardMoneyStores.GiveAsync(new CardMoneyStores(services), wallet.WalletId, new Money(amount, currency ?? Rupee), at ?? At);

    private static async Task<WalletMovement> PayAsync(IWalletStore store, WalletBalance balance, decimal amount, string request)
    {
        var payment = balance.Pay(new Money(amount, balance.Amount.Asset), "Asha's Tea", request, At);
        await store.SaveMovementAsync(balance, payment, WalletPostings.For(balance, payment), None);
        return payment;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string statements)
    {
        await using var command = new NpgsqlCommand(statements, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private async Task UntilItWaitsAsync(int process)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE pid = @process AND wait_event_type = 'Lock'", connection);
        command.Parameters.AddWithValue("process", process);
        for (var tries = 0; await command.ExecuteScalarAsync() is not 1L; tries++)
        {
            Assert.True(tries < 500, "The second payment does not wait for the first.");
            await Task.Delay(20);
        }
    }

    private async Task WithoutRulesAsync(params string[] statements)
    {
        await using var connection = await ConnectAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        foreach (var statement in statements.Prepend("SET LOCAL session_replication_role = replica"))
        {
            await ExecuteAsync(connection, statement);
        }

        await transaction.CommitAsync();
    }
}
