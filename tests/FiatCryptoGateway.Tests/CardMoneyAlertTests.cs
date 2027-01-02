using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>What the alert check finds among the money between cards and wallets, with the clock moved on.</summary>
public sealed class CardMoneyAlertTests : IAsyncDisposable
{
    private const string British = "4000008260000000";
    private const string AsksForACode = "4000002760003184";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly ScriptedCardNetwork _network;
    private ServiceProvider _services;

    public CardMoneyAlertTests()
    {
        _network = new ScriptedCardNetwork(_time);
        _services = BuildServices();
    }

    private TopUpService TopUps => _services.GetRequiredService<TopUpService>();

    private SendBackService SendBacks => _services.GetRequiredService<SendBackService>();

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task MoneyTheBankAgreedTo_ThatCannotBeTaken_IsUrgentAfterHalfAnHour_UntilTheGatewayGetsIt()
    {
        _network.FailCaptures = true;
        var topUp = await PayAsync(await OpenAsync());
        Assert.Equal(TopUpStatus.Approved, topUp.Status);

        _time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync());
        _time.Advance(TimeSpan.FromSeconds(1));

        var problem = Assert.Single(await ProblemsAsync());
        Assert.Equal(
            new AlertProblem(
                $"wallet-card:not-taken:{topUp.TopUpId:N}",
                AlertSeverity.Urgent,
                $"A card payment into wallet {NameOf(topUp.WalletId)} was approved 30 minutes ago and could not be taken. The gateway keeps trying."),
            problem);
        await TopUps.SweepAsync(None); // tries again, and is refused again
        _time.Advance(TimeSpan.FromMinutes(60));
        var later = Assert.Single(await ProblemsAsync());
        Assert.Equal(problem.Key, later.Key); // the same problem, not a new one
        Assert.Contains("was approved 90 minutes ago", later.Text, StringComparison.Ordinal);

