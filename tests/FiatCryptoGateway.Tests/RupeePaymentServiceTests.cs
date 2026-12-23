using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// A customer pays in a stablecoin and the merchant is paid in rupees: through the real services, the simulated chain, exchange and
/// payout network, and the sandbox payout partner's test accounts, with a clock the test moves.
/// </summary>
public sealed class RupeePaymentServiceTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    // ---- creating a payment paid out in rupees ----

    [Fact]
    public async Task ASmallPayment_IsQuotedForTheMerchantsUpiAddress()
    {
        await using var world = new RupeeWorld();
        var upi = await world.UseUpiAddressAsync();
        await world.UseBankAccountAsync();

        var payment = await world.CreateAsync(10_000m);

        var terms = Assert.IsType<RupeeTerms>(payment.Quote.Settlement);
        Assert.Equal((PayoutRail.Upi, "9773.00", "0.00"), (terms.Rail, terms.Amount.ToFixedString(), terms.PayoutFee.ToFixedString()));
        Assert.Equal(("50.00", "150.00", "27.00"), (terms.Spread.ToFixedString(), terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString()));
        Assert.Equal((upi.DestinationId, string.Empty), (payment.PayoutDestinationId, payment.MerchantAddress));
        Assert.Equal((CryptoPaymentStatus.AwaitingDeposit, "118.000000"), (payment.Status, payment.Quote.PayAmount.ToFixedString()));
        Assert.NotNull(payment.DepositAddress);
    }

    [Fact]
    public async Task AnAmountTooLargeForUpi_GoesToTheBankAccount_OverImps()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var bank = await world.UseBankAccountAsync();

        var payment = await world.CreateAsync(200_000m);

        var terms = (RupeeTerms)payment.Quote.Settlement;
        Assert.Equal((PayoutRail.Imps, "195455.00", "5.00"), (terms.Rail, terms.Amount.ToFixedString(), terms.PayoutFee.ToFixedString()));
        Assert.Equal(bank.DestinationId, payment.PayoutDestinationId);
    }

    [Fact]
    public async Task WithOnlyABankAccount_EvenASmallAmountGoesOverImps()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync();

        var payment = await world.CreateAsync(10_000m);

        Assert.Equal((PayoutRail.Imps, "9768.00"), (((RupeeTerms)payment.Quote.Settlement).Rail, ((RupeeTerms)payment.Quote.Settlement).Amount.ToFixedString()));
        Assert.Equal(bank.DestinationId, payment.PayoutDestinationId);
    }

    [Fact]
    public async Task WithOnlyAUpiAddress_AnAmountUpiCannotTake_IsRefused_AndNothingIsCreated()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.CreateAsync(200_000m));

        Assert.Equal("PAYOUT_AMOUNT_NOT_SUPPORTED", refusal.Code);
        Assert.Equal(0, await world.CountPaymentsAsync());
    }

    [Fact]
    public async Task WhenTheConfiguredNetworksReachNoneOfTheMerchantsDestinations_ThePaymentIsRefused()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:RupeeSettlement:Rails"] = "Imps:1-500000:5, Neft:1-100000000:2" });
        await world.UseUpiAddressAsync();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.CreateAsync(10_000m));

        Assert.Equal("PAYOUT_AMOUNT_NOT_SUPPORTED", refusal.Code);
    }

    [Fact]
    public async Task TheNetworks_AreTriedInTheConfiguredOrder()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:RupeeSettlement:Rails"] = "Neft:1-100000000:2, Upi:1-100000:0" });
        await world.UseUpiAddressAsync();
        var bank = await world.UseBankAccountAsync();

        var payment = await world.CreateAsync(10_000m);

        Assert.Equal((PayoutRail.Neft, "9771.00"), (((RupeeTerms)payment.Quote.Settlement).Rail, ((RupeeTerms)payment.Quote.Settlement).Amount.ToFixedString()));
        Assert.Equal(bank.DestinationId, payment.PayoutDestinationId);
    }

    [Fact]
    public async Task ADestinationStillCoolingOffOrWaitingForAReviewer_IsNotPaidInto()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:Payouts:CoolingOffHours"] = "24" });
        await world.Destinations.RegisterBankAccountAsync(RupeeWorld.Client, RupeeWorld.MerchantName, SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.TestIfsc, null, None);
        await world.Destinations.RegisterUpiAddressAsync(RupeeWorld.Client, RupeeWorld.MerchantName, SandboxBeneficiaries.UpiDifferent, null, None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.CreateAsync(10_000m));
        world.Time.Advance(TimeSpan.FromHours(24));
        var payment = await world.CreateAsync(10_000m);

        Assert.Equal("NO_PAYOUT_DESTINATION", refusal.Code);
        Assert.Equal(PayoutRail.Imps, ((RupeeTerms)payment.Quote.Settlement).Rail);          // the bank account, now cooled off; the UPI address still waits
    }

    [Theory]
    [InlineData("INR")]
    [InlineData("inr")]
    public async Task Rupees_AreAskedForByTheirCode_InAnyCase(string settleIn)
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();

        var payment = await world.CreateAsync(10_000m, settleIn: settleIn);

        Assert.IsType<RupeeTerms>(payment.Quote.Settlement);
    }

    [Theory]
    [InlineData("EUR")]
    [InlineData("USDC@ethereum")]
    [InlineData("rupees")]
    [InlineData(" ")]
    public async Task NothingElse_CanBeAskedFor(string settleIn)
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.CreateAsync(10_000m, settleIn: settleIn));

        Assert.Equal("UNSUPPORTED_SETTLEMENT", refusal.Code);
    }

    [Fact]
    public async Task APriceInAnotherCurrency_CannotBePaidOutInRupees()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.Payments.CreateAsync(
            RupeeWorld.Client, new CreateCryptoPaymentCommand("USD", 100m, "USDC@ethereum", SandboxCustomerDirectory.Verified, "INR"), None));

        Assert.Equal("PRICE_MUST_BE_IN_SETTLEMENT_CURRENCY", refusal.Code);
    }

    [Fact]
    public async Task AMerchantPaidInRupees_NeedsNoSettlementWallet_ButOnePaidInTheStablecoinStillDoes()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();

        var inRupees = await world.CreateAsync(10_000m);
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.CreateAsync(10_000m, settleIn: null));

        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, inRupees.Status);
        Assert.Equal("NO_SETTLEMENT_WALLET", refusal.Code);
    }

    [Theory]
    [InlineData(SandboxCustomerDirectory.SanctionsMatch, "ORDER_NOT_PERMITTED")]      // never said outright, so no one is tipped off
    [InlineData(SandboxCustomerDirectory.Unverified, "KYC_REQUIRED")]
    [InlineData(SandboxCustomerDirectory.BlockedCountry, "COUNTRY_NOT_SUPPORTED")]
    public async Task TheCustomer_IsScreenedBeforeAnAddressIsGiven_EvenWithNoWalletToScreen(string customer, string code)
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => world.CreateAsync(10_000m, customer));

        Assert.Equal(code, refusal.Code);
        Assert.Equal(0, await world.CountPaymentsAsync());
    }

    [Fact]
    public async Task AnUnknownCustomer_IsNotFound()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();

        var refusal = await Assert.ThrowsAsync<ResourceNotFoundException>(() => world.CreateAsync(10_000m, "cust_nobody"));

        Assert.Equal("CUSTOMER_NOT_FOUND", refusal.Code);
    }

    [Fact]
    public async Task TheScreeningBeforePayment_AsksNoWalletScreening_AndSaysSo()
    {
        await using var world = new RupeeWorld(configure: services => services.AddSingleton<IWalletScreening, UnreachableWalletScreening>());
        await world.UseBankAccountAsync();

        var payment = await world.CreateAsync(10_000m);

        var precheck = Assert.Single(payment.ComplianceHistory);
        Assert.Equal((ComplianceOutcome.Approved, ComplianceScreeningService.NoWalletScreener), (precheck.Outcome, precheck.Screener));
    }

    // ---- the whole journey ----

    [Fact]
    public async Task OverUpi_TheMerchantIsPaidAsSoonAsTheDepositIsConfirmed_AndTheBooksBalance()
    {
        await using var world = new RupeeWorld();
        var upi = await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);

        await world.PayAsync(payment);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);        // received, screened, sold, paid out and confirmed in one go
        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "CRYPTO_SOLD", "PAYOUT_INITIATED", "PAYOUT_COMPLETED"],
            payment.Events.Select(step => step.Reason));
        var sale = payment.Sale!;
        Assert.Equal((SandboxExchange.ProviderName, payment.Quote.PayAmount, "9990.00"), (sale.Provider, sale.Sold, sale.Proceeds.ToFixedString()));
        var payout = payment.Payout!;
        Assert.Equal(
            (SandboxPayoutNetwork.ProviderName, PayoutRail.Upi, "9773.00", "0.00", upi.Display),
            (payout.Provider, payout.Rail, payout.Amount.ToFixedString(), payout.NetworkFeePaid.ToFixedString(), payout.DestinationLabel));
        Assert.Equal(world.Time.GetUtcNow(), payout.InitiatedAt);
        Assert.Equal(world.Time.GetUtcNow(), payout.CompletedAt);
        Assert.Matches("^UTR[0-9A-F]{12}$", payout.Reference);

        var entries = await world.EntriesAsync(payment);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], entries.Select(entry => entry.Kind));
        var balances = LedgerBalances.Compute(entries);
        AssertBalancedAndNothingOwed(balances);
        Assert.Equal(217.00m, Balance(balances, "assets:exchange_clearing:sandbox-exchange"));     // spread 50, fee 150, GST 27, less 10 lost on the sale
        Assert.Equal(10.00m, Balance(balances, "revenue:fx_gain_loss"));
        Assert.All(balances.Where(balance => balance.Account.StartsWith("assets:hot_wallet:", StringComparison.Ordinal)), balance => Assert.Equal(0m, balance.DebitMinusCredit));
        Assert.Contains(balances, balance => balance.Account == $"assets:hot_wallet:{payment.DepositProvider}");      // the coin left the custodian that received it
    }

    [Fact]
    public async Task OverImps_ThePayoutIsConfirmedAMinuteLater_AndOnlyThenBookedAsPaid()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        var sentAt = world.Time.GetUtcNow();

        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, payment.Status);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD"], (await world.EntriesAsync(payment)).Select(entry => entry.Kind));
        Assert.Equal(-9_768.00m, Balance(LedgerBalances.Compute(await world.EntriesAsync(payment)), "liabilities:payable_to_merchants"));   // owed until confirmed
        world.Time.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromSeconds(1));
        await world.ProcessAsync(payment);
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, payment.Status);
        world.Time.Advance(TimeSpan.FromSeconds(31));                                   // the sweep comes by a little after the network finished
        await world.ProcessAsync(payment);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal(sentAt.AddMinutes(1), payment.Payout!.CompletedAt);              // when the network says it went through
        Assert.Equal(world.Time.GetUtcNow(), payment.Events[^1].OccurredAt);          // the step itself is recorded when it was seen
        Assert.Equal(("9768.00", "5.00", bank.Display), (payment.Payout.Amount.ToFixedString(), payment.Payout.NetworkFeePaid.ToFixedString(), payment.Payout.DestinationLabel));
        var entries = await world.EntriesAsync(payment);
        Assert.Equal(
            new ExternalReference(SandboxPayoutNetwork.ProviderName, payment.Payout.Reference, payment.Payout.Amount, sentAt.AddMinutes(1)),
            entries[^1].External);
        var balances = LedgerBalances.Compute(entries);
        AssertBalancedAndNothingOwed(balances);
        Assert.Equal((5.00m, -5.00m), (Balance(balances, "expenses:payout_network_fees"), Balance(balances, "revenue:network_fee_recovery")));
        Assert.Equal(217.00m, Balance(balances, "assets:exchange_clearing:sandbox-exchange"));
    }

    [Fact]
    public async Task ProcessingAgainAndAgain_NeverSellsOrPaysOrBooksTwice()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);

        await world.ProcessAsync(payment);
        await world.Payments.ProcessPendingAsync(None);
        world.Time.Advance(TimeSpan.FromHours(1));
        await world.ProcessAsync(payment);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal((1, 1), (world.Exchange.SaleCount, world.Network.PayoutCount));
        Assert.Equal(3, (await world.EntriesAsync(payment)).Count);
    }

    [Fact]
    public async Task SimultaneousProcessing_SellsOnceAndSendsOnce()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        world.Chain.Send(RupeeWorld.Payer, payment.DepositAddress!, payment.Quote.PayAmount);
        world.Chain.Mine(RupeeWorld.Required);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => world.ProcessAsync(payment))));

        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, payment.Status);
        Assert.Equal((1, 1, 1), (world.Exchange.SaleCount, world.Network.PayoutCount, payment.PayoutAttempts));
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD"], (await world.EntriesAsync(payment)).Select(entry => entry.Kind));
    }

    [Fact]
    public async Task TheTimesOnAPayout_AreTheNetworks_SoTheyMatchItsOwnReport()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        world.NetworkSwitch.ClockOffset = TimeSpan.FromSeconds(-3);                     // the network's clock is three seconds behind ours
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(2));

        await world.ProcessAsync(payment);

        Assert.Equal(Fixtures.Start.AddSeconds(-3), payment.Payout!.InitiatedAt);
        Assert.Equal(Fixtures.Start.AddMinutes(1).AddSeconds(-3), payment.Payout.CompletedAt);
        Assert.Equal(Fixtures.Start.AddMinutes(2), payment.Events[^1].OccurredAt);
    }

    [Fact]
    public async Task WhatTheNetworkCharged_IsBookedAsTheExpense_WhatTheQuoteRecoveredAsRevenue()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:RupeeSettlement:Rails"] = "Imps:1-500000:4" });   // the network charges 5
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));

        await world.ProcessAsync(payment);

        Assert.Equal(("9769.00", "5.00"), (payment.Payout!.Amount.ToFixedString(), payment.Payout.NetworkFeePaid.ToFixedString()));
        var balances = LedgerBalances.Compute(await world.EntriesAsync(payment));
        AssertBalancedAndNothingOwed(balances);
        Assert.Equal((5.00m, -4.00m), (Balance(balances, "expenses:payout_network_fees"), Balance(balances, "revenue:network_fee_recovery")));
    }

    [Fact]
    public async Task APaymentPaidOutInRupees_DoesNotNeedTheCustodiansFeeEstimate_ThereIsNoTransferToTheMerchant()
    {
        await using var world = new RupeeWorld(new() { ["Gateway:Settlement:CoolingOffHours"] = "0" }, services =>
        {
            services.AddSingleton<FeeEstimateSwitch>();
            services.AddSingleton<ICustodyProvider>(provider => new FeeEstimateDownCustody(
                provider.GetRequiredService<SandboxCustodyProvider>(), provider.GetRequiredService<FeeEstimateSwitch>()));
        });
        await world.UseBankAccountAsync();
        await world.UseWalletAsync("0x1111111111111111111111111111111111111111");
        world.Services.GetRequiredService<FeeEstimateSwitch>().Down = true;

        var inRupees = await world.CreateAsync(10_000m);

        Assert.Equal((PayoutRail.Imps, "5.00"), (((RupeeTerms)inRupees.Quote.Settlement).Rail, ((RupeeTerms)inRupees.Quote.Settlement).PayoutFee.ToFixedString()));
        await Assert.ThrowsAsync<TimeoutException>(() => world.CreateAsync(10_000m, settleIn: null));   // a transfer to the merchant's wallet has a fee to recover
    }

    // ---- payouts that fail ----

    [Fact]
    public async Task APayoutThatTimesOut_IsSentAgainOnceTheWaitIsOver_AndGoesThrough()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutFailsOnce);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        var failedAt = world.Time.GetUtcNow();

        Assert.Equal((CryptoPaymentStatus.PayoutFailed, "PAYOUT_NETWORK_UNAVAILABLE", 1), (payment.Status, payment.Events[^1].Reason, payment.PayoutAttempts));
        world.Time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        await world.ProcessAsync(payment);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 1), (payment.Status, payment.PayoutAttempts));          // not before the wait is over
        world.Time.Advance(TimeSpan.FromSeconds(1));
        await world.ProcessAsync(payment);
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, "PAYOUT_RETRIED", 2), (payment.Status, payment.Events[^1].Reason, payment.PayoutAttempts));
        Assert.Equal(failedAt.AddMinutes(15), payment.Payout!.InitiatedAt);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
        Assert.Equal(2, world.Network.PayoutCount);
        var entries = await world.EntriesAsync(payment);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], entries.Select(entry => entry.Kind));     // only the payout that went through is booked
        Assert.Equal(payment.Payout.Reference, entries[^1].External!.Id);
        AssertBalancedAndNothingOwed(LedgerBalances.Compute(entries));
    }

    [Fact]
    public async Task APayoutTheBankSendsBack_IsNotSentAgain_APersonDecides_AndTheMerchantIsStillOwed()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync(SandboxBeneficiaries.UpiPayoutReturned);
        var payment = await world.CreateAsync(10_000m);

        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromDays(1));
        await world.ProcessAsync(payment);
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal((CryptoPaymentStatus.PayoutFailed, "PAYOUT_DESTINATION_REJECTED", 1), (payment.Status, payment.Events[^1].Reason, payment.PayoutAttempts));
        Assert.Equal(1, world.Network.PayoutCount);
        var balances = LedgerBalances.Compute(await world.EntriesAsync(payment));
        Assert.Equal(-9_773.00m, Balance(balances, "liabilities:payable_to_merchants"));
        Assert.Equal(CryptoPaymentStatus.PayoutFailed.ToString(), CryptoPaymentMerchantView.Status(payment.Status));       // the merchant sees it, and why
    }

    [Fact]
    public async Task APayoutThatKeepsFailing_IsTriedOnlyTheConfiguredNumberOfTimes()
    {
        await using var world = new RupeeWorld(new()
        {
            ["Gateway:RupeeSettlement:MaximumPayoutAttempts"] = "3",
            ["Gateway:RupeeSettlement:PayoutRetryMinutes"] = "2",
        });
        await world.UseUpiAddressAsync();
        world.NetworkSwitch.FailEverythingWith = "NETWORK_UNAVAILABLE";
        var payment = await world.CreateAsync(10_000m);

        await world.PayAsync(payment);                                                  // the first attempt fails at once (UPI takes no time)
        for (var minute = 0; minute < 60; minute++)
        {
            world.Time.Advance(TimeSpan.FromMinutes(1));
            await world.Payments.ProcessPendingAsync(None);
        }

        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 3), (payment.Status, payment.PayoutAttempts));
        Assert.Equal(3, world.Network.PayoutCount);
        Assert.Equal(
            [Fixtures.Start, Fixtures.Start.AddMinutes(2), Fixtures.Start.AddMinutes(4)],
            payment.Events.Where(step => step.To == CryptoPaymentStatus.PayoutInitiated).Select(step => step.OccurredAt));
    }

    [Fact]
    public async Task WhenThePayoutNetworkCannotBeReached_ThePaymentWaitsSold_AndIsSentOnceItCanBe()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        world.NetworkSwitch.SendDown = true;

        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));
        Assert.Equal((CryptoPaymentStatus.Sold, 0, 0), (payment.Status, payment.PayoutAttempts, world.Network.PayoutCount));
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD"], (await world.EntriesAsync(payment)).Select(entry => entry.Kind));
        world.NetworkSwitch.SendDown = false;
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, 1, 1), (payment.Status, payment.PayoutAttempts, world.Network.PayoutCount));
    }

    [Fact]
    public async Task WhenTheNetworkCannotSayHowThePayoutIsGoing_ThePaymentWaits_AndAsksAgainLater()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(2));
        world.NetworkSwitch.ProgressDown = true;

        await Assert.ThrowsAsync<TimeoutException>(() => world.ProcessAsync(payment));
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, payment.Status);
        world.NetworkSwitch.ProgressDown = false;
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal((CryptoPaymentStatus.Completed, 1), (payment.Status, world.Network.PayoutCount));
    }

    [Fact]
    public async Task WhenTheExchangeCannotBeReached_NothingIsSoldOrBooked_UntilItCanBe()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);
        world.ExchangeSwitch.Down = true;

        await Assert.ThrowsAsync<TimeoutException>(() => world.PayAsync(payment));
        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, 0), (payment.Status, world.Exchange.SaleCount));
        Assert.Equal(["CRYPTO_RECEIVED"], (await world.EntriesAsync(payment)).Select(entry => entry.Kind));
        world.ExchangeSwitch.Down = false;
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
    }

    // ---- where the payout goes ----

    [Fact]
    public async Task ADestinationWithdrawnBeforeThePayout_IsNeverPaidInto_ThePaymentWaitsForAPerson()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, bank.DestinationId, None);
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);          // even with another account now in use

        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromHours(1));
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal((CryptoPaymentStatus.Sold, 0), (payment.Status, world.Network.PayoutCount));     // sold, so the merchant's share is fixed in rupees, but not sent
        Assert.Equal(-9_768.00m, Balance(LedgerBalances.Compute(await world.EntriesAsync(payment)), "liabilities:payable_to_merchants"));
    }

    [Fact]
    public async Task ADestinationTheMerchantReplacedBeforeThePayout_IsStillPaidInto_ItIsItsOwnCheckedAccount()
    {
        await using var world = new RupeeWorld();
        var first = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);
        var second = await world.UseBankAccountAsync(SandboxBeneficiaries.BankMatchingOther);        // takes over at once: no cooling-off here
        Assert.Equal(second.DestinationId, (await world.Destinations.CurrentAsync(RupeeWorld.Client, PayoutDestinationKind.BankAccount, None))!.DestinationId);

        await world.PayAsync(payment);

        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, first.Display), (payment.Status, payment.Payout!.DestinationLabel));
    }

    [Fact]
    public async Task ADestinationWithdrawnAfterAFailedPayout_IsNotTriedAgain()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutFailsOnce);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.ProcessAsync(payment);
        Assert.Equal(CryptoPaymentStatus.PayoutFailed, payment.Status);

        await world.Destinations.DisableByMerchantAsync(RupeeWorld.Client, bank.DestinationId, None);
        world.Time.Advance(TimeSpan.FromHours(1));
        await world.ProcessAsync(payment);

        Assert.Equal((CryptoPaymentStatus.PayoutFailed, 1, 1), (payment.Status, payment.PayoutAttempts, world.Network.PayoutCount));
    }

    // ---- the parts every payment in crypto shares ----

    [Fact]
    public async Task APaymentHeldForAPerson_IsSoldAndPaidOutOnlyOnceApproved()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);

        await world.PayAsync(payment, from: SandboxWalletScreening.HighRiskAddress);
        Assert.Equal((CryptoPaymentStatus.ComplianceReview, 0), (payment.Status, world.Exchange.SaleCount));
        await world.Services.GetRequiredService<CryptoPaymentReviewService>().ReviewAsync(
            payment.PaymentId, ReviewActionKind.Approve, "officer", "The customer's wallet was checked by hand.", null, None);

        Assert.Equal((CryptoPaymentStatus.Completed, 1, 1), (payment.Status, world.Exchange.SaleCount, world.Network.PayoutCount));
    }

    [Fact]
    public async Task AWrongAmount_IsRefundedToTheCustomer_AndNothingIsSoldOrPaidOut()
    {
        await using var world = new RupeeWorld();
        await world.UseUpiAddressAsync();
        var payment = await world.CreateAsync(10_000m);
        world.Chain.Send(RupeeWorld.Payer, payment.DepositAddress!, new Money(100m, Fixtures.Usdc));
        world.Chain.Mine(RupeeWorld.Required);

        await world.ProcessAsync(payment);

        Assert.Equal(CryptoPaymentStatus.Refunded, payment.Status);
        Assert.Equal((0, 0), (world.Exchange.SaleCount, world.Network.PayoutCount));
        Assert.DoesNotContain(await world.EntriesAsync(payment), entry => entry.Kind is "CRYPTO_SOLD" or "RUPEE_PAYOUT");
    }

    [Fact]
    public async Task TheSweep_FollowsAPayoutOnItsWay_AndRetriesAFailedOneWhenItIsDue()
    {
        await using var world = new RupeeWorld();
        await world.UseBankAccountAsync(SandboxBeneficiaries.BankPayoutFailsOnce);
        var payment = await world.CreateAsync(10_000m);
        await world.PayAsync(payment);

        world.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await world.Payments.ProcessPendingAsync(None) >= 1);
        Assert.Equal(CryptoPaymentStatus.PayoutFailed, payment.Status);
        world.Time.Advance(TimeSpan.FromMinutes(15));
        await world.Payments.ProcessPendingAsync(None);
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, payment.Status);
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal(CryptoPaymentStatus.Completed, payment.Status);
    }

    [Fact]
    public async Task ThePayoutIsSentAsTheQuoteSaid_ToTheDestinationsReference()
    {
        await using var world = new RupeeWorld();
        var bank = await world.UseBankAccountAsync();
        var payment = await world.CreateAsync(10_000m);

        await world.PayAsync(payment);

        var request = Assert.Single(world.NetworkSwitch.Requests);
        var terms = (RupeeTerms)payment.Quote.Settlement;
        Assert.Equal(new PayoutRequest(payment.PaymentId, 1, PayoutRail.Imps, terms.Amount, bank.Reference, bank.Display), request);
    }

    // ---- helpers ----

    private static decimal Balance(IReadOnlyList<AccountBalance> balances, string account) =>
        balances.Where(balance => balance.Account == account).Sum(balance => balance.DebitMinusCredit);

    private static void AssertBalancedAndNothingOwed(IReadOnlyList<AccountBalance> balances)
    {
        foreach (var asset in balances.GroupBy(balance => balance.Asset))
        {
            Assert.Equal(0m, asset.Sum(balance => balance.DebitMinusCredit));
        }

        Assert.All(
            balances.Where(balance => balance.Account is "liabilities:funds_held_for_customers" or "liabilities:payable_to_merchants"),
            balance => Assert.Equal(0m, balance.DebitMinusCredit));
    }
}

