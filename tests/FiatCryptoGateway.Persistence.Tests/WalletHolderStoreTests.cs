using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The people with a wallet and the codes that are mailed to them: what every store of them promises, kept in memory and in a real PostgreSQL
/// alike, and then what only shows when several copies of the gateway are asked at the same moment.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed partial class WalletHolderStoreTests(PostgresFixture fixture)
{
    private const string Memory = "memory";
    private const string Postgres = "PostgreSQL";
    private const string Password = "monsoon in the western ghats";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Asset Rupee = SandboxAssets.CreateCatalog().Get(AssetId.Fiat("INR"));

    // As fine as the database keeps a time. Another test looks at the wallets that were opened last, which these are not.
    private static readonly DateTimeOffset At = new(2060, 3, 1, 9, 30, 0, 123, 456, TimeSpan.Zero);
    private static readonly string AHash = PasswordHashing.Hash(Password);

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task WhoeverSignedUp_IsKeptWithTheirWallet_AndFoundByEither(string kind)
    {
        await using var stores = Of(kind);
        var (holder, wallet, balances) = NewHolder();
        Assert.Null(await stores.Holders.FindByAddressAsync(holder.Address, None));

        Assert.True(await stores.Holders.AddAsync(holder with { SignedUpAt = At.ToOffset(TimeSpan.FromHours(5.5)) }, wallet, balances, None));

        Assert.Equal(holder, await stores.Holders.FindAsync(holder.WalletId, None));
        Assert.Equal(holder, await stores.Holders.FindByAddressAsync(holder.Address, None));
        Assert.Equal(wallet, await stores.Wallets.FindAsync(holder.WalletId, None));
        var balance = Assert.Single(await stores.Wallets.ListBalancesAsync(holder.WalletId, None));
        Assert.Equal((Money.Zero(Rupee), "test-issuer", 1), (balance.Amount, balance.Issuer, balance.Version));
        Assert.Equal(1, balances[0].Version); // the store counted the first time it was saved
        Assert.Null(await stores.Holders.FindAsync(Guid.NewGuid(), None));
        Assert.Null(await stores.Holders.FindByAddressAsync("nobody@example.com", None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task OneAddress_HasOneWallet_AndNothingIsLeftOfASecond(string kind)
    {
        await using var stores = Of(kind);
        var (first, wallet, balances) = NewHolder();
        await stores.Holders.AddAsync(first, wallet, balances, None);
        var (second, another, its) = NewHolder(first.Address);

        Assert.False(await stores.Holders.AddAsync(second, another, its, None));

        Assert.Equal(first, await stores.Holders.FindByAddressAsync(first.Address, None));
        Assert.Null(await stores.Holders.FindAsync(second.WalletId, None));
        Assert.Null(await stores.Wallets.FindAsync(second.WalletId, None));
        Assert.Empty(await stores.Wallets.ListBalancesAsync(second.WalletId, None));
        Assert.Equal(0, its[0].Version);
        var (somebodyElse, theirs, balance) = NewHolder();
        Assert.True(await stores.Holders.AddAsync(somebodyElse, theirs, balance, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task TheRightCode_WorksOnce_AndGivesBackWhatWasMailed(string kind)
    {
        await using var stores = Of(kind);
        var (holder, wallet, balances) = NewHolder();
        await stores.Holders.AddAsync(holder, wallet, balances, None);
        var signUp = NewCode();
        var signIn = NewCode(holder.Address) with { Purpose = WalletCodePurpose.SignIn, WalletId = holder.WalletId, PasswordHash = null };
        foreach (var code in new[] { signUp, signIn })
        {
            Assert.True(await stores.Codes.KeepAsync(code, 6, None));

            Assert.Equal(new WalletCodeTry(code, WasRight: true, TriesLeft: 5), await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 5, At, None));
            Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 5, At, None));
        }

        Assert.Null(await stores.Codes.TryAsync(NewHash(), signUp.CodeSha256, 5, At, None)); // a ticket that nobody was given
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task WrongCodes_AreCounted_AndTheLastOneEndsTheTicket(string kind)
    {
        await using var stores = Of(kind);
        var (code, other) = (NewCode(), NewCode());
        await stores.Codes.KeepAsync(code, 6, None);
        await stores.Codes.KeepAsync(other, 6, None);

        for (var left = 2; left >= 0; left--)
        {
            Assert.Equal(new WalletCodeTry(code, WasRight: false, left), await stores.Codes.TryAsync(code.TicketSha256, NewHash(), 3, At, None));
        }

        Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 3, At, None));
        await stores.Codes.TryAsync(other.TicketSha256, NewHash(), 3, At, None);
        Assert.Equal(new WalletCodeTry(other, WasRight: true, TriesLeft: 2), await stores.Codes.TryAsync(other.TicketSha256, other.CodeSha256, 3, At, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ACode_WorksUntilItExpires(string kind)
    {
        await using var stores = Of(kind);
        var (code, other) = (NewCode(), NewCode());
        await stores.Codes.KeepAsync(code, 6, None);
        await stores.Codes.KeepAsync(other, 6, None);

        Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 5, code.ExpiresAt, None));
        Assert.True((await stores.Codes.TryAsync(other.TicketSha256, other.CodeSha256, 5, other.ExpiresAt - TimeSpan.FromMicroseconds(1), None))!.WasRight);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task OneAddress_GetsOnlySoManyCodesInAnHour_ForEachPurpose(string kind)
    {
        await using var stores = Of(kind);
        var (holder, wallet, balances) = NewHolder();
        await stores.Holders.AddAsync(holder, wallet, balances, None);
        var refused = NewCode(holder.Address, At.AddMinutes(59));
        Assert.True(await stores.Codes.KeepAsync(NewCode(holder.Address, At), 2, None));
        Assert.True(await stores.Codes.KeepAsync(NewCode(holder.Address, At.AddMinutes(30)), 2, None));

        Assert.False(await stores.Codes.KeepAsync(refused, 2, None));

        Assert.Null(await stores.Codes.TryAsync(refused.TicketSha256, refused.CodeSha256, 5, refused.SentAt, None)); // nothing was kept
        Assert.True(await stores.Codes.KeepAsync(NewCode(sentAt: At.AddMinutes(59)), 2, None)); // nobody else is held up
        var signIn = NewCode(holder.Address, At.AddMinutes(59)) with { Purpose = WalletCodePurpose.SignIn, WalletId = holder.WalletId, PasswordHash = null };
        Assert.True(await stores.Codes.KeepAsync(signIn, 1, None)); // nor is signing in

        var hour = At.AddHours(1);
        Assert.False(await stores.Codes.KeepAsync(NewCode(holder.Address, hour - TimeSpan.FromMicroseconds(1)), 2, None));
        Assert.True(await stores.Codes.KeepAsync(NewCode(holder.Address, hour), 2, None));
        Assert.False(await stores.Codes.KeepAsync(NewCode(holder.Address, hour), 2, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ACode_IsForgottenADayAfterItExpired_AndWithItTheAddress(string kind)
    {
        await using var stores = Of(kind);
        var code = NewCode();
        await stores.Codes.KeepAsync(code, 6, None);
        var aDayLater = code.ExpiresAt.AddDays(1);

        await stores.Codes.KeepAsync(NewCode(sentAt: aDayLater), 6, None);
        Assert.NotNull(await stores.Codes.TryAsync(code.TicketSha256, NewHash(), 5, At, None));

        await stores.Codes.KeepAsync(NewCode(sentAt: aDayLater + TimeSpan.FromMicroseconds(1)), 6, None);
        Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, NewHash(), 5, At, None));
    }

    [Fact]
    public async Task CodesAskedForAtTheSameMoment_AreCountedOneByOne()
    {
        await using var stores = Of(Postgres);
        var address = NewAddress();

        var kept = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => stores.Codes.KeepAsync(NewCode(address), 6, None))));

        Assert.Equal(6, kept.Count(yes => yes));
    }

    [Fact]
    public async Task CodesTriedAtTheSameMoment_AreEachATry_AndTheRightOneWorksOnce()
    {
        await using var stores = Of(Postgres);
        var (guessed, known) = (NewCode(), NewCode());
        await stores.Codes.KeepAsync(guessed, 6, None);
        await stores.Codes.KeepAsync(known, 6, None);

        var guesses = await Task.WhenAll(
            Enumerable.Range(0, 24).Select(_ => Task.Run(() => stores.Codes.TryAsync(guessed.TicketSha256, NewHash(), 5, At, None))));
        var uses = await Task.WhenAll(
            Enumerable.Range(0, 24).Select(_ => Task.Run(() => stores.Codes.TryAsync(known.TicketSha256, known.CodeSha256, 5, At, None))));

        Assert.Equal([0, 1, 2, 3, 4], guesses.OfType<WalletCodeTry>().Select(guess => guess.TriesLeft).Order());
        Assert.True(Assert.Single(uses.OfType<WalletCodeTry>()).WasRight);
    }

    [Fact]
    public async Task TwoWhoFinishSigningUpAtTheSameMoment_GetOneWallet()
    {
        await using var stores = Of(Postgres);
        var address = NewAddress();
        var asking = Enumerable.Range(0, 12).Select(_ => NewHolder(address)).ToList();

        var added = await Task.WhenAll(asking.Select(who => Task.Run(() => stores.Holders.AddAsync(who.Holder, who.Wallet, who.Balances, None))));

        var one = asking[Assert.Single(Enumerable.Range(0, 12), index => added[index])];
        Assert.Equal(one.Holder, await stores.Holders.FindByAddressAsync(address, None));
        foreach (var other in asking.Where(who => who != one))
        {
            Assert.Null(await stores.Wallets.FindAsync(other.Wallet.WalletId, None));
        }
    }

    [Fact]
    public async Task APersonSignsUpOnOneCopyOfTheGateway_AndUsesTheWalletOnAnother()
    {
        var time = new ManualTimeProvider(At);
        await using var first = fixture.BuildServices(time);
        await using var second = fixture.BuildServices(time);
        var (here, there) = (first.GetRequiredService<WalletAccessService>(), second.GetRequiredService<WalletAccessService>());
        var address = NewAddress();

        var sent = await here.SignUpAsync(address, Password, None);
        var signIn = await there.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
        var walletId = Guid.Parse(signIn.Identity.Account);
        var wallet = (await here.FindWalletAsync(signIn.Token, None))!;
        Assert.Equal(new WalletIdentity(walletId, signIn.Identity.SessionId), wallet);
        var view = await first.GetRequiredService<WalletService>().GetAsync(walletId, None);
        Assert.Equal(new PersonalWallet(walletId, HolderName: null, At), view.Wallet);

        // Five wrong codes on one pause the sign-in on the other.
        time.Advance(TimeSpan.FromMinutes(1));
        await there.StartSignInAsync(address, "not the password at all", None);
        sent = (await here.StartSignInAsync(address, Password, None))!;
        for (var guess = 1; guess <= 5; guess++)
        {
            var ticket = sent.Ticket;
            await Assert.ThrowsAsync<GatewayRuleException>(() => there.EnterCodeAsync(ticket, "000000" == CodeIn(sent) ? "000001" : "000000", None));
        }

        Assert.Equal("SIGN_IN_PAUSED", (await Assert.ThrowsAsync<GatewayRuleException>(() => here.StartSignInAsync(address, Password, None))).Code);
        time.Advance(TimeSpan.FromMinutes(15));
        sent = (await here.StartSignInAsync(address, Password, None))!;
        var next = await here.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
        Assert.Equal((walletId.ToString(), new AccessHistory(At, 6, 1)), (next.Identity.Account, next.History));

        await there.SignOutAsync(wallet, None);
        Assert.Null(await here.FindWalletAsync(signIn.Token, None));
        Assert.NotNull(await there.FindWalletAsync(next.Token, None));
        Assert.Equal(
            [
                AccessEventKind.SignedOut, AccessEventKind.SignedIn, AccessEventKind.SignInBlocked, AccessEventKind.LockedOut, .. Enumerable.Repeat(AccessEventKind.SignInFailed, 5),
                AccessEventKind.SignedIn,
            ],
            (await second.GetRequiredService<IWalletAccessStore>().ListEventsAsync(walletId.ToString(), 20, None)).Select(line => line.Kind));
    }

    [Fact]
    public async Task WhatThePersonsAddressIs_StandsOnlyWhereItIsNeeded()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(At));
        var access = services.GetRequiredService<WalletAccessService>();
        var address = NewAddress();
        var sent = await access.SignUpAsync(address, Password, None);
        await access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT format('%I.%I', schemaname, tablename) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY 1", connection))
        await using (var reader = await list.ExecuteReaderAsync(None))
        {
            while (await reader.ReadAsync(None))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var found = new List<string>();
        foreach (var table in tables)
        {
            await using var search = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {table} AS line WHERE position(@address IN line::text) > 0)", connection);
            search.Parameters.AddWithValue("address", address);
            if ((bool)(await search.ExecuteScalarAsync(None))!)
            {
                found.Add(table);
            }
        }

        Assert.Contains("wallet.wallet", tables);
        Assert.Equal(["wallet.holder", "wallet.mailed_code"], found); // the second forgets it
    }

    private static string NewAddress() => $"pg-{Guid.NewGuid():N}@example.com";

    private static string NewHash() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static WalletCode NewCode(string? address = null, DateTimeOffset? sentAt = null) =>
        new(NewHash(), WalletCodePurpose.SignUp, address ?? NewAddress(), WalletId: null, AHash, NewHash(), sentAt ?? At, (sentAt ?? At).AddMinutes(10));

    private static (WalletHolder Holder, PersonalWallet Wallet, WalletBalance[] Balances) NewHolder(string? address = null)
    {
        var walletId = Guid.NewGuid();
        return (
            new WalletHolder(walletId, address ?? NewAddress(), AHash, At),
            new PersonalWallet(walletId, HolderName: null, At),
            [WalletBalance.Open(walletId, "test-issuer", Rupee)]);
    }

    private static string CodeIn(WalletCodeSent sent) => SixDigits().Match(sent.TestMail!.Text).Value;

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex SixDigits();

    private Stores Of(string kind)
    {
        if (kind == Memory)
        {
            var wallets = new InMemoryWalletStore(new InMemoryLedgerStore());
            return new Stores(new InMemoryWalletHolderStore(wallets), new InMemoryWalletCodeStore(), wallets, services: null);
        }

        var services = fixture.BuildServices(TimeProvider.System);
        return new Stores(
            services.GetRequiredService<IWalletHolderStore>(), services.GetRequiredService<IWalletCodeStore>(), services.GetRequiredService<IWalletStore>(), services);
    }

    private sealed class Stores(IWalletHolderStore holders, IWalletCodeStore codes, IWalletStore wallets, ServiceProvider? services) : IAsyncDisposable
    {
        public IWalletHolderStore Holders { get; } = holders;

        public IWalletCodeStore Codes { get; } = codes;

        public IWalletStore Wallets { get; } = wallets;

        public async ValueTask DisposeAsync()
        {
            if (services is not null)
            {
                await services.DisposeAsync();
            }
        }
    }
}
