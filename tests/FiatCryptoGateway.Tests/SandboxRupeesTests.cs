using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>The simulated exchange that buys the customer's stablecoin for rupees.</summary>
public sealed class SandboxExchangeTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ASale_IsOfEverythingTheCustomerPaid_AtTheMarketLessSlippage()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var exchange = new SandboxExchange(new SandboxPriceFeed(time), time);
        var payment = CryptoFixtures.RupeePayment();                           // 10,000 rupees, paid as 118 USDC

        var sale = await exchange.SellAsync(payment, None);

        Assert.Equal((SandboxExchange.ProviderName, $"sale_{payment.PaymentId:N}", payment.PaymentId, Fixtures.Start), (sale.Provider, sale.ExecutionId, sale.PaymentId, sale.ExecutedAt));
        Assert.Equal(payment.Quote.PayAmount, sale.Sold);
        Assert.Equal("9990.00", sale.Proceeds.ToFixedString());                // 10,000 less 0.1%, exactly
        Assert.Equal(Fixtures.Inr, sale.Proceeds.Asset);
        Assert.Equal(84.66m, Math.Round(sale.Rate, 2));                          // rupees for one USDC
        Assert.Equal(10, SandboxExchange.SlippageBasisPoints);
    }

    [Fact]
    public async Task ASale_FitsThePaymentItIsRecordedOn()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var exchange = new SandboxExchange(new SandboxPriceFeed(time), time);
        var payment = CryptoFixtures.RupeeReadyToSell();

        payment.RecordSale(await exchange.SellAsync(payment, None), Fixtures.Start.AddMinutes(4));

        Assert.Equal(CryptoPaymentStatus.Sold, payment.Status);
    }

    [Fact]
    public async Task AskedAgain_ForTheSamePayment_ItReturnsTheSameSale_AndSellsNothingMore()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var exchange = new SandboxExchange(new SandboxPriceFeed(time), time);
        var payment = CryptoFixtures.RupeePayment();
        var first = await exchange.SellAsync(payment, None);
        time.Advance(TimeSpan.FromMinutes(5));

        var again = await exchange.SellAsync(payment, None);

        Assert.Equal(first, again);
        Assert.Equal(Fixtures.Start, again.ExecutedAt);                          // the first moment, not this one
        Assert.Equal(1, exchange.SaleCount);
        await exchange.SellAsync(CryptoFixtures.RupeePayment(), None);
        Assert.Equal(2, exchange.SaleCount);
    }

    [Fact]
    public async Task AskedAgain_ItAnswersFromTheSaleItMade_EvenWhenThePricesCannotBeHad()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var prices = new SwitchablePriceFeed(new SandboxPriceFeed(time));
        var exchange = new SandboxExchange(prices, time);
        var payment = CryptoFixtures.RupeePayment();
        var first = await exchange.SellAsync(payment, None);

        prices.Down = true;

        Assert.Equal(first, await exchange.SellAsync(payment, None));
        await Assert.ThrowsAsync<TimeoutException>(() => exchange.SellAsync(CryptoFixtures.RupeePayment(), None));     // a new sale needs the market
        Assert.Equal(1, exchange.SaleCount);
    }

    [Fact]
    public async Task ABiggerPayment_GetsProportionallyMore_RoundedDownToAPaisa()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var exchange = new SandboxExchange(new SandboxPriceFeed(time), time);
        var payment = CryptoFixtures.RupeePayment(CryptoFixtures.RupeeQuote(1_234.57m));          // 14.567926 USDC

        var sale = await exchange.SellAsync(payment, None);

        Assert.Equal(payment.Quote.PayAmount, sale.Sold);
        Assert.Equal("1233.33", sale.Proceeds.ToFixedString());                  // 0.1% below 1,234.57 is 1,233.3355: the exchange never pays a fraction of a paisa more
    }

    [Fact]
    public async Task OnlyAPaymentSettledInRupees_CanBeSold()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var exchange = new SandboxExchange(new SandboxPriceFeed(time), time);

        await Assert.ThrowsAsync<InvalidOperationException>(() => exchange.SellAsync(CryptoFixtures.Payment(), None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => exchange.SellAsync(null!, None));
        Assert.Equal(0, exchange.SaleCount);
        Assert.Equal("sandbox-exchange", exchange.Name);
    }
}

/// <summary>A price feed a test can take down, as a real one sometimes is.</summary>
public sealed class SwitchablePriceFeed(IPriceFeed inner) : IPriceFeed
{
    public bool Down { get; set; }

    public Task<IReadOnlyList<PriceObservation>> GetRouteAsync(AssetId source, AssetId destination, CancellationToken cancellationToken) =>
        Down ? throw new TimeoutException("The price feed did not answer.") : inner.GetRouteAsync(source, destination, cancellationToken);
}