/// <summary>A gateway with the sandbox partners and a merchant paid in rupees, with a clock the test moves.</summary>
internal sealed class RupeeWorld : IAsyncDisposable
{
    public const string Client = "client-a";
    public const string MerchantName = "Acme Foods Private Limited";
    public const string Payer = "0x2222222222222222222222222222222222222222";
    public const int Required = 12;                       // blocks for Ethereum in the sandbox
    private static readonly CancellationToken None = CancellationToken.None;

    public RupeeWorld(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        // Payout destinations are usable at once here; the cooling-off period has its own tests.
        var values = new Dictionary<string, string?>
        {
            ["Gateway:Fiat:Provider"] = "SandboxPartner",
            ["Gateway:Payouts:CoolingOffHours"] = "0",
        };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        services.AddCryptoPayments(configuration);
        services.AddSingleton<ScriptedExchange>();
        services.AddSingleton<IExchangeProvider>(provider => provider.GetRequiredService<ScriptedExchange>());
        services.AddSingleton<ScriptedPayoutNetwork>();
        services.AddSingleton<IPayoutNetwork>(provider => provider.GetRequiredService<ScriptedPayoutNetwork>());
        configure?.Invoke(services);
        Services = services.BuildServiceProvider(validateScopes: true);
    }

    public ManualTimeProvider Time { get; } = new(Fixtures.Start);

