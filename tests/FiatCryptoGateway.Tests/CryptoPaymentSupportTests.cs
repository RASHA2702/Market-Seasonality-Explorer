using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

public sealed class ComplianceRejectionTests
{
    private static ComplianceDecision Decision(ComplianceOutcome outcome, params string[] reasons) =>
        new(Guid.NewGuid(), outcome, reasons, "test", Fixtures.Start);

    [Theory]
    [InlineData(ComplianceOutcome.Approved)]
    [InlineData(ComplianceOutcome.ManualReview)]
    public void AnythingThatIsNotARejection_DoesNothing(ComplianceOutcome outcome)
    {
        ComplianceRejections.ThrowIfRejected(Decision(outcome, "KYC_REQUIRED"), "order");
    }

    [Fact]
    public void AnUnknownCustomer_IsNotFound()
    {
        var exception = Assert.Throws<ResourceNotFoundException>(() =>
            ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Rejected, "KYC_REQUIRED", "CUSTOMER_NOT_FOUND"), "order"));

        Assert.Equal("CUSTOMER_NOT_FOUND", exception.Code);
    }

    [Theory]
    [InlineData("KYC_REQUIRED")]
    [InlineData("KYC_LIMIT_EXCEEDED")]
    [InlineData("DAILY_LIMIT_EXCEEDED")]
    [InlineData("MONTHLY_LIMIT_EXCEEDED")]
    [InlineData("COUNTRY_NOT_SUPPORTED")]
    public void AReasonThatIsSafeToShare_IsShared(string reason)
    {
        var exception = Assert.Throws<GatewayRuleException>(() =>
            ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Rejected, reason), "payment"));

        Assert.Equal(reason, exception.Code);
        Assert.Equal("This customer or destination cannot use the service for this payment.", exception.Message);
    }

    [Fact]
    public void SeveralSafeReasons_ShowTheFirst()
    {
        var exception = Assert.Throws<GatewayRuleException>(() =>
            ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Rejected, "DAILY_LIMIT_EXCEEDED", "KYC_LIMIT_EXCEEDED"), "order"));

        Assert.Equal("DAILY_LIMIT_EXCEEDED", exception.Code);
        Assert.Equal("This customer or destination cannot use the service for this order.", exception.Message);
    }

    [Theory]
    [InlineData("SANCTIONS_MATCH")]
    [InlineData("WALLET_BLOCKED")]
    [InlineData("SOMETHING_NEW")]
    public void AnyReasonThatCouldTipOffASuspect_IsNeverShared(string reason)
    {
        var exception = Assert.Throws<GatewayRuleException>(() =>
            ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Rejected, reason), "order"));

        Assert.Equal("ORDER_NOT_PERMITTED", exception.Code);
    }

    [Fact]
    public void AMixOfSafeAndUnsafeReasons_IsNotShared()
    {
        var exception = Assert.Throws<GatewayRuleException>(() =>
            ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Rejected, "KYC_REQUIRED", "SANCTIONS_MATCH"), "order"));

        Assert.Equal("ORDER_NOT_PERMITTED", exception.Code);
    }

    [Fact]
    public void ARejectionWithNoReasonAtAll_IsNotPermitted_RatherThanACrash()
    {
        var exception = Assert.Throws<GatewayRuleException>(() =>
            ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Rejected), "order"));

        Assert.Equal("ORDER_NOT_PERMITTED", exception.Code);
    }

    [Fact]
    public void ADecisionAndASubject_AreRequired()
    {
        Assert.Throws<ArgumentNullException>(() => ComplianceRejections.ThrowIfRejected(null!, "order"));
        Assert.Throws<ArgumentException>(() => ComplianceRejections.ThrowIfRejected(Decision(ComplianceOutcome.Approved), " "));
    }
}

public sealed class CryptoPaymentOptionsTests
{
    private static readonly AssetCatalog Catalog = Fixtures.Catalog;

