using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The stores that money between cards and wallets is kept in, in memory or in a real PostgreSQL, with people and cards to fill them. The tests
/// of money that is added and of money that goes back share it.
/// </summary>
internal sealed class CardMoneyStores(
    ITopUpStore topUps, ISendBackStore sendBacks, IWalletStore wallets, IWalletHolderStore holders, ILedgerStore ledger, ServiceProvider? services = null)
    : IAsyncDisposable
{
    public const string InMemory = "memory";
    public const string InPostgres = "PostgreSQL";
    public const string Issuer = "test-issuer";
    public static readonly CancellationToken None = CancellationToken.None;
    public static readonly AssetCatalog Catalog = SandboxAssets.CreateCatalog();
    public static readonly Asset Rupee = Catalog.Get(AssetId.Fiat("INR"));
    public static readonly Asset Dollar = Catalog.Get(AssetId.Fiat("USD"));
    public static readonly Asset Euro = Catalog.Get(AssetId.Fiat("EUR"));
    public static readonly Asset Yen = Catalog.Get(AssetId.Fiat("JPY"));

    // As fine as the database keeps a time.
    public static readonly DateTimeOffset At = new(2062, 3, 1, 9, 30, 0, 123, 456, TimeSpan.Zero);
    public static readonly PaymentInstrument Visa = new(PaymentMethod.Card, "Visa ····0000", "Visa", "0000", "GB");

    private static readonly string PasswordHash = PasswordHashing.Hash("monsoon in the western ghats");

    /// <summary>Those of one copy of the gateway with a real database. Disposing of them disposes of that copy.</summary>
    public CardMoneyStores(ServiceProvider services)
        : this(
            services.GetRequiredService<ITopUpStore>(),
            services.GetRequiredService<ISendBackStore>(),
            services.GetRequiredService<IWalletStore>(),
            services.GetRequiredService<IWalletHolderStore>(),
            services.GetRequiredService<ILedgerStore>(),
            services) =>
        Assert.Equal(("PostgresTopUpStore", "PostgresSendBackStore"), (TopUps.GetType().Name, SendBacks.GetType().Name));

    public ITopUpStore TopUps { get; } = topUps;

    public ISendBackStore SendBacks { get; } = sendBacks;

    public IWalletStore Wallets { get; } = wallets;

    public IWalletHolderStore Holders { get; } = holders;

    public ILedgerStore Ledger { get; } = ledger;

    public static CardMoneyStores Of(string kind, PostgresFixture fixture)
    {
        if (kind == InPostgres)
        {
            return new CardMoneyStores(fixture.BuildServices(TimeProvider.System));
        }

        var ledger = new InMemoryLedgerStore();
        var wallets = new InMemoryWalletStore(ledger);
        var topUps = new InMemoryTopUpStore(wallets, ledger);
        return new CardMoneyStores(
            topUps, new InMemorySendBackStore(wallets, topUps, ledger), wallets, new InMemoryWalletHolderStore(wallets), ledger);
    }

    public static Money Rupees(decimal amount) => new(amount, Rupee);

    public static CardInput Typed(string number, DateTimeOffset now) => new(number, 12, now.Year + 3, "123", "Maya Testperson");

    /// <summary>5,000 rupees, or as many as are said, with a fee of 2% and the GST on it, at this rate.</summary>
    public static TopUpCost Cost(Asset card, decimal market, decimal rate, decimal amount = 5_000m)
    {
        var (fee, tax) = (Money.RoundUp(amount * 0.02m, Rupee), Money.RoundUp(amount * 0.0036m, Rupee));
        return new TopUpCost(Rupees(amount), fee, tax, market, rate, Money.RoundUp((amount + fee.Amount + tax.Amount) / rate, card));
    }

    public static TopUp NewOffer(Guid walletId, DateTimeOffset? at = null, decimal amount = 5_000m) =>
        TopUp.Offer(walletId, Cost(Dollar, 84.74576271m, 83.8983m, amount), at ?? At, TimeSpan.FromMinutes(10));

    public static async Task<TopUp> ApproveAsync(CardMoneyStores stores, TopUp topUp, string? reference = null)
    {
        if (topUp.Status == TopUpStatus.Offered)
        {
            topUp = await stores.TopUps.SaveAsync(topUp.PayWith(Visa, topUp.OfferedAt, TimeSpan.FromMinutes(10)), null, None);
        }

        return await stores.TopUps.SaveAsync(topUp.Approve(reference ?? $"card_{topUp.TopUpId:N}", topUp.Since), null, None);
    }

    public static async Task<TopUp> TakeAsync(CardMoneyStores stores, Guid walletId) =>
        await TakeAsync(stores, await stores.TopUps.OfferAsync(NewOffer(walletId), None));

    public static async Task<TopUp> TakeAsync(CardMoneyStores stores, TopUp topUp, string issuer = Issuer)
    {
        var approved = topUp.Status == TopUpStatus.Approved ? topUp : await ApproveAsync(stores, topUp);
        var taken = approved.Take(approved.Since, approved.Since);
        return await stores.TopUps.SaveAsync(taken, WalletPostings.CardCharged(issuer, taken, taken.Since), None);
    }

    public static async Task<TopUp> PutInAsync(CardMoneyStores stores, TopUp taken)
    {
        var balance = await BalanceAsync(stores, taken.WalletId, taken.Cost.Amount.Asset);
        var movement = Move(balance, taken);
        return await stores.TopUps.SaveAddedAsync(
            taken.PutIn(movement.MovementId, taken.Since), balance, movement, WalletPostings.For(balance, movement, taken), None);
    }

    public static WalletMovement Move(WalletBalance balance, TopUp topUp) =>
        balance.Add(
            topUp.Cost.Amount,
            new Money(200_000m, balance.Amount.Asset),
            topUp.Card!.Instrument.Label,
            Guid.NewGuid().ToString("N"),
            topUp.Since.ToUniversalTime());

    /// <summary>
    /// Puts money into a wallet the only way there is: with a card. It pays as much in another currency, and no fee, so that a test has exactly this
    /// to spend.
    /// </summary>
    public static async Task<WalletMovement> GiveAsync(CardMoneyStores stores, Guid walletId, Money amount, DateTimeOffset at)
    {
        var (nothing, charged) = (Money.Zero(amount.Asset), new Money(amount.Amount, amount.Asset == Dollar ? Euro : Dollar));
        var offer = await stores.TopUps.OfferAsync(
            TopUp.Offer(walletId, new TopUpCost(amount, nothing, nothing, MarketRate: 1, Rate: 1, charged), at, TimeSpan.FromMinutes(10)), None);
        await PutInAsync(stores, await TakeAsync(stores, offer, (await BalanceAsync(stores, walletId, amount.Asset)).Issuer));
        return Assert.Single(await stores.Wallets.ListMovementsAsync(walletId, amount.Asset.Id, before: null, limit: 1, None));
    }

    public static async Task<WalletBalance> BalanceAsync(CardMoneyStores stores, Guid walletId) =>
        Assert.Single(await stores.Wallets.ListBalancesAsync(walletId, None));

    public static async Task<WalletBalance> BalanceAsync(CardMoneyStores stores, Guid walletId, Asset currency) =>
        Assert.Single(await stores.Wallets.ListBalancesAsync(walletId, None), balance => balance.Amount.Asset == currency);

    /// <summary>The wallet of somebody whose papers were approved until long after every test. It is another person each time.</summary>
    public static async Task<Guid> OpenAsync(CardMoneyStores stores, DateTimeOffset? at = null)
    {
        var (holder, opened) = (await SignUpAsync(stores, at), at ?? At.AddYears(-30));
        var papers = SendPapers(holder, opened, new DateOnly(2099, 12, 31));
        Assert.Null(await stores.Holders.SaveAsync(holder, None));
        holder.ApprovePapers(papers.CheckId, "asha", "Saw both papers", opened);
        Assert.Null(await stores.Holders.SaveAsync(holder, None));
        return holder.WalletId;
    }

    /// <summary>Somebody who has just signed up, and has a wallet with nothing in it.</summary>
    public static async Task<WalletHolder> SignUpAsync(CardMoneyStores stores, DateTimeOffset? at = null)
    {
        var (id, opened) = (Guid.NewGuid(), at ?? At.AddYears(-30));
        var holder = WalletHolder.SignUp(id, $"card-money-{id:N}@example.com", PasswordHash, opened);
        Assert.True(await stores.Holders.AddAsync(holder, new PersonalWallet(id, opened), [WalletBalance.Open(id, Issuer, Rupee)], None));
        return holder;
    }

    public static PersonCheck SendPapers(WalletHolder holder, DateTimeOffset at, DateOnly visaUntil, params PersonFinding[] findings) =>
        holder.SendPapers(
            Guid.NewGuid(),
            PapersNumber.ReadPassport("TEST12341"),
            PapersNumber.ReadVisa("VISA00030"),
            new PersonReport("a-company", "check-1", $"person-{holder.WalletId:N}", "Maya Testperson", "UTO", visaUntil, IsAdult: true, findings),
            at);

    /// <summary>
    /// Has two copies of the gateway offer something for one wallet at the same moment, each in place of what was offered before: somebody else
    /// holds on to that until both wait for it. Only in PostgreSQL. Returns what became of both.
    /// </summary>
    public async Task<IReadOnlyList<string>> OfferTwiceAtOnceAsync(string table, Guid walletId, Func<Task> offerAsync)
    {
        var database = services!.GetRequiredService<NpgsqlDataSource>();
        await using var connection = await database.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand($"SELECT 1 FROM {table} WHERE wallet_id = @wallet AND status = 'OFFERED' FOR UPDATE", connection, transaction))
        {
            hold.Parameters.AddWithValue("wallet", walletId);
            Assert.Equal(1, await hold.ExecuteScalarAsync());
        }

        var both = new[] { OutcomeAsync(), OutcomeAsync() };
        await using (var waiting = database.CreateCommand($"SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE 'DELETE FROM {table} %'"))
        {
            for (var tries = 0; await waiting.ExecuteScalarAsync() is not 2L; tries++)
            {
                Assert.True(tries < 500, "The two do not wait for the offer that both replace.");
                await Task.Delay(20);
            }
        }

        await transaction.CommitAsync();
        return [.. (await Task.WhenAll(both)).Order(StringComparer.Ordinal)];

        async Task<string> OutcomeAsync()
        {
            try
            {
                await offerAsync();
                return "offered";
            }
            catch (WalletConcurrencyException)
            {
                return "another was first";
            }
        }
    }

    public ValueTask DisposeAsync() => services?.DisposeAsync() ?? ValueTask.CompletedTask;
}