    public ServiceProvider Services { get; }

    public CryptoPaymentService Payments => Services.GetRequiredService<CryptoPaymentService>();

    public PayoutDestinationService Destinations => Services.GetRequiredService<PayoutDestinationService>();

    public SandboxChain Chain => Services.GetRequiredService<SandboxChain>();

    public SandboxExchange Exchange => Services.GetRequiredService<SandboxExchange>();

    public SandboxPayoutNetwork Network => Services.GetRequiredService<SandboxPayoutNetwork>();

    public ScriptedExchange ExchangeSwitch => Services.GetRequiredService<ScriptedExchange>();

    public ScriptedPayoutNetwork NetworkSwitch => Services.GetRequiredService<ScriptedPayoutNetwork>();

    public async Task<PayoutDestination> UseBankAccountAsync(string account = SandboxBeneficiaries.BankMatching)
    {
        var (destination, _) = await Destinations.RegisterBankAccountAsync(Client, MerchantName, account, SandboxBeneficiaries.TestIfsc, null, None);
        Assert.True(destination.IsUsableAt(Time.GetUtcNow()));
        return destination;
    }

    public async Task<PayoutDestination> UseUpiAddressAsync(string address = SandboxBeneficiaries.UpiMatching)
    {
        var (destination, _) = await Destinations.RegisterUpiAddressAsync(Client, MerchantName, address, null, None);
        Assert.True(destination.IsUsableAt(Time.GetUtcNow()));
        return destination;
    }

