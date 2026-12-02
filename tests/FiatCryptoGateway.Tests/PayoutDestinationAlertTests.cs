using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>What the alert check finds among the accounts merchants want to be paid into, with the clock moved on.</summary>
public sealed class PayoutDestinationAlertTests
{
    private const string Merchant = "Acme Foods Private Limited";
    private const string Ifsc = SandboxBeneficiaries.TestIfsc;
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ADestinationWaitingForAReviewer_IsReportedOnceItHasWaitedLong_UntilItIsDecided()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, "Main account", None);
        Assert.Empty(await ProblemsAsync(services));

        time.Advance(TimeSpan.FromHours(18) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(services));
        time.Advance(TimeSpan.FromSeconds(1));
        var problem = Assert.Single(await ProblemsAsync(services));

        Assert.Equal(($"payout-destination:{destination.DestinationId:N}", AlertSeverity.Warning), (problem.Key, problem.Severity));
        Assert.Equal("A new bank account for client-a to be paid into has waited 18 hours for review.", problem.Text);
        time.Advance(TimeSpan.FromHours(5));
        var later = Assert.Single(await ProblemsAsync(services));
        Assert.Equal((problem.Key, "A new bank account for client-a to be paid into has waited 23 hours for review."), (later.Key, later.Text));   // the same problem, not a new one

        await payouts.RejectAsync(destination.DestinationId, "officer", "Not the merchant's.", None);
        Assert.Empty(await ProblemsAsync(services));
    }

    [Fact]
    public async Task AnApprovedDestination_IsNoLongerReported()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankSimilar, Ifsc, null, None);
        time.Advance(TimeSpan.FromHours(30));
        Assert.Single(await ProblemsAsync(services));

        await payouts.ApproveAsync(destination.DestinationId, "officer", "The proprietor's own account.", None);

        Assert.Empty(await ProblemsAsync(services));
    }

    [Fact]
    public async Task ADestinationInTheMerchantsOwnName_IsNeverReported_ItIsNotWaitingForAnyone()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);

        time.Advance(TimeSpan.FromDays(10));

        Assert.Empty(await ProblemsAsync(services));
    }

    [Fact]
    public async Task AUpiAddress_IsNamedAsOne_AndEveryDestinationIsReportedOnItsOwn()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (upi, _) = await payouts.RegisterUpiAddressAsync("client-b", Merchant, SandboxBeneficiaries.UpiBlocked, null, None);
        var (bank, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);

        time.Advance(TimeSpan.FromHours(20));

        var problems = await ProblemsAsync(services);
        Assert.Equal(2, problems.Count);
        Assert.Equal(
            [
                $"payout-destination:{upi.DestinationId:N}|A new UPI address for client-b to be paid into has waited 20 hours for review.",
                $"payout-destination:{bank.DestinationId:N}|A new bank account for client-a to be paid into has waited 20 hours for review.",
            ],
            problems.Select(problem => $"{problem.Key}|{problem.Text}"));
    }

    [Fact]
    public async Task TheText_CarriesNoBankDetailAndNoNameFromTheBank()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, "Treasury account", None);
        time.Advance(TimeSpan.FromHours(19));

        var text = Assert.Single(await ProblemsAsync(services)).Text;

        foreach (var private_ in new[] { "Unrelated", "Holder", SandboxBeneficiaries.BankDifferent, "XXXX0003", "Test Bank", "Treasury", destination.Reference, SandboxBeneficiaries.Provider, Merchant })
        {
            Assert.DoesNotContain(private_, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheWaitingTime_IsTheOneConfiguredForReviews()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time, new Dictionary<string, string?> { ["Gateway:Alerts:ReviewWarnAfterHours"] = "2" });
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiDifferent, null, None);

        time.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        Assert.Empty(await ProblemsAsync(services));
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.Single(await ProblemsAsync(services));
    }

    [Fact]
    public async Task WithTheWarningSwitchedOff_ADestinationIsReportedAsSoonAsItIsWaiting()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), new Dictionary<string, string?> { ["Gateway:Alerts:ReviewWarnAfterHours"] = "0" });
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiDifferent, null, None);

        Assert.Single(await ProblemsAsync(services));
    }

    [Fact]
    public async Task TheGatewaysOwnAlertCheck_IncludesThem_NextToEverythingItAlreadyWatches()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);
        time.Advance(TimeSpan.FromHours(19));

        var all = await services.GetRequiredService<IAlertSource>().FindAsync(None);

        Assert.Contains(all, problem => problem.Key == $"payout-destination:{destination.DestinationId:N}");
    }

    private static async Task<IReadOnlyList<AlertProblem>> ProblemsAsync(ServiceProvider services)
    {
        var check = services.GetServices<IAlertCheck>().OfType<PayoutDestinationAlertChecks>().Single();
        return await check.FindAsync(None);
    }

    private static ServiceProvider BuildServices(TimeProvider time, Dictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?> { ["Gateway:Fiat:Provider"] = "SandboxPartner" };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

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
