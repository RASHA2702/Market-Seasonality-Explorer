using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Screening a payment when a partner gives no answer: a person decides, and the gateway never approves it by default.</summary>
public sealed class ComplianceScreeningServiceTests
{
    private const string Customers = "the customer directory";
    private const string Wallets = "the wallet screening";

    private readonly LogSink _log = new();

    [Theory]
    [InlineData(Customers, typeof(HttpRequestException))]
    [InlineData(Customers, typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    [InlineData(Wallets, typeof(HttpRequestException))]
    [InlineData(Wallets, typeof(TaskCanceledException))]
    public async Task APartnerThatDoesNotAnswer_LeavesThePaymentForAPerson(string partner, Type error)
    {
        var decision = await ScreenAsync(partner, Failures.Of(error), CancellationToken.None);

        Assert.Equal((ComplianceOutcome.ManualReview, "fail-closed"), (decision.Outcome, decision.Screener));
        Assert.Equal(["SCREENING_UNAVAILABLE"], decision.Reasons);
        Assert.Contains(error.Name, Assert.Single(_log.Lines), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Customers)]
    [InlineData(Wallets)]
    public async Task AScreeningThatIsGivenUp_DecidesNothing(string partner)
    {
        using var caller = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScreenAsync(partner, Failures.GivenUpBy(caller), caller.Token));

        Assert.Empty(_log.Lines);
    }

    /// <summary>Screens a payment that would be approved if <paramref name="silent"/> answered.</summary>
    private Task<ComplianceDecision> ScreenAsync(string silent, Func<Exception> failure, CancellationToken cancellationToken)
    {
        ICustomerDirectory customers = silent == Customers ? new UnreachableCustomerDirectory(failure) : new SandboxCustomerDirectory();
        IWalletScreening wallets = silent == Wallets ? new UnreachableWalletScreening(failure) : new SandboxWalletScreening();
        var screening = new ComplianceScreeningService(
            customers,
            wallets,
            [],
            Options.Create(new ComplianceOptions()),
            new ManualTimeProvider(Fixtures.Start),
            new CapturingLogger<ComplianceScreeningService>(_log));
        return screening.ScreenAsync(
            Guid.NewGuid(),
            Fixtures.ClientId,
            SandboxCustomerDirectory.Verified,
            Fixtures.Usdc,
            Fixtures.Address,
            new Money(118m, Fixtures.Usd),
            cancellationToken);
    }

    private sealed class UnreachableCustomerDirectory(Func<Exception> failure) : ICustomerDirectory
    {
        public Task<CustomerProfile?> FindAsync(string clientId, string customerId, CancellationToken cancellationToken) => throw failure();
    }
}