    public async Task UseWalletAsync(string address)
    {
        var settlement = Services.GetRequiredService<SettlementService>();
        var (wallet, _) = await settlement.RegisterAsync(Client, "ethereum", address, null, None);
        if (wallet.Status == SettlementWalletStatus.UnderReview)
        {
            await settlement.ApproveAsync(wallet.WalletId, "officer", "Test wallet, approved for this scenario.", None);
        }

        Assert.Equal(address, (await settlement.CurrentAsync(Client, "ethereum", None))!.Address);
    }

    /// <summary>A payment of <paramref name="inr"/> rupees, paid in USDC on Ethereum, the merchant paid as <paramref name="settleIn"/> says.</summary>
    public Task<CryptoPaymentOrder> CreateAsync(decimal inr, string customer = SandboxCustomerDirectory.Verified, string? settleIn = "INR") =>
        Payments.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", inr, "USDC@ethereum", customer, settleIn), None);

    /// <summary>The customer sends the exact amount, the transfer is confirmed, and the gateway moves the payment on as far as it can.</summary>
    public async Task PayAsync(CryptoPaymentOrder payment, string from = Payer)
    {
        Chain.Send(from, payment.DepositAddress!, payment.Quote.PayAmount);
        Chain.Mine(Required);
        await ProcessAsync(payment);
    }