/// <summary>The simulated payout network: each rail's time and charge, idempotent sends, and the accounts that fail.</summary>
public sealed class SandboxPayoutNetworkTests
{
    private const string Merchant = "Acme Foods Private Limited";
    private static readonly CancellationToken None = CancellationToken.None;

    public static TheoryData<PayoutRail, int, decimal> Rails => new()
    {
        { PayoutRail.Upi, 0, 0m },
        { PayoutRail.Imps, 60, 5m },
        { PayoutRail.Rtgs, 300, 25m },
        { PayoutRail.Neft, 1_800, 2m },
    };

    [Theory]
    [MemberData(nameof(Rails))]
    public void EachNetwork_HasItsOwnTimeAndCharge(PayoutRail rail, int seconds, decimal charge)
    {
        Assert.Equal((TimeSpan.FromSeconds(seconds), charge), (SandboxPayoutNetwork.ProcessingTime(rail), SandboxPayoutNetwork.Charge(rail)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxPayoutNetwork.ProcessingTime((PayoutRail)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxPayoutNetwork.Charge((PayoutRail)99));
    }

    [Theory]
    [MemberData(nameof(Rails))]
    public async Task AcceptsAPayout_ThenReportsItPendingUntilItsTimeIsUp_ThenCompleted(PayoutRail rail, int seconds, decimal charge)
    {
        var (network, _, time, reference) = await SetUpAsync(rail);
        var sent = await network.SendAsync(Request(reference, rail), None);

        Assert.Equal((SandboxPayoutNetwork.ProviderName, Fixtures.Start, charge), (sent.Provider, sent.InitiatedAt, sent.NetworkFeePaid.Amount));
        Assert.Equal(Fixtures.Inr, sent.NetworkFeePaid.Asset);
        Assert.Matches("^UTR[0-9A-F]{12}$", sent.Reference);
        if (seconds > 0)
        {
            time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
            Assert.Equal(new PayoutProgress(PayoutOutcome.Pending, null, null), await network.GetProgressAsync(sent.Reference, None));
            time.Advance(TimeSpan.FromTicks(1));
        }

        Assert.Equal(
            new PayoutProgress(PayoutOutcome.Completed, Fixtures.Start.AddSeconds(seconds), null),
            await network.GetProgressAsync(sent.Reference, None));
    }

    [Fact]
    public async Task TheSameAttempt_AskedAgain_IsSentOnce_AndALaterAttemptIsSentAgain()
    {
        var (network, _, time, reference) = await SetUpAsync(PayoutRail.Imps);
        var request = Request(reference, PayoutRail.Imps);

        var first = await network.SendAsync(request, None);
        time.Advance(TimeSpan.FromMinutes(7));
        var again = await network.SendAsync(request, None);
        var second = await network.SendAsync(request with { Attempt = 2 }, None);
        var other = await network.SendAsync(request with { PaymentId = Guid.NewGuid() }, None);

        Assert.Equal(first, again);
        Assert.Equal(Fixtures.Start, again.InitiatedAt);                         // the first moment, not the moment it was asked again
        Assert.Equal(Fixtures.Start.AddMinutes(7), second.InitiatedAt);
        Assert.Equal(3, new[] { first.Reference, second.Reference, other.Reference }.Distinct().Count());
        Assert.Equal(3, network.PayoutCount);
    }

    [Fact]
    public async Task AnAttempt_IsTakenForTheFirstBeneficiaryItIsAskedFor_AndTheAnswerNamesThatOneFromThenOn()
    {
        var (network, directory, _, first) = await SetUpAsync(PayoutRail.Imps);
        var second = await ReferenceAsync(directory, SandboxBeneficiaries.BankMatchingOther, upi: false);
        var request = Request(first, PayoutRail.Imps);

        var taken = await network.SendAsync(request, None);
        var elsewhere = await network.SendAsync(request with { BeneficiaryReference = second }, None);
        var next = await network.SendAsync(request with { Attempt = 2, BeneficiaryReference = second }, None);

        Assert.Equal((first, taken), (taken.BeneficiaryReference, elsewhere));
        Assert.Equal((second, 2), (next.BeneficiaryReference, network.PayoutCount));
    }

    [Fact]
    public async Task AReference_IsTheSameWhateverTheTime_ForTheSamePaymentAndAttempt()
    {
        var (first, _, _, firstReference) = await SetUpAsync(PayoutRail.Upi);
        var (second, _, time, secondReference) = await SetUpAsync(PayoutRail.Upi);
        var request = Request(firstReference, PayoutRail.Upi);

        var one = await first.SendAsync(request, None);
        time.Advance(TimeSpan.FromHours(3));
        var two = await second.SendAsync(request with { BeneficiaryReference = secondReference }, None);

        Assert.Equal(one.Reference, two.Reference);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APayoutToAnAccountThatReturnsPayouts_FailsOnceItsTimeIsUp_EveryTime(bool upi)
    {
        var rail = upi ? PayoutRail.Upi : PayoutRail.Imps;
        var (network, _, time, reference) = await SetUpAsync(rail, upi ? SandboxBeneficiaries.UpiPayoutReturned : SandboxBeneficiaries.BankPayoutReturned);

        var first = await network.SendAsync(Request(reference, rail), None);
        var retry = await network.SendAsync(Request(reference, rail) with { Attempt = 2 }, None);
        time.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(new PayoutProgress(PayoutOutcome.Failed, Fixtures.Start.Add(SandboxPayoutNetwork.ProcessingTime(rail)), "BENEFICIARY_RETURNED"), await network.GetProgressAsync(first.Reference, None));
        Assert.Equal("BENEFICIARY_RETURNED", (await network.GetProgressAsync(retry.Reference, None)).FailureCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APayoutToAnAccountWhoseFirstTryTimesOut_FailsOnce_AndTheRetryGoesThrough(bool upi)
    {
        var rail = upi ? PayoutRail.Upi : PayoutRail.Imps;
        var (network, _, time, reference) = await SetUpAsync(rail, upi ? SandboxBeneficiaries.UpiPayoutFailsOnce : SandboxBeneficiaries.BankPayoutFailsOnce);

        var first = await network.SendAsync(Request(reference, rail), None);
        var retry = await network.SendAsync(Request(reference, rail) with { Attempt = 2 }, None);
        var third = await network.SendAsync(Request(reference, rail) with { Attempt = 3 }, None);
        time.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal((PayoutOutcome.Failed, "NETWORK_TIMEOUT"), Outcome(await network.GetProgressAsync(first.Reference, None)));
        Assert.Equal((PayoutOutcome.Completed, null), Outcome(await network.GetProgressAsync(retry.Reference, None)));
        Assert.Equal((PayoutOutcome.Completed, null), Outcome(await network.GetProgressAsync(third.Reference, None)));
    }

    [Fact]
    public async Task APayoutThatIsNotOneTheNetworkCanSend_IsRefused()
    {
        var (network, directory, _, bank) = await SetUpAsync(PayoutRail.Imps);
        var upi = await ReferenceAsync(directory, SandboxBeneficiaries.UpiMatching, upi: true);
        var request = Request(bank, PayoutRail.Imps);

        await Assert.ThrowsAsync<InvalidOperationException>(() => network.SendAsync(request with { BeneficiaryReference = "bnf_unknown" }, None));      // nobody it knows
        await Assert.ThrowsAsync<InvalidOperationException>(() => network.SendAsync(request with { Rail = PayoutRail.Upi }, None));                      // UPI goes to an address
        await Assert.ThrowsAsync<InvalidOperationException>(() => network.SendAsync(request with { BeneficiaryReference = upi }, None));                 // a bank transfer goes to an account
        await Assert.ThrowsAsync<InvalidOperationException>(() => network.SendAsync(request with { Amount = Money.Zero(Fixtures.Inr) }, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => network.SendAsync(request with { Amount = new Money(100m, Fixtures.Usd) }, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => network.SendAsync(request with { Attempt = 0 }, None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => network.SendAsync(null!, None));
        Assert.Equal(0, network.PayoutCount);
        Assert.Equal("sandbox-payout-network", network.Name);
    }

    [Fact]
    public async Task AUpiPayout_GoesToAnAddress_AndTheOtherNetworksToAnAccount()
    {
        var (network, directory, _, bank) = await SetUpAsync(PayoutRail.Neft);
        var upi = await ReferenceAsync(directory, SandboxBeneficiaries.UpiMatching, upi: true);

        foreach (var rail in new[] { PayoutRail.Imps, PayoutRail.Neft, PayoutRail.Rtgs })
        {
            await network.SendAsync(Request(bank, rail) with { Attempt = (int)rail + 1 }, None);
        }

        await network.SendAsync(Request(upi, PayoutRail.Upi), None);
        Assert.Equal(4, network.PayoutCount);
    }

    [Fact]
    public async Task ThePayoutOfAnUnknownReference_CannotBeFollowed()
    {
        var (network, _, _, _) = await SetUpAsync(PayoutRail.Imps);

        await Assert.ThrowsAsync<InvalidOperationException>(() => network.GetProgressAsync("UTR000000000000", None));
    }

    [Fact]
    public async Task TheNewTestAccounts_AreInTheMerchantsOwnName_SoTheyAreApprovedLikeTheFirst()
    {
        var directory = new SandboxBeneficiaryDirectory();

        foreach (var account in new[] { SandboxBeneficiaries.BankPayoutReturned, SandboxBeneficiaries.BankPayoutFailsOnce })
        {
            var check = (await directory.CheckAsync(BeneficiaryDetails.Bank(account, SandboxBeneficiaries.TestIfsc), Merchant, None))!;
            Assert.Equal((PayoutDestinationKind.BankAccount, Merchant, DestinationRisk.Low), (check.Kind, check.HolderName, check.Risk));
            Assert.Equal(NameMatch.Matched, NameMatcher.Compare(Merchant, check.HolderName));
        }

        foreach (var address in new[] { SandboxBeneficiaries.UpiPayoutReturned, SandboxBeneficiaries.UpiPayoutFailsOnce })
        {
            var check = (await directory.CheckAsync(BeneficiaryDetails.Upi(address), Merchant, None))!;
            Assert.Equal((PayoutDestinationKind.UpiAddress, Merchant, DestinationRisk.Low), (check.Kind, check.HolderName, check.Risk));
        }
    }

    [Fact]
    public async Task TheDirectory_RemembersWhatItHasChecked_AndNothingElse()
    {
        var directory = new SandboxBeneficiaryDirectory();

        var bank = (await directory.CheckAsync(BeneficiaryDetails.Bank(SandboxBeneficiaries.BankPayoutReturned, SandboxBeneficiaries.TestIfsc), Merchant, None))!;
        var upi = (await directory.CheckAsync(BeneficiaryDetails.Upi(SandboxBeneficiaries.UpiPayoutFailsOnce), Merchant, None))!;
        var plain = (await directory.CheckAsync(BeneficiaryDetails.Bank(SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.TestIfsc), Merchant, None))!;

        Assert.Equal(new KnownBeneficiary(PayoutDestinationKind.BankAccount, PayoutBehavior.Returned), directory.Describe(bank.Reference));
        Assert.Equal(new KnownBeneficiary(PayoutDestinationKind.UpiAddress, PayoutBehavior.FailsOnce), directory.Describe(upi.Reference));
        Assert.Equal(new KnownBeneficiary(PayoutDestinationKind.BankAccount, PayoutBehavior.Normal), directory.Describe(plain.Reference));
        Assert.Null(directory.Describe("bnf_never_checked"));
    }

    [Fact]
    public async Task TheSandbox_RegistersOneExchangeAndOneNetwork_AndTheNetworkKnowsWhomTheGatewayHasChecked()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Gateway:Fiat:Provider"] = "SandboxPartner" }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new ManualTimeProvider(Fixtures.Start));
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var payouts = provider.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.TestIfsc, null, None);

        Assert.IsType<SandboxExchange>(provider.GetRequiredService<IExchangeProvider>());
        Assert.Same(provider.GetRequiredService<IExchangeProvider>(), provider.GetRequiredService<SandboxExchange>());
        Assert.IsType<SandboxPayoutNetwork>(provider.GetRequiredService<IPayoutNetwork>());
        Assert.Same(provider.GetRequiredService<IPayoutNetwork>(), provider.GetRequiredService<SandboxPayoutNetwork>());
        Assert.Same(provider.GetRequiredService<IBeneficiaryDirectory>(), provider.GetRequiredService<SandboxBeneficiaryDirectory>());
        var sent = await provider.GetRequiredService<IPayoutNetwork>().SendAsync(Request(destination.Reference, PayoutRail.Imps), None);      // the reference the service stored is one the network knows
        Assert.Equal(SandboxPayoutNetwork.ProviderName, sent.Provider);
    }

    private static (PayoutOutcome, string?) Outcome(PayoutProgress progress) => (progress.Outcome, progress.FailureCode);

    private static PayoutRequest Request(string reference, PayoutRail rail) =>
        new(Guid.Parse("00000000-0000-0000-0000-0000000000aa"), 1, rail, new Money(9_773m, Fixtures.Inr), reference, "Test Bank XXXX0001");

    private static async Task<(SandboxPayoutNetwork Network, SandboxBeneficiaryDirectory Directory, ManualTimeProvider Time, string Reference)> SetUpAsync(
        PayoutRail rail, string? account = null)
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var directory = new SandboxBeneficiaryDirectory();
        var network = new SandboxPayoutNetwork(directory, Fixtures.Catalog, time);
        var upi = rail == PayoutRail.Upi;
        var reference = await ReferenceAsync(directory, account ?? (upi ? SandboxBeneficiaries.UpiMatching : SandboxBeneficiaries.BankMatching), upi);
        return (network, directory, time, reference);
    }

    private static async Task<string> ReferenceAsync(SandboxBeneficiaryDirectory directory, string account, bool upi)
    {
        var details = upi ? BeneficiaryDetails.Upi(account) : BeneficiaryDetails.Bank(account, SandboxBeneficiaries.TestIfsc);
        return (await directory.CheckAsync(details, Merchant, None))!.Reference;
    }
}
