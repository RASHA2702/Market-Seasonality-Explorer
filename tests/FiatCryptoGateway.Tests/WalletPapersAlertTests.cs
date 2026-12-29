using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>What the alert check finds among the papers of people with a wallet, with the clock moved on.</summary>
public sealed class WalletPapersAlertTests : IAsyncDisposable
{
    private const string NothingFound = "TEST00011";
    private const string InPublicOffice = "TEST00026";
    private const string ReportedLost = "TEST00037";
    private const string OnSanctionsList = "TEST00048";
    private const string Visa = "VISA00090";
    private const string Why = "Checked.";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(TestPeople.At);
    private ServiceProvider _services;

    public WalletPapersAlertTests() => _services = BuildServices();

    private WalletPeople People => _services.GetRequiredService<WalletPeople>();

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task PapersWithSomethingFound_AreReportedOnceTheyHaveWaitedLong_UntilSomebodyDecides()
    {
        var wallet = await SignUpAsync();
        _time.Advance(TimeSpan.FromDays(2)); // the wallet is older than the papers
        var papers = await SendAsync(wallet, InPublicOffice);
        Assert.Empty(await ProblemsAsync());

        _time.Advance(TimeSpan.FromHours(18) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync());
        _time.Advance(TimeSpan.FromSeconds(1));

        var name = wallet.ToString("N")[..8].ToUpperInvariant();
        var problem = Assert.Single(await ProblemsAsync());
        Assert.Equal(
            new AlertProblem(
                $"wallet-papers:{papers:N}", AlertSeverity.Warning, $"The passport and visa for wallet {name} have waited 18 hours for review."), problem);
        _time.Advance(TimeSpan.FromHours(5));
        var later = Assert.Single(await ProblemsAsync());
        Assert.Equal((problem.Key, $"The passport and visa for wallet {name} have waited 23 hours for review."), (later.Key, later.Text)); // the same problem, not a new one

        await People.ApproveAsync(wallet, papers, "officer", Why, None);
        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task PapersWithNothingFound_WaitForThePersonToCome_HoweverLongThatTakes()
    {
        await SendAsync(await SignUpAsync(), NothingFound);

        _time.Advance(TimeSpan.FromDays(120)); // the visa is long over

        Assert.Empty(await ProblemsAsync());
    }

    [Fact]
    public async Task OnlyWhatWaitsNow_IsReported_AndEachWalletOnItsOwn()
    {
        await SignUpAsync(); // and never sent anything
        var approved = await SignUpAsync();
        await People.ApproveAsync(approved, await SendAsync(approved, InPublicOffice), "officer", Why, None);
        var takenBack = await SignUpAsync();
        var approval = await SendAsync(takenBack, "TEST00056");
        await People.ApproveAsync(takenBack, approval, "officer", Why, None);
        await People.RevokeApprovalAsync(takenBack, approval, "officer", Why, None);
        var refused = await SignUpAsync();
        await People.RejectAsync(refused, await SendAsync(refused, OnSanctionsList), "officer", Why, None);
        var again = await SignUpAsync();
        await People.RejectAsync(again, await SendAsync(again, ReportedLost), "officer", Why, None);
        var first = await SignUpAsync();
        var firstPapers = await SendAsync(first, ReportedLost);
        _time.Advance(TimeSpan.FromHours(2));
        var secondPapers = await SendAsync(again, OnSanctionsList);

        _time.Advance(TimeSpan.FromHours(18));

        Assert.Equal([$"wallet-papers:{firstPapers:N}", $"wallet-papers:{secondPapers:N}"], (await ProblemsAsync()).Select(problem => problem.Key));
    }

    [Fact]
    public async Task TheText_SaysNothingOfThePerson()
    {
        var wallet = await SignUpAsync("maya@example.com");
        await SendAsync(wallet, OnSanctionsList);
        _time.Advance(TimeSpan.FromHours(19));

        var text = Assert.Single(await ProblemsAsync()).Text;

        var papers = (await People.GetAsync(wallet, None)).LatestPapers!;
        foreach (var kept in new[] { "maya", "sanction", "found", papers.Name, papers.Nationality, papers.Passport, papers.Visa, papers.Provider, papers.Reference })
        {
            Assert.DoesNotContain(kept, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData("0", 0)]
    public async Task TheWaitingTime_IsTheOneSetForReviews(string setting, int hours)
    {
        await _services.DisposeAsync();
        _services = BuildServices(("Gateway:Alerts:ReviewWarnAfterHours", setting));
        await SendAsync(await SignUpAsync(), InPublicOffice);
        if (hours > 0)
        {
            _time.Advance(TimeSpan.FromHours(hours) - TimeSpan.FromSeconds(1));
            Assert.Empty(await ProblemsAsync());
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Single(await ProblemsAsync());
    }

    [Fact]
    public async Task TheGatewaysOwnAlertCheck_IncludesThem_NextToEverythingItAlreadyWatches()
    {
        var papers = await SendAsync(await SignUpAsync(), InPublicOffice);
        _time.Advance(TimeSpan.FromHours(19));

        var all = await _services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(all, problem => problem.Key == $"wallet-papers:{papers:N}");
    }

    private Task<Guid> SignUpAsync(string? address = null) =>
        _services.GetRequiredService<IWalletHolderStore>().SignUpAsync(address ?? $"{Guid.NewGuid():N}@example.com", _time.GetUtcNow());

    private async Task<Guid> SendAsync(Guid wallet, string passport) => (await People.SendPapersAsync(wallet, passport, Visa, None)).LatestPapers!.CheckId;

    private async Task<IReadOnlyList<AlertProblem>> ProblemsAsync() =>
        await _services.GetServices<IAlertCheck>().OfType<WalletPapersAlertChecks>().Single().FindAsync(None);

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
        return services.BuildServiceProvider(validateScopes: true);
    }
}