    public Task ProcessAsync(CryptoPaymentOrder payment) => Payments.ProcessAsync(payment.PaymentId, None);

    public Task<IReadOnlyList<JournalEntry>> EntriesAsync(CryptoPaymentOrder payment) =>
        Services.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None);

    public async Task<int> CountPaymentsAsync() =>
        (await Services.GetRequiredService<ICryptoPaymentStore>().FindByStatusAsync(Enum.GetValues<CryptoPaymentStatus>(), None)).Count;

    public ValueTask DisposeAsync() => Services.DisposeAsync();
}

/// <summary>The sandbox exchange, which a test can take down.</summary>
public sealed class ScriptedExchange(SandboxExchange inner) : IExchangeProvider
{
    public bool Down { get; set; }

    public string Name => inner.Name;

    public Task<CryptoSale> SellAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) =>
        Down ? throw new TimeoutException("The exchange did not answer.") : inner.SellAsync(payment, cancellationToken);
}

/// <summary>The sandbox payout network, with switches a test can flip, and a record of what it was asked to send.</summary>
public sealed class ScriptedPayoutNetwork(SandboxPayoutNetwork inner) : IPayoutNetwork
{
    private readonly List<PayoutRequest> _requests = [];

    /// <summary>While set, sending a payout fails, as it does when the network cannot be reached.</summary>
    public bool SendDown { get; set; }