        _network.FailCaptures = false;
        await TopUps.SweepAsync(None);
        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task MoneyThatWasTaken_AndIsNotInTheWallet_IsUrgentToo_AndItsTimeStartsAnew()
    {
        var topUp = await PayAsync(await OpenAsync(), AsksForACode); // and the bank waits for its code
        var store = _services.GetRequiredService<ITopUpStore>();
        var approved = await store.SaveAsync(topUp.Approve(topUp.Card!.RailReference!, _time.GetUtcNow()), null, None);
        _time.Advance(TimeSpan.FromMinutes(29));
        var taken = approved.Take(_time.GetUtcNow(), _time.GetUtcNow());
        await store.SaveAsync(taken, WalletPostings.CardCharged("test-issuer", taken, _time.GetUtcNow()), None); // and then the gateway stopped

        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(await ProblemsAsync());
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(
            new AlertProblem(
                $"wallet-card:not-added:{topUp.TopUpId:N}",
                AlertSeverity.Urgent,
                $"Money was taken from a card for wallet {NameOf(topUp.WalletId)} 30 minutes ago and is not in the wallet. The gateway keeps trying."),
            Assert.Single(await ProblemsAsync()));
        await TopUps.SweepAsync(None);
        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task MoneyThatCouldNotGoIn_IsAWarning_OnceItHasWaitedAnHourToGoBack()
    {
        var wallet = await OpenAsync();
        _network.WhileCapturing = () => FreezeAsync(wallet);
        _network.FailRefunds = true;
        var topUp = await PayAsync(wallet);
        Assert.Equal(TopUpStatus.Returning, topUp.Status);

        _time.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync());
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(
            new AlertProblem(
                $"wallet-card:return:{topUp.TopUpId:N}",
                AlertSeverity.Warning,
                $"Money that could not go into wallet {NameOf(wallet)} has waited 60 minutes to go back to its card. The gateway keeps trying."),
            Assert.Single(await ProblemsAsync()));
        _network.FailRefunds = false;
        await TopUps.SweepAsync(None);
        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task MoneyThatSomebodySendsBack_IsAWarning_OnceItHasWaitedAnHour_AndEachCardOnItsOwn()
    {
        var wallet = await OpenAsync();
        Assert.Equal(TopUpStatus.Added, (await PayAsync(wallet)).Status);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TopUpStatus.Added, (await PayAsync(wallet)).Status);
        _network.FailRefunds = true;
        var offer = await SendBacks.OfferAsync(wallet, None);
        _time.Advance(TimeSpan.FromMinutes(5)); // it is not on its way before they agree
        var sent = await SendBacks.ConfirmAsync(wallet, offer.OfferId, None);
        Assert.Equal((SendBackStatus.Returning, 2), (sent.Status, sent.Parts.Count));

        _time.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync());
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(
            sent.Parts.Select(part => new AlertProblem(
                $"wallet-card:send-back:{part.SendBackId:N}",
                AlertSeverity.Warning,
                $"Money that somebody sent back from wallet {NameOf(wallet)} has waited 60 minutes for the card it goes to. The gateway keeps trying.")).OrderBy(problem => problem.Key),
            (await ProblemsAsync()).OrderBy(problem => problem.Key));
        _network.FailRefunds = false;
        await SendBacks.SweepAsync(None);
        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task CardsThatWereLeftHalfDone_AndOffers_AreNoMoneyOnItsWay()
    {
        var wallet = await OpenAsync();
        Assert.Equal(TopUpStatus.Added, (await PayAsync(wallet)).Status);
        await SendBacks.OfferAsync(wallet, None);
        Assert.Equal(TopUpStatus.AwaitingCode, (await PayAsync(await OpenAsync(), AsksForACode)).Status);
        await TopUps.OfferAsync(await OpenAsync(), 5_000m, "GBP", None);

        _time.Advance(TimeSpan.FromDays(3)); // and the sweep never came

        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task OnlyMoneyOnItsWay_CanBeLate()
    {
        var alerts = new AlertOptions();
        var wallet = await OpenAsync();
        var added = await PayAsync(wallet);
        var offer = await SendBacks.OfferAsync(wallet, None);
        var arrived = await SendBacks.ConfirmAsync(wallet, offer.OfferId, None);
        var another = await TopUps.OfferAsync(wallet, 5_000m, "GBP", None);
        var waitsForACode = await PayAsync(wallet, AsksForACode);
        var later = _time.GetUtcNow().AddDays(3);

        Assert.Equal((TopUpStatus.Added, TopUpStatus.Offered, TopUpStatus.AwaitingCode), (added.Status, another.Status, waitsForACode.Status));
        Assert.All([added, another, waitsForACode], topUp => Assert.False(CardMoneyWaits.IsOverdue(topUp, later, alerts)));
        Assert.Equal((SendBackStatus.Offered, SendBackStatus.Returned), (offer.Status, arrived.Status));
        Assert.All([.. offer.Parts, .. arrived.Parts], part => Assert.False(CardMoneyWaits.IsOverdue(part, later, alerts)));
    }

    [Theory]
    [InlineData("Gateway:Alerts:StuckPaymentAfterMinutes", 10, "wallet-card:not-taken")]
    [InlineData("Gateway:Alerts:RefundPendingAfterMinutes", 10, "wallet-card:return", "wallet-card:send-back")]
    public async Task HowLongItMayTake_IsASetting(string setting, int minutes, params string[] reported)
    {
        await _services.DisposeAsync();
        _services = BuildServices((setting, minutes.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var (sender, frozen) = (await OpenAsync(), await OpenAsync());
        await PayAsync(sender);
        _network.FailRefunds = true;
        await SendBacks.ConfirmAsync(sender, (await SendBacks.OfferAsync(sender, None)).OfferId, None);
        _network.WhileCapturing = () => FreezeAsync(frozen);
        await PayAsync(frozen);
        _network.FailCaptures = true;
        await PayAsync(await OpenAsync());

        _time.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync());
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(reported, (await ProblemsAsync()).Select(problem => problem.Key[..problem.Key.LastIndexOf(':')]));
    }

    [Fact]
    public async Task TheTexts_SayNothingOfThePersonTheCardOrTheAmount()
    {
        var wallet = await OpenAsync();
        await PayAsync(wallet);
        _network.FailRefunds = true;
        await SendBacks.ConfirmAsync(wallet, (await SendBacks.OfferAsync(wallet, None)).OfferId, None);
        _network.FailCaptures = true;
        await PayAsync(wallet);
        _time.Advance(TimeSpan.FromHours(2));

        var problems = await ProblemsAsync();

        var holder = (await _services.GetRequiredService<IWalletHolderStore>().FindAsync(wallet, None))!;
        Assert.Equal(2, problems.Count);
        Assert.All(
            problems,
            problem => Assert.All(
                [holder.SignIn.Address, holder.LatestPapers!.Name, "Visa", "0000", "card_", "5,000", "5000", "INR", "GBP"],
                kept => Assert.DoesNotContain(kept, problem.Text, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task TheGatewaysOwnAlertCheck_IncludesThem_NextToEverythingItAlreadyWatches()
    {
        _network.FailCaptures = true;
        var topUp = await PayAsync(await OpenAsync());
        _time.Advance(TimeSpan.FromHours(1));

        var all = await _services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(all, problem => problem.Key == $"wallet-card:not-taken:{topUp.TopUpId:N}");
    }

    private static string NameOf(Guid wallet) => wallet.ToString("N")[..8].ToUpperInvariant();

    private async Task<Guid> OpenAsync() =>
        (await _services.GetRequiredService<IWalletHolderStore>().OpenApprovedAsync(_time.GetUtcNow(), Fixtures.Inr)).WalletId;

    private async Task<TopUp> PayAsync(Guid wallet, string card = British)
    {
        var offer = await TopUps.OfferAsync(wallet, 5_000m, "GBP", None);
        return await TopUps.PayAsync(wallet, offer.TopUpId, new CardInput(card, 12, 2030, "123", "Maya Testperson"), None);
    }

    private async Task FreezeAsync(Guid wallet)
    {
        var holders = _services.GetRequiredService<IWalletHolderStore>();
        var holder = (await holders.FindAsync(wallet, None))!;
        holder.Freeze(_time.GetUtcNow());
        Assert.Null(await holders.SaveAsync(holder, None));
    }

    private async Task<IReadOnlyList<AlertProblem>> ProblemsAsync() =>
        await _services.GetServices<IAlertCheck>().OfType<CardMoneyAlertChecks>().Single().FindAsync(None);

    private ServiceProvider BuildServices(params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value);
        values["Gateway:Fiat:Provider"] = "SandboxPartner";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        services.AddSingleton(new PaymentRailSet([_network]));
        return services.BuildServiceProvider(validateScopes: true);
    }
}
