using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>What the alert check finds among the businesses merchants sent, with the clock moved on.</summary>
public sealed class BusinessCheckAlertTests
{
    private const string Globex = "globex";
    private const string Name = "Globex Tea";
    private const string Why = "Checked.";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ABusinessWaitingForAReviewer_IsReportedOnceItHasWaitedLong_UntilItIsDecided()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        await OpenAsync(services, Globex);
        time.Advance(TimeSpan.FromDays(2)); // its account is older than what it sent
        var sent = await Businesses(services).SendAsync(Globex, SandboxBusinesses.DifferentName, None);
        Assert.Empty(await ProblemsAsync(services));

        time.Advance(TimeSpan.FromHours(18) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(services));
        time.Advance(TimeSpan.FromSeconds(1));
        var problem = Assert.Single(await ProblemsAsync(services));

        Assert.Equal(
            new AlertProblem($"merchant-business:{sent.CheckId:N}", AlertSeverity.Warning, "The business of merchant globex has waited 18 hours for review."), problem);
        time.Advance(TimeSpan.FromHours(5));
        var later = Assert.Single(await ProblemsAsync(services));
        Assert.Equal((problem.Key, "The business of merchant globex has waited 23 hours for review."), (later.Key, later.Text)); // the same problem, not a new one

        await Businesses(services).ApproveAsync(Globex, sent.CheckId, "officer", Why, None);
        Assert.Empty(await ProblemsAsync(services));
    }

    [Fact]
    public async Task OnlyWhatWaitsNow_IsReported_AndEachMerchantOnItsOwn()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        foreach (var id in new[] { "verified", "refused", "taken-back", "nothing-sent", "again", Globex })
        {
            await OpenAsync(services, id);
        }

        await Businesses(services).SendAsync("verified", SandboxBusinesses.Clean, None);
        var refused = await Businesses(services).SendAsync("refused", SandboxBusinesses.OnSanctionsList, None);
        await Businesses(services).RejectAsync("refused", refused.CheckId, "officer", Why, None);
        var approved = await Businesses(services).SendAsync("taken-back", SandboxBusinesses.Clean, None);
        await Businesses(services).RevokeApprovalAsync("taken-back", approved.CheckId, "officer", Why, None);
        var first = await Businesses(services).SendAsync("again", SandboxBusinesses.DifferentName, None);
        await Businesses(services).RejectAsync("again", first.CheckId, "officer", Why, None);
        var waiting = await Businesses(services).SendAsync(Globex, SandboxBusinesses.SimilarName, None);
        time.Advance(TimeSpan.FromHours(2));
        var second = await Businesses(services).SendAsync("again", SandboxBusinesses.AddressNotConfirmed, None);

        time.Advance(TimeSpan.FromHours(18));

        Assert.Equal(
            new[]
            {
                $"merchant-business:{second.CheckId:N}|The business of merchant again has waited 18 hours for review.",
                $"merchant-business:{waiting.CheckId:N}|The business of merchant globex has waited 20 hours for review.",
            }.Order(StringComparer.Ordinal),
            (await ProblemsAsync(services)).Select(problem => $"{problem.Key}|{problem.Text}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheText_SaysNothingOfTheBusiness()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        await OpenAsync(services, Globex);
        var sent = await Businesses(services).SendAsync(Globex, SandboxBusinesses.OnSanctionsList, None);
        time.Advance(TimeSpan.FromHours(19));

        var text = Assert.Single(await ProblemsAsync(services)).Text;

        foreach (var kept in new[] { Name, "sanction", SandboxBusinesses.OnSanctionsList, sent.Registration, sent.Provider, sent.Reference })
        {
            Assert.DoesNotContain(kept, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData("0", 0)]
    public async Task TheWaitingTime_IsTheOneSetForReviews(string setting, int hours)
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time, ("Gateway:Alerts:ReviewWarnAfterHours", setting));
        await OpenAsync(services, Globex);
        await Businesses(services).SendAsync(Globex, SandboxBusinesses.DifferentName, None);
        if (hours > 0)
        {
            time.Advance(TimeSpan.FromHours(hours) - TimeSpan.FromSeconds(1));
            Assert.Empty(await ProblemsAsync(services));
            time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Single(await ProblemsAsync(services));
    }

    [Fact]
    public async Task TheGatewaysOwnAlertCheck_IncludesThem_NextToEverythingItAlreadyWatches()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        await OpenAsync(services, Globex);
        var sent = await Businesses(services).SendAsync(Globex, SandboxBusinesses.DifferentName, None);
        time.Advance(TimeSpan.FromHours(19));

        var all = await services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(all, problem => problem.Key == $"merchant-business:{sent.CheckId:N}");
    }

    private static BusinessVerification Businesses(ServiceProvider services) => services.GetRequiredService<BusinessVerification>();

    private static Task<Merchant> OpenAsync(ServiceProvider services, string clientId) => services.GetRequiredService<MerchantRegistry>()
        .OpenAsync(clientId, Name, MerchantFeeTerms.None, MerchantScheduleTerms.None, "officer", Why, None);

    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(ServiceProvider services)
    {
        var check = services.GetServices<IAlertCheck>().OfType<BusinessCheckAlertChecks>().Single();
        return await check.FindAsync(None);
    }

    private static ServiceProvider BuildServices(TimeProvider time, params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value);
        values["Gateway:Fiat:Provider"] = "SandboxPartner";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton(time);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        return services.BuildServiceProvider(validateScopes: true);
    }
}