    /// <summary>While set, the network takes a payout, and its answer is lost on the way back: sending fails all the same.</summary>
    public bool LoseAnswers { get; set; }

    /// <summary>While set, the network's answer names this beneficiary, whomever the payout is for: a mix-up at the payout partner.</summary>
    public string? AnswerNames { get; set; }

    /// <summary>While set, asking how a payout is going fails.</summary>
    public bool ProgressDown { get; set; }

    /// <summary>What a failing call throws: the network not answering, unless a test sets another error.</summary>
    public Func<Exception> Failure { get; set; } = () => new TimeoutException("The payout network did not answer.");

    /// <summary>While set, every payout whose time is up fails with this network code instead of going through.</summary>
    public string? FailEverythingWith { get; set; }

    /// <summary>How far the network's clock is from the gateway's: the times it gives are moved by this much.</summary>
    public TimeSpan ClockOffset { get; set; }

    /// <summary>How long sending takes, in real time: lets callers that run at once overlap, as they would on a slow network.</summary>
    public TimeSpan SendDelay { get; set; }

    public IReadOnlyList<PayoutRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public string Name => inner.Name;

    public async Task<PayoutSent> SendAsync(PayoutRequest request, CancellationToken cancellationToken)
    {
        if (SendDown)
        {
            throw Failure();
        }

        lock (_requests)
        {
            _requests.Add(request);
        }

        if (SendDelay > TimeSpan.Zero)
        {
            await Task.Delay(SendDelay, cancellationToken);
        }

        var sent = await inner.SendAsync(request, cancellationToken);
        if (LoseAnswers)
        {
            throw Failure();
        }

        return sent with { InitiatedAt = sent.InitiatedAt + ClockOffset, BeneficiaryReference = AnswerNames ?? sent.BeneficiaryReference };
    }

