using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>The whole pay-in flow through the real services, the sandbox custody partner and the simulated chain.</summary>
public sealed partial class CryptoPaymentServiceTests : IDisposable
{
    private const string Client = "client-a";
    private const string Merchant = "0x1111111111111111111111111111111111111111";
    private const string Payer = "0x2222222222222222222222222222222222222222";
    private const int Required = 12;       // blocks for Ethereum in the sandbox
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly LockWatch _locks = new(new InMemoryOrderLocks());
    private readonly ServiceProvider _services;

    public CryptoPaymentServiceTests()
    {
        // New settlement wallets are usable at once here; the cooling-off period has its own tests.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Gateway:Settlement:CoolingOffHours"] = "0",
                ["Gateway:Fiat:Provider"] = "SandboxPartner",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        services.RemoveAll<IOrderLocks>();
        services.AddSingleton<IOrderLocks>(_locks);
        services.AddCryptoPayments(configuration);
        services.AddSingleton<FlakyDeposits>();
        services.AddSingleton<ICryptoPaymentProvider>(provider =>
            new FlakyCryptoProvider(provider.GetRequiredService<SandboxCryptoPaymentProvider>(), provider.GetRequiredService<FlakyDeposits>()));
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    private CryptoPaymentService Service => _services.GetRequiredService<CryptoPaymentService>();

    private SandboxChain Chain => _services.GetRequiredService<SandboxChain>();

    private ILedgerStore Ledger => _services.GetRequiredService<ILedgerStore>();

    private static Asset Usdc => Fixtures.Usdc;

    public void Dispose() => _services.Dispose();

    // ---- the whole journey ----

    [Fact]
    public async Task FullFlow_PaysTheMerchantAndBalancesTheLedger()
    {
        var payment = await CreateAsync(10_000m);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        Assert.Equal("118.000000", payment.Quote.PayAmount.ToFixedString());
        Assert.True(_services.GetRequiredService<ICustodyProvider>().IsValidAddress(Usdc, payment.DepositAddress!));

        await SendDepositAsync(payment);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.Confirming, payment.Status);

        Chain.Mine(Required - 1);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.Confirming, Required - 1), (payment.Status, payment.Deposit!.Confirmations));

        Chain.Mine(1);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);      // received, screened, approved and sent in one go

        Chain.Mine(Required - 1);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.SettlementSent, Required - 1), (payment.Status, payment.SettlementConfirmations));

        Chain.Mine(1);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);

        var terms = CryptoFixtures.Terms(payment);
        var toMerchant = Assert.Single(Chain.TransfersTo(Merchant, Usdc));
        Assert.Equal((terms.Amount, payment.DepositAddress), (toMerchant.Amount, toMerchant.From));
        Assert.Equal("114.411400", terms.Amount.ToFixedString());

        var entries = await Ledger.ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], entries.Select(entry => entry.Kind));
        AssertBalancedAndCustomerCleared(LedgerBalances.Compute(entries));
    }

    [Fact]
    public async Task ProcessingAgainAndAgain_NeverSendsOrBooksTwice()
    {
        var payment = await PayInFullAsync(10_000m);

        await Service.ProcessAsync(payment.PaymentId, None);
        await Service.ProcessPendingAsync(None);
        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Single(Chain.TransfersTo(Merchant, Usdc));
        Assert.Equal(3, (await Ledger.ListAsync(payment.PaymentId, None)).Count);        // received, due and sent: each once
    }

    [Fact]
    public async Task OnlyTheFirstTransfer_DecidesThePayment()
    {
        var payment = await CreateAsync(10_000m);
        var first = await SendDepositAsync(payment);
        _time.Advance(TimeSpan.FromSeconds(1));
        await SendDepositAsync(payment, new Money(5m, Usdc), from: "0x3333333333333333333333333333333333333333");

        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(first.Hash, payment.Deposit!.TransactionHash);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
        Assert.Single(await Ledger.ListAsync(payment.PaymentId, None), entry => entry.Kind == "CRYPTO_RECEIVED");
    }

    // ---- wrong deposits are refunded ----

    [Theory]
    [InlineData("-0.000001")]
    [InlineData("0.000001")]
    [InlineData("-50")]
    [InlineData("25")]
    public async Task ADepositOfTheWrongAmount_IsRefundedToThePayerLessTheNetworkFee(string difference)
    {
        var payment = await CreateAsync(10_000m);
        var amount = new Money(payment.Quote.PayAmount.Amount + decimal.Parse(difference, System.Globalization.CultureInfo.InvariantCulture), Usdc);
        await SendDepositAsync(payment, amount);
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
        Assert.Equal("DEPOSIT_AMOUNT_MISMATCH", payment.Events.Single(step => step.To == CryptoPaymentStatus.RefundPending).Reason);
        var refund = Assert.Single(Chain.TransfersTo(Payer, Usdc));
        Assert.Equal(amount.Subtract(new Money(1.5m, Usdc)), refund.Amount);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));

        var entries = await Ledger.ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_REFUNDED"], entries.Select(entry => entry.Kind));
        var balances = LedgerBalances.Compute(entries);
        Assert.All(balances.Where(balance => balance.Account == "liabilities:funds_held_for_customers"), balance => Assert.Equal(0m, balance.DebitMinusCredit));
    }

    [Fact]
    public async Task ADepositTooSmallToBeWorthRefunding_WaitsForAPerson()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment, new Money(1.2m, Usdc));            // the network would charge 1.5 to send it back
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);
        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.RefundPending, payment.Status);
        Assert.Empty(Chain.TransfersTo(Payer, Usdc));
        Assert.Equal(["CRYPTO_RECEIVED"], (await Ledger.ListAsync(payment.PaymentId, None)).Select(entry => entry.Kind));
    }

    [Fact]
    public async Task ADepositInAnotherAsset_IsNotMatchedToThePayment()
    {
        var payment = await CreateAsync(10_000m);
        Chain.Send(Payer, payment.DepositAddress!, new Money(118m, CryptoFixtures.Usdt));
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        Assert.Null(payment.Deposit);
    }

    // ---- time ----

    [Fact]
    public async Task AnUnpaidPayment_ExpiresAfterItsWindow()
    {
        var payment = await CreateAsync(10_000m);

        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);

        _time.Advance(TimeSpan.FromMinutes(29));                  // a card payment's 15 minutes are over; a payment in crypto has 30
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);

        _time.Advance(TimeSpan.FromMinutes(2));
        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.Expired, payment.Status);
    }

    [Fact]
    public async Task ADepositSeenInTime_IsHonoured_EvenWhenTheSweepComesLate()
    {
        var payment = await CreateAsync(10_000m);
        _time.Advance(TimeSpan.FromMinutes(29));
        await SendDepositAsync(payment);
        Chain.Mine(Required);
        _time.Advance(TimeSpan.FromMinutes(10));          // the sweep only gets here after the window closed

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
        Assert.DoesNotContain(payment.Events, step => step.To == CryptoPaymentStatus.Expired);
    }

    [Fact]
    public async Task ADepositAfterTheWindow_IsRefunded()
    {
        var payment = await CreateAsync(10_000m);
        _time.Advance(TimeSpan.FromMinutes(31));
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.Expired, payment.Status);

        await SendDepositAsync(payment);
        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
        Assert.Equal("DEPOSIT_AFTER_DEADLINE", payment.Events.Single(step => step.To == CryptoPaymentStatus.RefundPending).Reason);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));
    }

    [Fact]
    public async Task AnExpiredPayment_IsWatchedForLateDepositsForAWhile_ThenLeftAlone()
    {
        var payment = await CreateAsync(10_000m);
        _time.Advance(TimeSpan.FromMinutes(31));
        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Contains(payment.PaymentId, await Store.ListActionableAsync(_time.GetUtcNow() - TimeSpan.FromHours(72), None));

        _time.Advance(TimeSpan.FromHours(73));
        Assert.DoesNotContain(payment.PaymentId, await Store.ListActionableAsync(_time.GetUtcNow() - TimeSpan.FromHours(72), None));

        await SendDepositAsync(payment);                  // too late for the gateway to still be looking
        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.Expired, payment.Status);
    }

    // ---- who may pay, and compliance ----

    [Theory]
    [InlineData(SandboxCustomerDirectory.Unverified, "KYC_REQUIRED")]
    [InlineData(SandboxCustomerDirectory.BlockedCountry, "COUNTRY_NOT_SUPPORTED")]
    [InlineData(SandboxCustomerDirectory.Foreign, "COUNTRY_NOT_SUPPORTED")]
    [InlineData(SandboxCustomerDirectory.SanctionsMatch, "ORDER_NOT_PERMITTED")]
    public async Task IneligibleCustomers_AreRefusedBeforeAnAddressIsGiven(string customer, string code)
    {
        await UseWalletAsync(Merchant);

        var exception = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", customer), None));

        Assert.Equal(code, exception.Code);                // sanctions findings surface only as ORDER_NOT_PERMITTED
        Assert.Equal("This customer or destination cannot use the service for this payment.", exception.Message);
        Assert.Empty(await Store.FindByStatusAsync(Enum.GetValues<CryptoPaymentStatus>(), None));
    }

    [Fact]
    public async Task AnUnknownCustomer_IsNotFound()
    {
        await UseWalletAsync(Merchant);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", "cust_nobody"), None));
    }

    [Fact]
    public async Task ARiskyPayerWallet_HoldsThePaymentForAPerson_AndTheDepositStaysHeldForTheCustomer()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment, from: SandboxWalletScreening.HighRiskAddress);
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.ComplianceReview, payment.Status);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));
        var balances = LedgerBalances.Compute(await Ledger.ListAsync(payment.PaymentId, None));
        Assert.Equal(-118m, balances.Single(balance => balance.Account == "liabilities:funds_held_for_customers").DebitMinusCredit);
    }

    [Fact]
    public async Task ABlockedPayerWallet_IsRejected_AndNothingIsSentAnywhere()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment, from: SandboxWalletScreening.BlockedAddress);
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.ComplianceRejected, payment.Status);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));
        Assert.Empty(Chain.TransfersTo(SandboxWalletScreening.BlockedAddress, Usdc));
    }

    [Fact]
    public async Task AScreeningOutage_HoldsThePaymentRatherThanApprovingIt()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment, from: SandboxWalletScreening.OutageAddress);
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.ComplianceReview, payment.Status);
        Assert.Equal(["SCREENING_UNAVAILABLE"], payment.Compliance!.Reasons);
    }

    [Fact]
    public async Task ALargePayment_WaitsForAPersonBeforeTheMerchantIsPaid()
    {
        var payment = await CreateAsync(500_000m);         // about 5,900 USD, over the 5,000 review threshold
        await SendDepositAsync(payment);
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.ComplianceReview, payment.Status);
        Assert.Empty(Chain.TransfersTo(Merchant, Usdc));
    }

    [Fact]
    public async Task LimitsCountEverythingACustomerPays_ByCryptoAndByOrder()
    {
        // Basic KYC: 1,000 per payment, 2,000 per rolling day. 76,271.19 INR is a little under 900 USD.
        await UseWalletAsync(Merchant);
        var first = await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, first.Status);

        var onRamp = _services.GetRequiredService<OnRampService>();
        var quote = await onRamp.CreateQuoteAsync(Client, new CreateQuoteCommand("USD", 900m, "USDC@ethereum"), None);
        await onRamp.CreateOrderAsync(Client, new CreateOrderCommand(quote.QuoteId, SandboxCustomerDirectory.BasicKyc), None);

        var exception = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None));
        Assert.Equal("DAILY_LIMIT_EXCEEDED", exception.Code);

        _time.Advance(TimeSpan.FromHours(25));
        var later = await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, later.Status);
    }

    [Fact]
    public async Task ExpiredPayments_DoNotCountTowardsLimits()
    {
        await UseWalletAsync(Merchant);
        var first = await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);
        await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);
        _time.Advance(TimeSpan.FromMinutes(31));
        await Service.ProcessAsync(first.PaymentId, None);
        await Service.ProcessPendingAsync(None);

        var third = await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);
        var fourth = await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);

        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, third.Status);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, fourth.Status);
    }

    // ---- creating payments ----

    [Fact]
    public async Task ThePayment_NeedsAnActiveSettlementWalletOnTheSameNetwork()
    {
        await UseWalletAsync(Merchant, "polygon");

        var exception = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, Command(10_000m), None));

        Assert.Equal("NO_SETTLEMENT_WALLET", exception.Code);
    }

    [Theory]
    [InlineData("BTC@bitcoin")]       // not a stablecoin the gateway accepts
    [InlineData("ETH@ethereum")]
    [InlineData("USD")]               // not crypto at all
    [InlineData("DOGE@dogechain")]    // not a known asset
    public async Task AssetsThatAreNotAccepted_AreRefused(string asset)
    {
        await UseWalletAsync(Merchant);

        var exception = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, asset, SandboxCustomerDirectory.Verified), None));

        Assert.Equal("UNSUPPORTED_ASSET", exception.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ACustomerIsRequired(string customer)
    {
        var exception = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", customer), None));

        Assert.Equal("INVALID_REQUEST", exception.Code);
    }

    [Fact]
    public async Task APriceWithTooManyDecimals_OrNotInFiat_OrWithoutAPriceRoute_IsRefused()
    {
        await UseWalletAsync(Merchant);

        Assert.Equal("AMOUNT_PRECISION", (await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, Command(10_000.001m), None))).Code);
        Assert.Equal("PRICE_MUST_BE_FIAT", (await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("USDT@tron", 10m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None))).Code);
        Assert.Equal("NO_PRICE_ROUTE", (await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("XOF", 100_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None))).Code);
        Assert.Equal("BELOW_MINIMUM_AMOUNT", (await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, Command(100m), None))).Code);
    }

    [Fact]
    public async Task EveryAcceptedAsset_GetsAnAddressInTheFormatOfItsNetwork_UniquePerPayment()
    {
        var custody = _services.GetRequiredService<ICustodyProvider>();
        var wallets = new Dictionary<string, string>
        {
            ["ethereum"] = Merchant,
            ["polygon"] = Merchant,
            ["solana"] = "7EcDhSYGxXyscszYEp35KHN8vvw3svAuLKTzXwCFLtV",
            ["tron"] = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH",
        };
        foreach (var (network, address) in wallets)
        {
            await UseWalletAsync(address, network);
        }

        var addresses = new List<string>();
        foreach (var asset in SandboxAssets.SettlementStablecoins)
        {
            var payment = await Service.CreateAsync(
                Client, new CreateCryptoPaymentCommand("INR", 10_000m, asset.ToString(), SandboxCustomerDirectory.Verified), None);
            var other = await Service.CreateAsync(
                Client, new CreateCryptoPaymentCommand("INR", 10_000m, asset.ToString(), SandboxCustomerDirectory.Verified), None);

            Assert.True(custody.IsValidAddress(payment.Quote.PayAmount.Asset, payment.DepositAddress!), $"{asset}: {payment.DepositAddress}");
            Assert.NotEqual(payment.DepositAddress, other.DepositAddress);
            Assert.Equal(wallets[asset.Network!], payment.MerchantAddress);
            Assert.Equal(custody.Name, payment.DepositProvider);
            addresses.Add(payment.DepositAddress!);
            addresses.Add(other.DepositAddress!);
        }

        Assert.Equal(addresses.Count, addresses.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task APayment_CanBeReadOnlyByItsOwnerClient()
    {
        var payment = await CreateAsync(10_000m);

        Assert.Same(payment, await Service.GetAsync(Client, payment.PaymentId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service.GetAsync("client-b", payment.PaymentId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service.GetAsync(Client, Guid.NewGuid(), None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service.ProcessAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task ThePreScreening_IsKeptInThePaymentsHistory()
    {
        var payment = await CreateAsync(10_000m);

        var decision = Assert.Single(payment.ComplianceHistory);
        Assert.Equal((payment.PaymentId, ComplianceOutcome.Approved), (decision.OrderId, decision.Outcome));
    }

    [Fact]
    public async Task AnExpiredPayment_IsStillWatchedAtTheLastMomentOfTheWatch_ButNotAMomentAfter()
    {
        foreach (var extra in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1) })
        {
            var payment = await CreateAsync(10_000m);
            _time.Advance(TimeSpan.FromMinutes(31));
            await Service.ProcessAsync(payment.PaymentId, None);
            Assert.Equal(CryptoPaymentStatus.Expired, payment.Status);

            _time.Advance(TimeSpan.FromHours(72) - TimeSpan.FromMinutes(1) + extra);   // exactly 72 hours after its deadline, or a second more
            await SendDepositAsync(payment);
            Chain.Mine(Required);
            await Service.ProcessAsync(payment.PaymentId, None);

            Assert.Equal(extra == TimeSpan.Zero ? CryptoPaymentStatus.Refunded : CryptoPaymentStatus.Expired, payment.Status);
        }
    }

    [Fact]
    public async Task TheSweep_RefundsADepositThatTurnsUpAfterThePaymentExpired()
    {
        var payment = await CreateAsync(10_000m);
        _time.Advance(TimeSpan.FromMinutes(31));
        await Service.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.Expired, payment.Status);

        await SendDepositAsync(payment);
        Chain.Mine(Required);
        _time.Advance(TimeSpan.FromHours(1));
        await Service.ProcessPendingAsync(None);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
    }

    [Fact]
    public async Task ADepositExactlyTheNetworkFee_IsNotRefunded_BecauseNothingWouldBeLeftToSend()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment, new Money(1.5m, Usdc));
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(CryptoPaymentStatus.RefundPending, payment.Status);
        Assert.Empty(Chain.TransfersTo(Payer, Usdc));
    }

    [Fact]
    public async Task TwoTransfersSeenAtTheSameMoment_AreOrderedByTheirTransactionHash()
    {
        var payment = await CreateAsync(10_000m);
        var first = await SendDepositAsync(payment, new Money(5m, Usdc));
        var second = await SendDepositAsync(payment, new Money(6m, Usdc), from: "0x3333333333333333333333333333333333333333");
        Chain.Mine(Required);

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(first.SeenAt, second.SeenAt);
        Assert.Equal(new[] { first, second }.OrderBy(transfer => transfer.Hash, StringComparer.Ordinal).First().Hash, payment.Deposit!.TransactionHash);
    }

    [Fact]
    public async Task TheCustomerId_MayBeAtMost128Characters()
    {
        await UseWalletAsync(Merchant);

        var exactly = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", new string('x', 128)), None));
        var tooLong = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", new string('x', 129)), None));

        Assert.Equal("CUSTOMER_NOT_FOUND", exactly.Code);          // 128 got past the length check
        Assert.Equal("INVALID_REQUEST", tooLong.Code);
    }

    [Fact]
    public async Task TheMonthlyLimit_CountsBothWaysOfPaying()
    {
        // Basic KYC: 1,000 per payment, 2,000 per day, 5,000 per month. Five payments of 900 USD, a day apart, by turns in
        // crypto and as orders, leave room for 500; a sixth of 900 would pass the month.
        await UseWalletAsync(Merchant);
        var onRamp = _services.GetRequiredService<OnRampService>();
        for (var index = 0; index < 5; index++)
        {
            if (index % 2 == 0)
            {
                await Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None);
            }
            else
            {
                var quote = await onRamp.CreateQuoteAsync(Client, new CreateQuoteCommand("USD", 900m, "USDC@ethereum"), None);
                await onRamp.CreateOrderAsync(Client, new CreateOrderCommand(quote.QuoteId, SandboxCustomerDirectory.BasicKyc), None);
            }

            _time.Advance(TimeSpan.FromHours(25));
        }

        var exception = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            Service.CreateAsync(Client, Command(76_271.19m, SandboxCustomerDirectory.BasicKyc), None));

        Assert.Equal("MONTHLY_LIMIT_EXCEEDED", exception.Code);
    }

    [Fact]
    public async Task TheCustomersLock_IsTakenToCreateAPayment_AndThePaymentsOwnLockToProcessIt()
    {
        var payment = await CreateAsync(10_000m);

        Assert.Equal(1, _locks.Acquisitions(OrderLockKeys.Customer(Client, SandboxCustomerDirectory.Verified)));
        Assert.Equal(0, _locks.Acquisitions(payment.PaymentId));

        await Service.ProcessAsync(payment.PaymentId, None);

        Assert.Equal(1, _locks.Acquisitions(payment.PaymentId));
        Assert.Empty(_locks.Nested);
    }

    // ---- the sweep ----

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task TheSweep_AdvancesEveryPayment_AndOneFailureDoesNotStopTheOthers(Type error)
    {
        var failing = await CreateAsync(10_000m);
        var working = await CreateAsync(10_000m);
        await SendDepositAsync(failing);
        await SendDepositAsync(working);
        Chain.Mine(Required);
        _services.GetRequiredService<FlakyDeposits>().FailFor = failing.DepositAddress;
        _services.GetRequiredService<FlakyDeposits>().Failure = Failures.Of(error);

        var looked = await Service.ProcessPendingAsync(None);

        Assert.Equal(2, looked);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, failing.Status);          // its provider failed; it stays where it was
        Assert.Equal(CryptoPaymentStatus.SettlementSent, working.Status);

        _services.GetRequiredService<FlakyDeposits>().FailFor = null;
        await Service.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, failing.Status);           // retried on the next sweep
    }

    [Fact]
    public async Task AStopWhileThePartnerIsAsked_EndsTheSweep_AndThePaymentWaitsForTheNextOne()
    {
        var payment = await CreateAsync(10_000m);
        await SendDepositAsync(payment);
        Chain.Mine(Required);
        using var stop = new CancellationTokenSource();
        var partner = _services.GetRequiredService<FlakyDeposits>();
        (partner.FailFor, partner.Failure) = (payment.DepositAddress, Failures.GivenUpBy(stop));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.ProcessPendingAsync(stop.Token));

        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, payment.Status);
        partner.FailFor = null;
        await Service.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
    }

    // ---- helpers ----

    private ICryptoPaymentStore Store => _services.GetRequiredService<ICryptoPaymentStore>();

    private static void AssertBalancedAndCustomerCleared(IReadOnlyList<AccountBalance> balances)
    {
        foreach (var asset in balances.GroupBy(balance => balance.Asset))
        {
            Assert.Equal(0m, asset.Sum(balance => balance.DebitMinusCredit));
        }

        Assert.All(
            balances.Where(balance => balance.Account is "liabilities:funds_held_for_customers" or "liabilities:payable_to_merchants"),
            balance => Assert.Equal(0m, balance.DebitMinusCredit));
    }

    private static CreateCryptoPaymentCommand Command(decimal inr, string customer = SandboxCustomerDirectory.Verified) =>
        new("INR", inr, "USDC@ethereum", customer);

    /// <summary>Creates a payment of <paramref name="inr"/> rupees in USDC on Ethereum, after making <see cref="Merchant"/> the active wallet.</summary>
    private async Task<CryptoPaymentOrder> CreateAsync(decimal inr, string customer = SandboxCustomerDirectory.Verified)
    {
        await UseWalletAsync(Merchant);
        return await Service.CreateAsync(Client, Command(inr, customer), None);
    }

    private async Task<CryptoPaymentOrder> PayInFullAsync(decimal inr)
    {
        var payment = await CreateAsync(inr);
        await SendDepositAsync(payment);
        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);
        Chain.Mine(Required);
        await Service.ProcessAsync(payment.PaymentId, None);
        return payment;
    }

    /// <summary>The customer sends the crypto from their wallet, as <paramref name="amount"/> (the exact amount by default).</summary>
    private Task<SandboxTransfer> SendDepositAsync(CryptoPaymentOrder payment, Money? amount = null, string from = Payer) =>
        Task.FromResult(Chain.Send(from, payment.DepositAddress!, amount ?? payment.Quote.PayAmount));

    private async Task UseWalletAsync(string address, string network = "ethereum")
    {
        var settlement = _services.GetRequiredService<SettlementService>();
        var (wallet, _) = await settlement.RegisterAsync(Client, network, address, null, None);
        if (wallet.Status == SettlementWalletStatus.UnderReview)
        {
            await settlement.ApproveAsync(wallet.WalletId, "officer", "Test wallet, approved for this scenario.", None);
        }

        Assert.Equal(address, (await settlement.CurrentAsync(Client, network, None))!.Address);
    }
}