    [Fact]
    public void TheDefaults_AcceptTheSevenSettlementStablecoins_WithAThirtyMinuteWindow()
    {
        var options = new CryptoPaymentOptions();

        Assert.Equal(TimeSpan.FromMinutes(30), options.PaymentWindow);
        Assert.Equal(TimeSpan.FromHours(72), options.LateDepositWatch);
        Assert.Equal(
            ["USDC@ethereum", "USDT@ethereum", "USDC@polygon", "USDT@polygon", "USDC@solana", "USDT@solana", "USDT@tron"],
            options.ToAcceptedAssets(Catalog).Select(asset => asset.Id.ToString()));
        Assert.Equal(
            SandboxAssets.SettlementStablecoins.Select(id => id.ToString()).Order(StringComparer.Ordinal),
            options.ToAcceptedAssets(Catalog).Select(asset => asset.Id.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ASetting_ReplacesTheDefault_NotAddsToIt()
    {
        var options = new CryptoPaymentOptions { AcceptedAssets = " USDC@ethereum ,USDT@tron," };

        Assert.Equal(["USDC@ethereum", "USDT@tron"], options.ToAcceptedAssets(Catalog).Select(asset => asset.Id.ToString()));
    }

    [Theory]
    [InlineData("USD", "INVALID_SETTING")]                       // not crypto
    [InlineData("USDC@ethereum,USDC@ethereum", "INVALID_SETTING")] // listed twice
    [InlineData(",", "INVALID_SETTING")]                         // nothing listed
    [InlineData("DOGE@dogechain", "UNSUPPORTED_ASSET")]          // not a known asset
    [InlineData("garbage", "INVALID_ASSET")]                     // not even an asset ID
    public void AnAssetThatCannotBeAccepted_IsRefused(string assets, string code)
    {
        var exception = Assert.Throws<GatewayRuleException>(() => new CryptoPaymentOptions { AcceptedAssets = assets }.ToAcceptedAssets(Catalog));

        Assert.Equal(code, exception.Code);
    }

    [Fact]
    public void TheCatalogIsRequired()
    {
        Assert.Throws<ArgumentNullException>(() => new CryptoPaymentOptions().ToAcceptedAssets(null!));
    }

    [Fact]
    public void TheShippedSettings_AreValid()
    {
        Assert.True(new CryptoPaymentOptionsValidator(Catalog).Validate(null, new CryptoPaymentOptions()).Succeeded);
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(1_440, 2_160, true)]
    [InlineData(0, 72, false)]
    [InlineData(1_441, 72, false)]
    [InlineData(30, 0, false)]
    [InlineData(30, 2_161, false)]
    public void TheWindowAndTheWatch_MustBeWithinTheirLimits(int windowMinutes, int watchHours, bool valid)
    {
        var options = new CryptoPaymentOptions { PaymentWindowMinutes = windowMinutes, LateDepositWatchHours = watchHours };

        Assert.Equal(valid, new CryptoPaymentOptionsValidator(Catalog).Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("DOGE@dogechain")]
    [InlineData("USD")]
    [InlineData("garbage")]
    public void ABadAssetList_FailsStartup_NamingTheSetting(string assets)
    {
        var result = new CryptoPaymentOptionsValidator(Catalog).Validate(null, new CryptoPaymentOptions { AcceptedAssets = assets });

        Assert.True(result.Failed);
        Assert.Contains("Gateway:CryptoPayments:AcceptedAssets", result.FailureMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryProblemIsReportedAtOnce()
    {
        var result = new CryptoPaymentOptionsValidator(Catalog).Validate(
            null, new CryptoPaymentOptions { PaymentWindowMinutes = 0, LateDepositWatchHours = 0, AcceptedAssets = "USD" });

        Assert.Equal(3, result.Failures!.Count());
    }

    [Fact]
    public void TheOptions_AreRequired()
    {
        Assert.Throws<ArgumentNullException>(() => new CryptoPaymentOptionsValidator(Catalog).Validate(null, null!));
    }
}

public sealed class SandboxChainTests
{
    private readonly ManualTimeProvider _time = new(Fixtures.Start);

    [Fact]
    public void ATransfer_StartsUnconfirmed_AndIsFoundByItsHash()
    {
        var chain = new SandboxChain(_time);

        var transfer = chain.Send("0xa", "0xb", new Money(5m, Fixtures.Usdc));

        Assert.Equal((0, Fixtures.Start, "0xa", "0xb"), (transfer.Confirmations, transfer.SeenAt, transfer.From, transfer.To));
        Assert.StartsWith("sandboxtx_", transfer.Hash, StringComparison.Ordinal);
        Assert.Equal(transfer, chain.Find(transfer.Hash));
        Assert.Null(chain.Find("sandboxtx_nothing"));
    }

    [Fact]
    public void EveryTransfer_HasItsOwnHash_EvenForTheSameAmountBetweenTheSameWallets()
    {
        var chain = new SandboxChain(_time);

        var hashes = Enumerable.Range(0, 20).Select(_ => chain.Send("0xa", "0xb", new Money(5m, Fixtures.Usdc)).Hash).ToList();

        Assert.Equal(20, hashes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Mining_AddsConfirmationsToEveryTransferOnTheChain_NotToOnesSentLater()
    {
        var chain = new SandboxChain(_time);
        var first = chain.Send("0xa", "0xb", new Money(1m, Fixtures.Usdc));

        chain.Mine(3);
        var later = chain.Send("0xa", "0xb", new Money(2m, Fixtures.Usdc));
        chain.Mine(2);

        Assert.Equal(5, chain.Find(first.Hash)!.Confirmations);
        Assert.Equal(2, chain.Find(later.Hash)!.Confirmations);
    }

    [Fact]
    public void ATransfersListing_IsForOneAddressAndOneAsset_OldestFirst()
    {
        var chain = new SandboxChain(_time);
        var first = chain.Send("0xa", "0xb", new Money(1m, Fixtures.Usdc));
        _time.Advance(TimeSpan.FromSeconds(1));
        chain.Send("0xa", "0xc", new Money(2m, Fixtures.Usdc));                 // another address
        chain.Send("0xa", "0xb", new Money(3m, CryptoFixtures.Usdt));           // another asset
        var third = chain.Send("0xd", "0xb", new Money(4m, Fixtures.Usdc));

        var found = chain.TransfersTo("0xb", Fixtures.Usdc);

        Assert.Equal([first.Hash, third.Hash], found.Select(transfer => transfer.Hash));
        Assert.Empty(chain.TransfersTo("0xnobody", Fixtures.Usdc));
    }

    [Fact]
    public void BadInput_IsRefused()
    {
        var chain = new SandboxChain(_time);

        Assert.Throws<ArgumentOutOfRangeException>(() => chain.Mine(0));
        Assert.Throws<ArgumentException>(() => chain.Send(" ", "0xb", new Money(1m, Fixtures.Usdc)));
        Assert.Throws<ArgumentException>(() => chain.Send("0xa", "", new Money(1m, Fixtures.Usdc)));
        Assert.Throws<ArgumentNullException>(() => chain.Send("0xa", "0xb", null!));
        Assert.Throws<ArgumentNullException>(() => chain.TransfersTo("0xb", null!));
    }
}

public sealed class SandboxCryptoPaymentProviderTests
{
    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly SandboxChain _chain;
    private readonly SandboxCryptoPaymentProvider _provider;

    public SandboxCryptoPaymentProviderTests()
    {
        _chain = new SandboxChain(_time);
        _provider = new SandboxCryptoPaymentProvider(Fixtures.Catalog, _chain);
    }

    [Fact]
    public void ItUsesTheSameNameAsTheSandboxCustodian_SoBothFlowsShareOneHotWallet()
    {
        Assert.Equal(SandboxCustodyProvider.ProviderName, _provider.Name);
    }

    [Fact]
    public async Task Settling_SendsTheSettlementAmountToTheMerchant_OnceNoMatterHowOftenAsked()
    {
        var payment = CryptoFixtures.ReadyToSettle();

        var first = await _provider.SettleAsync(payment, CancellationToken.None);
        var again = await _provider.SettleAsync(payment, CancellationToken.None);

        Assert.Equal(first, again);
        Assert.Equal(CryptoFixtures.Terms(payment).Amount, first.Amount);
        Assert.Equal((payment.PaymentId, payment.MerchantAddress, _provider.Name), (first.OrderId, first.DestinationAddress, first.Provider));
        Assert.Equal("0.000400000000000000 ETH@ethereum", first.NetworkFeePaid.ToString());
        var sent = Assert.Single(_chain.TransfersTo(payment.MerchantAddress, Fixtures.Usdc));
        Assert.Equal((first.TransactionHash, CryptoFixtures.DepositAddress, first.Amount), (sent.Hash, sent.From, sent.Amount));
    }

    [Fact]
    public async Task Refunding_ReturnsTheDepositLessTheFeeKept_OnceEvenIfAskedWithAnotherFee()
    {
        var payment = CryptoFixtures.RefundPending();
        var deposit = payment.Deposit!;

        var first = await _provider.RefundAsync(payment, new Money(1.5m, Fixtures.Usdc), CancellationToken.None);
        var again = await _provider.RefundAsync(payment, new Money(0.5m, Fixtures.Usdc), CancellationToken.None);

        Assert.Equal(first, again);
        Assert.Equal(deposit.Amount.Subtract(new Money(1.5m, Fixtures.Usdc)), first.Amount);
        Assert.Equal((deposit.FromAddress, new Money(1.5m, Fixtures.Usdc), payment.PaymentId), (first.ToAddress, first.FeeKept, first.PaymentId));
        var sent = Assert.Single(_chain.TransfersTo(deposit.FromAddress, Fixtures.Usdc));
        Assert.Equal((first.TransactionHash, CryptoFixtures.DepositAddress), (sent.Hash, sent.From));
    }

    [Fact]
    public async Task ThePaymentNeedsWhatTheSendUses()
    {
        var waiting = CryptoFixtures.Payment();                                   // no deposit address, no deposit

        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.SettleAsync(waiting, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.RefundAsync(waiting, new Money(1m, Fixtures.Usdc), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _provider.SettleAsync(null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _provider.RefundAsync(waiting, null!, CancellationToken.None));
    }

    [Fact]
    public async Task ItReportsWhatTheChainShows_AtOneAddress_AndHowDeepItIs()
    {
        var sent = _chain.Send("0xpayer", "0xaddress", new Money(7m, Fixtures.Usdc));
        _chain.Send("0xpayer", "0xelsewhere", new Money(9m, Fixtures.Usdc));
        _chain.Mine(4);

        var deposits = await _provider.ListDepositsAsync("0xaddress", Fixtures.Usdc, CancellationToken.None);

        var deposit = Assert.Single(deposits);
        Assert.Equal(
            (sent.Hash, "0xpayer", new Money(7m, Fixtures.Usdc), sent.SeenAt, 4),
            (deposit.TransactionHash, deposit.FromAddress, deposit.Amount, deposit.SeenAt, deposit.Confirmations));
        Assert.Equal(4, await _provider.GetConfirmationsAsync(sent.Hash, CancellationToken.None));
        Assert.Equal(0, await _provider.GetConfirmationsAsync("sandboxtx_unknown", CancellationToken.None));
    }

    [Theory]
    [InlineData("USDC@ethereum", "ethereum")]
    [InlineData("USDT@ethereum", "ethereum")]
    [InlineData("USDC@polygon", "polygon")]
    [InlineData("USDC@solana", "solana")]
    [InlineData("USDT@tron", "tron")]
    public void ATestCustomersWallet_IsAValidAddressOnEveryNetworkPaymentsAreTakenOn(string asset, string network)
    {
        var custody = new SandboxCustodyProvider(Fixtures.Catalog, _time);

        var wallet = SandboxCryptoPaymentProvider.TestPayerAddress(network);

        Assert.True(custody.IsValidAddress(Fixtures.Catalog.Get(AssetId.Parse(asset)), wallet), $"{network}: {wallet}");
    }

    [Fact]
    public void ThereIsNoTestWalletOnANetworkThatCannotTakePayments()
    {
        Assert.Equal("UNSUPPORTED_ASSET", Assert.Throws<GatewayRuleException>(() => SandboxCryptoPaymentProvider.TestPayerAddress("bitcoin")).Code);
        Assert.Throws<ArgumentException>(() => SandboxCryptoPaymentProvider.TestPayerAddress(" "));
    }

    [Fact]
    public async Task AddressesAreTheSameEveryTimeForAPayment_AndDifferentBetweenPayments()
    {
        var one = CryptoFixtures.Payment();
        var two = CryptoFixtures.Payment();

        var first = await _provider.AllocateDepositAddressAsync(one, CancellationToken.None);

        Assert.Equal(first, await _provider.AllocateDepositAddressAsync(one, CancellationToken.None));
        Assert.NotEqual(first, await _provider.AllocateDepositAddressAsync(two, CancellationToken.None));
        Assert.Matches("^0x[0-9a-f]{40}$", first);
        await Assert.ThrowsAsync<ArgumentNullException>(() => _provider.AllocateDepositAddressAsync(null!, CancellationToken.None));
    }
}

public sealed class InMemoryCryptoPaymentStoreTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly InMemoryLedgerStore _ledger = new();
    private readonly InMemoryOutbox _outbox = new();
    private readonly InMemoryCryptoPaymentStore _store;

    public InMemoryCryptoPaymentStoreTests() => _store = new InMemoryCryptoPaymentStore(_ledger, _outbox);

    [Fact]
    public async Task APayment_IsStoredOnceAndFoundByItsId()
    {
        var payment = CryptoFixtures.Payment();

        await _store.AddAsync(payment, None);

        Assert.Same(payment, await _store.FindAsync(payment.PaymentId, None));
        Assert.Null(await _store.FindAsync(Guid.NewGuid(), None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.AddAsync(payment, None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.AddAsync(null!, None));
    }

    [Fact]
    public async Task Saving_RecordsTheJournalEntriesOfTheChange_AndOnlyForAPaymentThatWasAdded()
    {
        var payment = CryptoFixtures.Received();
        var entry = CryptoPaymentPostings.DepositReceived(payment, "test-custody", Fixtures.Start);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.SaveAsync(payment, [entry], None));
        Assert.Empty(await _ledger.ListAsync(payment.PaymentId, None));

        await _store.AddAsync(payment, None);
        await _store.SaveAsync(payment, [entry], None);

        Assert.Equal([entry.EntryId], (await _ledger.ListAsync(payment.PaymentId, None)).Select(booked => booked.EntryId));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.SaveAsync(null!, [], None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.SaveAsync(payment, null!, None));
    }

    [Fact]
    public async Task PaymentsAreFoundByStatus()
    {
        var waiting = await AddAsync(CryptoFixtures.Payment());
        var confirming = await AddAsync(CryptoFixtures.WithDeposit());
        await AddAsync(CryptoFixtures.Received());

        var found = await _store.FindByStatusAsync([CryptoPaymentStatus.AwaitingDeposit, CryptoPaymentStatus.Confirming], None);

        Assert.Equal(new[] { waiting.PaymentId, confirming.PaymentId }.Order(), found.Order());
        Assert.Empty(await _store.FindByStatusAsync([CryptoPaymentStatus.Completed], None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.FindByStatusAsync(null!, None));
    }

    [Fact]
    public async Task TheSweepLooksAtWhatWaitsOnTheGatewayOrTheNetwork_AndRecentlyExpiredPayments()
    {
        var actionable = new List<Guid>
        {
            (await AddAsync(CryptoFixtures.Payment())).PaymentId,                       // looking for a deposit
            (await AddAsync(CryptoFixtures.WithDeposit())).PaymentId,                   // confirming
            (await AddAsync(CryptoFixtures.Received())).PaymentId,                      // to be screened
            (await AddAsync(CryptoFixtures.ReadyToSettle())).PaymentId,                 // to be paid out
            (await AddAsync(CryptoFixtures.SettlementSent())).PaymentId,                // confirming the payout
            (await AddAsync(CryptoFixtures.RefundPending())).PaymentId,                 // to be refunded
        };
        var recentlyExpired = await AddAsync(Expired(Fixtures.Start.AddMinutes(-31)));
        var longExpired = await AddAsync(Expired(Fixtures.Start.AddHours(-4)));
        await AddAsync(CryptoFixtures.InReview());                                       // waits for a person
        await AddAsync(CryptoFixtures.Rejected());
        await AddAsync(CryptoFixtures.Frozen());
        var completed = CryptoFixtures.SettlementSent();
        completed.RecordSettlementConfirmations(CryptoFixtures.SettlementHash, 12, 12, Fixtures.Start);
        await AddAsync(completed);
        var refunded = CryptoFixtures.RefundPending();
        refunded.RecordRefund(CryptoFixtures.Refund(refunded), Fixtures.Start);
        await AddAsync(refunded);
        var failed = CryptoFixtures.ReadyToSettle();
        failed.MarkFailed("REFUSED", Fixtures.Start);
        await AddAsync(failed);

        // An expired payment is watched until the cut-off: one whose deadline is exactly at it still counts, one earlier does not.
        var found = await _store.ListActionableAsync(recentlyExpired.PayBy, None);

        Assert.Equal(actionable.Append(recentlyExpired.PaymentId).Order(), found.Order());
        Assert.DoesNotContain(longExpired.PaymentId, found);
        Assert.Contains(longExpired.PaymentId, await _store.ListActionableAsync(longExpired.PayBy, None));
    }

    [Fact]
    public async Task ACustomersVolume_CountsTheirOwnLivePaymentsInOnePivotCurrency_WithinEachWindow()
    {
        var now = Fixtures.Start;
        var inDay = await AddAsync(Payment("client-a", "cust-1", now.AddHours(-1)));                       // 118 USD, in the day and the month
        await AddAsync(Payment("client-a", "cust-1", now.AddHours(-30)));                                  // in the month, not the day
        await AddAsync(Payment("client-a", "cust-1", now.AddDays(-31)));                                   // before both
        await AddAsync(Payment("client-b", "cust-1", now.AddHours(-1)));                                   // another merchant's customer
        await AddAsync(Payment("client-a", "cust-2", now.AddHours(-1)));                                   // another customer
        await AddAsync(Expired(now.AddHours(-2), "client-a", "cust-1"));                                   // expired: not counted
        var beingScreened = await AddAsync(Payment("client-a", "cust-1", now.AddHours(-1)));              // the payment being screened
        var usd = Fixtures.Usd.Id;

        var volume = await _store.GetCustomerVolumeAsync("client-a", "cust-1", usd, now.AddHours(-24), now.AddDays(-30), beingScreened.PaymentId, None);

        Assert.Equal(new CustomerVolume(118m, 236m), volume);

        // A cut-off is included, and a moment after it is not.
        Assert.Equal(new CustomerVolume(118m, 236m), await _store.GetCustomerVolumeAsync(
            "client-a", "cust-1", usd, inDay.CreatedAt, now.AddHours(-30), beingScreened.PaymentId, None));
        Assert.Equal(new CustomerVolume(0m, 118m), await _store.GetCustomerVolumeAsync(
            "client-a", "cust-1", usd, inDay.CreatedAt.AddTicks(1), now.AddHours(-30).AddTicks(1), beingScreened.PaymentId, None));

        // Payments priced in another pivot currency are not added to dollars.
        Assert.Equal(CustomerVolume.None, await _store.GetCustomerVolumeAsync(
            "client-a", "cust-1", Fixtures.Inr.Id, now.AddHours(-24), now.AddDays(-30), Guid.NewGuid(), None));
    }

    [Fact]
    public async Task RefundedPaymentsAreNotCounted()
    {
        var payment = CryptoFixtures.RefundPending();
        payment.RecordRefund(CryptoFixtures.Refund(payment), Fixtures.Start);
        await AddAsync(payment);

        var volume = await _store.GetCustomerVolumeAsync(
            payment.ClientId, payment.CustomerId, Fixtures.Usd.Id, Fixtures.Start.AddHours(-24), Fixtures.Start.AddDays(-30), Guid.NewGuid(), None);

        Assert.Equal(CustomerVolume.None, volume);
    }

    private async Task<CryptoPaymentOrder> AddAsync(CryptoPaymentOrder payment)
    {
        await _store.AddAsync(payment, None);
        return payment;
    }

    /// <summary>An unpaid payment of 118 USDC (118 USD), priced and created at <paramref name="createdAt"/>.</summary>
    private static CryptoPaymentOrder Payment(string client, string customer, DateTimeOffset createdAt)
    {
        var inputs = CryptoFixtures.Inputs() with
        {
            ClientId = client,
            Now = createdAt,
            PricePath = Fixtures.InrToUsdc(createdAt),
            PivotRoute = CryptoFixtures.UsdcToUsd(createdAt),
        };
        return CryptoPaymentOrder.Create(Guid.NewGuid(), client, customer, CryptoPaymentQuoteCalculator.Calculate(inputs), Fixtures.Address, createdAt);
    }

    /// <summary>A payment created at <paramref name="createdAt"/> that has since passed its deadline and expired.</summary>
    private static CryptoPaymentOrder Expired(DateTimeOffset createdAt, string client = Fixtures.ClientId, string customer = "cust_verified")
    {
        var payment = Payment(client, customer, createdAt);
        Assert.True(payment.ExpireIfOverdue(payment.PayBy.AddSeconds(1)));
        return payment;
    }
}