    public async Task<PayoutProgress> GetProgressAsync(string reference, CancellationToken cancellationToken)
    {
        if (ProgressDown)
        {
            throw Failure();
        }

        var progress = await inner.GetProgressAsync(reference, cancellationToken);
        var at = progress.At + ClockOffset;
        return FailEverythingWith is { } code && progress.Outcome != PayoutOutcome.Pending
            ? new PayoutProgress(PayoutOutcome.Failed, at, code)
            : progress with { At = at };
    }
}

/// <summary>Whether the custodian's fee estimate answers.</summary>
public sealed class FeeEstimateSwitch
{
    public bool Down { get; set; }
}

/// <summary>The sandbox custodian, whose fee estimate a test can take down.</summary>
public sealed class FeeEstimateDownCustody(ICustodyProvider inner, FeeEstimateSwitch estimates) : ICustodyProvider
{
    public string Name => inner.Name;

    public bool IsValidAddress(Asset asset, string address) => inner.IsValidAddress(asset, address);

    public int RequiredConfirmations(Asset asset) => inner.RequiredConfirmations(asset);

    public Task<Money> EstimateCustomerNetworkFeeAsync(Asset asset, CancellationToken cancellationToken) =>
        estimates.Down ? throw new TimeoutException("The custodian did not answer.") : inner.EstimateCustomerNetworkFeeAsync(asset, cancellationToken);

    public Task<CryptoTransfer> SendAsync(PaymentOrder order, CancellationToken cancellationToken) => inner.SendAsync(order, cancellationToken);
}

/// <summary>A wallet-screening provider that never answers: a timeout, unless a test has it fail in another way.</summary>
public sealed class UnreachableWalletScreening(Func<Exception>? failure = null) : IWalletScreening
{
    public Task<WalletScreeningResult> ScreenAsync(Asset asset, string address, CancellationToken cancellationToken) =>
        throw failure?.Invoke() ?? new TimeoutException("The wallet-screening provider did not answer.");
}