/// <summary>Lets a test make the custody partner fail to answer for one address, as a real partner sometimes does.</summary>
public sealed class FlakyDeposits
{
    public string? FailFor { get; set; }

    /// <summary>While set, sending the merchant's payout fails, as it does when the custody partner is down.</summary>
    public bool FailSettlement { get; set; }

    /// <summary>While set, sending a refund fails.</summary>
    public bool FailRefund { get; set; }

    /// <summary>What a failing call throws: the partner not answering, unless a test sets another error.</summary>
    public Func<Exception> Failure { get; set; } = () => new TimeoutException("The custody partner did not answer.");
}

public sealed class FlakyCryptoProvider(ICryptoPaymentProvider inner, FlakyDeposits flaky) : ICryptoPaymentProvider
{
    public string Name => inner.Name;

    public Task<string> AllocateDepositAddressAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) =>
        inner.AllocateDepositAddressAsync(payment, cancellationToken);

    public Task<IReadOnlyList<ObservedDeposit>> ListDepositsAsync(string address, Asset asset, CancellationToken cancellationToken) =>
        string.Equals(address, flaky.FailFor, StringComparison.Ordinal)
            ? throw flaky.Failure()
            : inner.ListDepositsAsync(address, asset, cancellationToken);

    public Task<int> GetConfirmationsAsync(string transactionHash, CancellationToken cancellationToken) =>
        inner.GetConfirmationsAsync(transactionHash, cancellationToken);

    public Task<CryptoTransfer> SettleAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) =>
        flaky.FailSettlement ? throw flaky.Failure() : inner.SettleAsync(payment, cancellationToken);

    public Task<CryptoRefund> RefundAsync(CryptoPaymentOrder payment, Money feeKept, CancellationToken cancellationToken) =>
        flaky.FailRefund ? throw flaky.Failure() : inner.RefundAsync(payment, feeKept, cancellationToken);
}
