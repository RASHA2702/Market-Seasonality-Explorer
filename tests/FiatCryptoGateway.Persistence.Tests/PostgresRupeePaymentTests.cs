using FiatCryptoGateway.Application.Compliance;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// Payments whose merchant is paid in rupees, stored in a real PostgreSQL: the rupee figures, the merchant's payout destination, the
/// sale and every payout sent, read back by another gateway instance at each step.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresRupeePaymentTests(PostgresFixture fixture)
{
    private const string Payer = "0x2222222222222222222222222222222222222222";
    private const int Required = 12;
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ARupeePayment_IsIdenticalWhenReloadedByAnotherInstance_AtEachStep()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(first);
        var service = first.GetRequiredService<CryptoPaymentService>();
        var created = await service.CreateAsync(merchant, RupeeCommand(), None);

        // A second instance shares nothing with the first except the database.
        await using var second = BuildServices(time);
        var store = second.GetRequiredService<ICryptoPaymentStore>();
        var fresh = (await store.FindAsync(created.PaymentId, None))!;
        var terms = Assert.IsType<RupeeTerms>(fresh.Quote.Settlement);
        Assert.Equal(created.Quote.Settlement, terms);
        Assert.Equal(("50.00", "150.00", "27.00", "5.00", "9768.00", PayoutRail.Imps), (terms.Spread.ToFixedString(), terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.PayoutFee.ToFixedString(), terms.Amount.ToFixedString(), terms.Rail));
        Assert.Equal("INR", terms.Amount.Asset.Id.ToString());
        Assert.Equal((created.PayoutDestinationId, string.Empty), (fresh.PayoutDestinationId, fresh.MerchantAddress));
        Assert.NotNull(fresh.PayoutDestinationId);
        Assert.Null(fresh.Sale);
        Assert.Empty(fresh.Payouts);
        Assert.Equal(("10000.00", "118.000000"), (fresh.Quote.Price.ToFixedString(), fresh.Quote.PayAmount.ToFixedString()));

        var paid = await PayAsync(first, created);                                          // IMPS: sold and sent, not yet confirmed
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, paid.Status);
        var sent = (await store.FindAsync(created.PaymentId, None))!;
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, sent.Status);
        Assert.Equal(paid.Sale, sent.Sale);
        Assert.NotNull(sent.Sale);
        Assert.Equal((SandboxExchange.ProviderName, created.Quote.PayAmount, "9990.00"), (sent.Sale!.Provider, sent.Sale.Sold, sent.Sale.Proceeds.ToFixedString()));
        Assert.Equal(paid.Payouts, sent.Payouts);
        Assert.Single(sent.Payouts);
        Assert.Equal((SandboxPayoutNetwork.ProviderName, PayoutRail.Imps, "9768.00", "5.00", "Test Bank XXXX0001", Start, (DateTimeOffset?)null),
            (sent.Payout!.Provider, sent.Payout.Rail, sent.Payout.Amount.ToFixedString(), sent.Payout.NetworkFeePaid.ToFixedString(), sent.Payout.DestinationLabel, sent.Payout.InitiatedAt, sent.Payout.CompletedAt));

        time.Advance(TimeSpan.FromMinutes(2));
        var done = await service.ProcessAsync(created.PaymentId, None);
        var completed = (await store.FindAsync(created.PaymentId, None))!;

        Assert.Equal(CryptoPaymentStatus.Completed, completed.Status);
        Assert.Equal(done.Payouts, completed.Payouts);
        Assert.Equal(sent.Payout with { CompletedAt = Start.AddMinutes(1) }, completed.Payout);
        Assert.Equal(Start.AddMinutes(1), completed.Payout!.CompletedAt);                 // the network's time, not when it was seen
        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "CRYPTO_SOLD", "PAYOUT_INITIATED", "PAYOUT_COMPLETED"],
            completed.Events.Select(step => step.Reason));
        Assert.Equal((1, Start.AddMinutes(2)), (completed.PayoutAttempts, completed.UpdatedAt));
        Assert.Equal(ComplianceScreeningService.NoWalletScreener, completed.ComplianceHistory[0].Screener);

        var entries = await second.GetRequiredService<ILedgerStore>().ListAsync(created.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], entries.Select(entry => entry.Kind));
        Assert.Equal(new ExternalReference(SandboxExchange.ProviderName, sent.Sale.ExecutionId, sent.Sale.Proceeds, sent.Sale.ExecutedAt), entries[1].External);
        Assert.Equal(new ExternalReference(SandboxPayoutNetwork.ProviderName, completed.Payout.Reference, completed.Payout.Amount, Start.AddMinutes(1)), entries[2].External);
        var balances = LedgerBalances.Compute(entries);
        Assert.All(balances.GroupBy(balance => balance.Asset), asset => Assert.Equal(0m, asset.Sum(balance => balance.DebitMinusCredit)));
        Assert.All(
            balances.Where(balance => balance.Account is "liabilities:funds_held_for_customers" or "liabilities:payable_to_merchants"),
            balance => Assert.Equal(0m, balance.DebitMinusCredit));
    }

    [Fact]
    public async Task ThePayoutsTimes_AreTheNetworksOwn_WhenItsClockDiffersFromOurs()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildServices(time, behind: TimeSpan.FromSeconds(3));
        var merchant = await NewRupeeMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payment = await service.CreateAsync(merchant, RupeeCommand(), None);
        await PayAsync(services, payment);
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        Assert.Equal(Start.AddSeconds(-3), (await store.FindAsync(payment.PaymentId, None))!.Payout!.InitiatedAt);

        time.Advance(TimeSpan.FromMinutes(2));
        await service.ProcessAsync(payment.PaymentId, None);
        var completed = (await store.FindAsync(payment.PaymentId, None))!;

        Assert.Equal((Start.AddSeconds(-3), Start.AddSeconds(57)), (completed.Payout!.InitiatedAt, completed.Payout.CompletedAt!.Value));
        Assert.Equal(Start.AddMinutes(2), completed.UpdatedAt);
        var payout = (await services.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None))[^1];
        Assert.Equal(Start.AddSeconds(57), payout.External!.OccurredAt);
    }

    [Fact]
    public async Task EveryPayoutSent_IsKeptInTheDatabase_InOrder_WithTheNetworksOwnReferences()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(services, SandboxBeneficiaries.BankPayoutFailsOnce);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payment = await service.CreateAsync(merchant, RupeeCommand(), None);
        await PayAsync(services, payment);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(CryptoPaymentStatus.PayoutFailed, (await service.ProcessAsync(payment.PaymentId, None)).Status);      // the first payout times out
        time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, (await service.ProcessAsync(payment.PaymentId, None)).Status);   // sent again
        time.Advance(TimeSpan.FromMinutes(1));
        var done = await service.ProcessAsync(payment.PaymentId, None);                                                   // and confirmed

        await using var other = BuildServices(time);
        var reloaded = (await other.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;

        Assert.Equal(CryptoPaymentStatus.Completed, reloaded.Status);
        Assert.Equal(done.Payouts, reloaded.Payouts);
        Assert.Equal(2, reloaded.Payouts.Count);
        Assert.Null(reloaded.Payouts[0].CompletedAt);
        Assert.Equal(Start.AddMinutes(17), reloaded.Payouts[1].CompletedAt);
        Assert.NotEqual(reloaded.Payouts[0].Reference, reloaded.Payouts[1].Reference);
        Assert.Equal(
            ["CRYPTO_SOLD", "PAYOUT_INITIATED", "PAYOUT_NETWORK_UNAVAILABLE", "PAYOUT_RETRIED", "PAYOUT_COMPLETED"],
            reloaded.Events.Skip(4).Select(step => step.Reason));

        var rows = new List<(int Attempt, string Reference, bool Completed)>();
        await using (var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT attempt, reference, completed_at IS NOT NULL FROM gateway.crypto_payment_payout WHERE payment_id = @id ORDER BY attempt", connection))
        {
            command.Parameters.AddWithValue("id", payment.PaymentId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        Assert.Equal([(1, done.Payouts[0].Reference, false), (2, done.Payouts[1].Reference, true)], rows);
        var entries = await services.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], entries.Select(entry => entry.Kind));       // only the payout that went through is booked
    }

    [Fact]
    public async Task APayoutTheBankSentBack_StaysFailed_AndTheMerchantIsStillOwed_AfterAReload()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(services, SandboxBeneficiaries.BankPayoutReturned);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payment = await service.CreateAsync(merchant, RupeeCommand(), None);
        await PayAsync(services, payment);
        time.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessAsync(payment.PaymentId, None);

        await using var other = BuildServices(time);
        var reloaded = (await other.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;

        Assert.Equal((CryptoPaymentStatus.PayoutFailed, "PAYOUT_DESTINATION_REJECTED", 1), (reloaded.Status, reloaded.Events[^1].Reason, reloaded.PayoutAttempts));
        Assert.Null(Assert.Single(reloaded.Payouts).CompletedAt);
        var balances = LedgerBalances.Compute(await services.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None));
        Assert.Equal(-9_768.00m, balances.Where(balance => balance.Account == "liabilities:payable_to_merchants").Sum(balance => balance.DebitMinusCredit));
    }

    [Fact]
    public async Task APayoutAPersonSendsElsewhere_IsKeptWithTheDecisionAndTheNewDestination_AfterAReload()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(services, SandboxBeneficiaries.BankPayoutReturned);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payment = await service.CreateAsync(merchant, RupeeCommand(), None);
        await PayAsync(services, payment);
        time.Advance(TimeSpan.FromMinutes(1));
        var failed = await service.ProcessAsync(payment.PaymentId, None);                 // the bank sends it back
        var (replacement, _) = await services.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(
            merchant, merchant, SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.TestIfsc, null, None);
        var reviews = services.GetRequiredService<CryptoPaymentReviewService>();
        Assert.Contains(await reviews.GetPayoutQueueAsync(None), item => item.Payment.PaymentId == payment.PaymentId);

        await reviews.RedirectPayoutAsync(payment.PaymentId, "officer", "The merchant's first account was closed.", None);

        await using var other = BuildServices(time);
        var reloaded = (await other.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, replacement.DestinationId, 2), (reloaded.Status, reloaded.PayoutDestinationId, reloaded.PayoutAttempts));
        Assert.Equal(["Test Bank XXXX0008", "Test Bank XXXX0007"], reloaded.Payouts.Select(payout => payout.DestinationLabel));
        Assert.Equal(failed.Payouts[0], reloaded.Payouts[0]);
        var action = Assert.Single(reloaded.ReviewActions);
        Assert.Equal((ReviewActionKind.RedirectPayout, "officer", "The merchant's first account was closed.", Start.AddMinutes(1)),
            (action.Kind, action.Reviewer, action.Reason, action.OccurredAt));
        Assert.DoesNotContain(await other.GetRequiredService<CryptoPaymentReviewService>().GetPayoutQueueAsync(None), item => item.Payment.PaymentId == payment.PaymentId);

        time.Advance(TimeSpan.FromMinutes(1));
        var done = await service.ProcessAsync(payment.PaymentId, None);                    // followed by the instance that sent it
        Assert.Equal((CryptoPaymentStatus.Completed, replacement.DestinationId), (done.Status, done.PayoutDestinationId));
        var balances = LedgerBalances.Compute(await other.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None));
        Assert.Equal(0m, balances.Where(balance => balance.Account == "liabilities:payable_to_merchants").Sum(balance => balance.DebitMinusCredit));
    }

    [Fact]
    public async Task APayoutWhoseAnswerWasLost_IsStoredForTheAccountItWentTo_ThoughAPersonHasSinceSentItElsewhere()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildLostAnswerServices(time);
        var merchant = await NewRupeeMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var payment = await service.CreateAsync(merchant, RupeeCommand(), None);
        await LoseTheAnswerAsync(services, () => PayAsync(services, payment));             // the network took the gateway's first payout
        await payouts.DisableByMerchantAsync(merchant, payment.PayoutDestinationId!.Value, None);
        await payouts.RegisterBankAccountAsync(merchant, merchant, SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.TestIfsc, null, None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => services.GetRequiredService<CryptoPaymentReviewService>().RedirectPayoutAsync(
            payment.PaymentId, "officer", "The merchant withdrew its first account.", None));

        Assert.Equal("PAYOUT_ALREADY_SENT", refusal.Code);
        await using var other = BuildServices(time);
        var reloaded = (await other.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;
        Assert.Equal((CryptoPaymentStatus.PayoutInitiated, payment.PayoutDestinationId, "Test Bank XXXX0001"),
            (reloaded.Status, reloaded.PayoutDestinationId, Assert.Single(reloaded.Payouts).DestinationLabel));
        Assert.Empty(reloaded.ReviewActions);

        time.Advance(TimeSpan.FromMinutes(1));
        var done = await service.ProcessAsync(payment.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.Completed, 1), (done.Status, services.GetRequiredService<SandboxPayoutNetwork>().PayoutCount));
        var balances = LedgerBalances.Compute(await other.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None));
        Assert.Equal(0m, balances.Where(balance => balance.Account == "liabilities:payable_to_merchants").Sum(balance => balance.DebitMinusCredit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]                                                                     // the database lets a payment move only to an approved account
    public async Task ARedirectWhoseAnswerWasLost_IsStoredWithItsPayout_WhenTheGatewayThenSendsToTheFirstAccount(bool withdrawn)
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildLostAnswerServices(time);
        var merchant = await NewRupeeMerchantAsync(services, SandboxBeneficiaries.BankPayoutFailsOnce);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var payment = await service.CreateAsync(merchant, RupeeCommand(), None);
        await PayAsync(services, payment);
        time.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessAsync(payment.PaymentId, None);                               // failed, and worth another try later
        var (second, _) = await payouts.RegisterBankAccountAsync(
            merchant, merchant, SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.TestIfsc, null, None);
        await LoseTheAnswerAsync(services, () => services.GetRequiredService<CryptoPaymentReviewService>().RedirectPayoutAsync(
            payment.PaymentId, "officer", "The merchant has a new account.", None));
        if (withdrawn)
        {
            await payouts.DisableByMerchantAsync(merchant, second.DestinationId, None);
        }

        time.Advance(TimeSpan.FromMinutes(15));
        await service.ProcessAsync(payment.PaymentId, None);                               // the gateway's own retry finds it, gone through by now

        await using var other = BuildServices(time);
        var reloaded = (await other.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;
        Assert.Equal((CryptoPaymentStatus.Completed, withdrawn ? payment.PayoutDestinationId : second.DestinationId), (reloaded.Status, reloaded.PayoutDestinationId));
        Assert.Equal(["Test Bank XXXX0009", "Test Bank XXXX0007"], reloaded.Payouts.Select(payout => payout.DestinationLabel));
        Assert.Equal(2, services.GetRequiredService<SandboxPayoutNetwork>().PayoutCount);
    }

    [Fact]
    public async Task APayoutDecisionTheDatabaseRefuses_LeavesThePaymentAsItWas()
    {
        // The database's own guard: a destination change from a payment whose payout is on its way is refused there too.
        await using var services = BuildServices(new ManualTimeProvider(Start));
        var merchant = await NewRupeeMerchantAsync(services);
        var paid = await PayAsync(services, await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, RupeeCommand(), None));
        Assert.Equal(CryptoPaymentStatus.PayoutInitiated, paid.Status);
        var (other, _) = await services.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(
            merchant, merchant, SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.TestIfsc, null, None);
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("UPDATE gateway.crypto_payment SET payout_destination_id = @destination WHERE payment_id = @id", connection);
        command.Parameters.AddWithValue("destination", other.DestinationId);
        command.Parameters.AddWithValue("id", paid.PaymentId);

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal("LG004", refusal.SqlState);
        Assert.Equal(paid.PayoutDestinationId, (await services.GetRequiredService<ICryptoPaymentStore>().FindAsync(paid.PaymentId, None))!.PayoutDestinationId);
    }

    [Fact]
    public async Task TheExchangesAndThePayoutNetworksReports_MatchTheRealBooks()
    {
        // A day of its own, so the other tests' entries (kept in the same database) are not in the books being compared.
        var day = new DateOnly(2034, 5, 20);
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 5, 20, 6, 0, 0, TimeSpan.Zero));       // 11:30 in India
        await using var services = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(services, SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.UpiPayoutReturned);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var returned = await PayAsync(services, await service.CreateAsync(merchant, RupeeCommand(), None));   // UPI, sent back at once
        var imps = await PayAsync(services, await service.CreateAsync(merchant, RupeeCommand() with { PriceAmount = 200_000m }, None));
        time.Advance(TimeSpan.FromMinutes(1));
        imps = await service.ProcessAsync(imps.PaymentId, None);
        Assert.Equal((CryptoPaymentStatus.PayoutFailed, CryptoPaymentStatus.Completed), (returned.Status, imps.Status));
        time.Advance(TimeSpan.FromDays(1));

        var runs = await services.GetRequiredService<ReconciliationService>().RunAsync(day, None);

        var exchange = Assert.Single(runs, run => run.Provider == SandboxExchange.ProviderName);
        var network = Assert.Single(runs, run => run.Provider == SandboxPayoutNetwork.ProviderName);
        Assert.Equal((2, 2, 2, true), (exchange.ReportLines, exchange.LedgerEntries, exchange.Matched, exchange.Clean));
        Assert.Equal((1, 1, 1, true), (network.ReportLines, network.LedgerEntries, network.Matched, network.Clean));   // the payout sent back moved nothing
        Assert.All(runs, run => Assert.True(run.Clean, $"{run.Provider}: {run.Discrepancies.Count} differences"));
        var stored = await services.GetRequiredService<IReconciliationStore>().ListAsync(day, 10, None);
        Assert.Contains(stored, run => run.RunId == network.RunId);
    }

    [Fact]
    public async Task ThePaymentsTheSweepLooksAt_IncludeTheStepsOfPayingInRupees()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildServices(time);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        // Sold, and waiting: its bank account was withdrawn after the customer was given the price.
        var withdrawn = await NewRupeeMerchantAsync(services);
        var sold = await service.CreateAsync(withdrawn, RupeeCommand(), None);
        await payouts.DisableByMerchantAsync(withdrawn, sold.PayoutDestinationId!.Value, None);
        var soldNow = await PayAsync(services, sold);
        // Sent over IMPS, not yet confirmed.
        var onItsWay = await service.CreateAsync(await NewRupeeMerchantAsync(services), RupeeCommand(), None);
        await PayAsync(services, onItsWay);
        // Sent back by the bank.
        var sentBack = await service.CreateAsync(await NewRupeeMerchantAsync(services, SandboxBeneficiaries.BankPayoutReturned), RupeeCommand(), None);
        await PayAsync(services, sentBack);
        time.Advance(TimeSpan.FromSeconds(59));
        var onItsWayNow = await service.ProcessAsync(onItsWay.PaymentId, None);
        time.Advance(TimeSpan.FromSeconds(1));
        var sentBackNow = await service.ProcessAsync(sentBack.PaymentId, None);
        Assert.Equal(
            (CryptoPaymentStatus.Sold, CryptoPaymentStatus.PayoutInitiated, CryptoPaymentStatus.PayoutFailed),
            (soldNow.Status, onItsWayNow.Status, sentBackNow.Status));

        var actionable = await services.GetRequiredService<ICryptoPaymentStore>().ListActionableAsync(Start.AddDays(-1), None);

        Assert.Contains(sold.PaymentId, actionable);
        Assert.Contains(onItsWay.PaymentId, actionable);
        Assert.Contains(sentBack.PaymentId, actionable);
    }

    [Fact]
    public async Task TwoInstances_RacingOnOneRupeePayment_SellAndPayOnlyOnce()
    {
        var time = new ManualTimeProvider(Start);
        await using var instanceA = BuildServices(time);
        await using var instanceB = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(instanceA, bank: null, upi: SandboxBeneficiaries.UpiMatching);
        var payment = await ReadyToSellAsync(instanceA, merchant);

        await Task.WhenAll(
            instanceA.GetRequiredService<CryptoPaymentService>().ProcessAsync(payment.PaymentId, None),
            instanceB.GetRequiredService<CryptoPaymentService>().ProcessAsync(payment.PaymentId, None));

        // Each instance has its own simulated exchange and payout network, so only the cross-instance lock prevents a second sale.
        var sales = instanceA.GetRequiredService<SandboxExchange>().SaleCount + instanceB.GetRequiredService<SandboxExchange>().SaleCount;
        var sends = instanceA.GetRequiredService<SandboxPayoutNetwork>().PayoutCount + instanceB.GetRequiredService<SandboxPayoutNetwork>().PayoutCount;
        Assert.Equal((1, 1), (sales, sends));
        var stored = (await instanceA.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;
        Assert.Equal(CryptoPaymentStatus.Completed, stored.Status);
        Assert.Single(stored.Payouts);
        var entries = await instanceA.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], entries.Select(entry => entry.Kind));
    }

    [Fact]
    public async Task APaymentWhosePayoutsDisagreeWithItsHistory_IsRefusedRatherThanTrusted()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = BuildServices(time);
        var merchant = await NewRupeeMerchantAsync(services);
        var payment = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, RupeeCommand(), None);
        await PayAsync(services, payment);
        await using (var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO gateway.crypto_payment_payout (
                payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at)
            SELECT payment_id, 2, provider, reference || '-again', rail, amount, network_fee_paid, destination_label, initiated_at
              FROM gateway.crypto_payment_payout
             WHERE payment_id = @id AND attempt = 1
            """,
            connection))
        {
            command.Parameters.AddWithValue("id", payment.PaymentId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None));

        Assert.Contains("2 payouts", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheQuoteOfAStoredRupeePayment_CannotBeChangedInTheDatabase()
    {
        await using var services = BuildServices(new ManualTimeProvider(Start));
        var merchant = await NewRupeeMerchantAsync(services);
        var payment = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, RupeeCommand(), None);
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE gateway.crypto_payment SET settlement_amount = settlement_amount + 1, spread = spread - 1 WHERE payment_id = @id", connection);
        command.Parameters.AddWithValue("id", payment.PaymentId);

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal("LG004", refusal.SqlState);
        var stored = (await services.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;
        Assert.Equal(payment.Quote.Settlement, stored.Quote.Settlement);
    }

    // ---- helpers ----

    private ServiceProvider BuildServices(TimeProvider time, TimeSpan? behind = null) =>
        fixture.BuildServices(
            time,
            settings: new Dictionary<string, string?> { ["Gateway:Payouts:CoolingOffHours"] = "0" },
            configure: behind is not { } offset
                ? null
                : services => services.AddSingleton<IPayoutNetwork>(provider => new SlowClockPayoutNetwork(provider.GetRequiredService<SandboxPayoutNetwork>(), offset)));

    /// <summary>The same, with a payout network whose answers a test can lose (<see cref="LoseTheAnswerAsync"/>).</summary>
    private ServiceProvider BuildLostAnswerServices(TimeProvider time) =>
        fixture.BuildServices(
            time,
            settings: new Dictionary<string, string?> { ["Gateway:Payouts:CoolingOffHours"] = "0" },
            configure: services =>
            {
                services.AddSingleton<LostAnswerPayoutNetwork>();
                services.AddSingleton<IPayoutNetwork>(provider => provider.GetRequiredService<LostAnswerPayoutNetwork>());
            });

    /// <summary>Runs <paramref name="send"/> while the network takes the payout it is sent and its answer is lost.</summary>
    private static async Task LoseTheAnswerAsync(ServiceProvider services, Func<Task> send)
    {
        var network = services.GetRequiredService<LostAnswerPayoutNetwork>();
        var taken = services.GetRequiredService<SandboxPayoutNetwork>().PayoutCount;
        network.LoseAnswers = true;
        Assert.NotNull(await Record.ExceptionAsync(send));
        network.LoseAnswers = false;
        Assert.Equal(taken + 1, services.GetRequiredService<SandboxPayoutNetwork>().PayoutCount);
    }

    private static CreateCryptoPaymentCommand RupeeCommand() =>
        new("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified, "INR");

    /// <summary>A new merchant with a bank account and, if asked, a UPI address in use, both in its own name.</summary>
    private static async Task<string> NewRupeeMerchantAsync(ServiceProvider services, string? bank = SandboxBeneficiaries.BankMatching, string? upi = null)
    {
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        if (bank is not null)
        {
            var (destination, _) = await payouts.RegisterBankAccountAsync(merchant, merchant, bank, SandboxBeneficiaries.TestIfsc, null, None);
            Assert.Equal(PayoutDestinationStatus.Approved, destination.Status);
        }

        if (upi is not null)
        {
            var (destination, _) = await payouts.RegisterUpiAddressAsync(merchant, merchant, upi, null, None);
            Assert.Equal(PayoutDestinationStatus.Approved, destination.Status);
        }

        return merchant;
    }

    /// <summary>
    /// The customer sends the exact amount, it is confirmed, and the gateway moves the payment on as far as it can. Returns the payment
    /// as the gateway left it: with a database, every step works on a copy read afresh, never on the one passed in.
    /// </summary>
    private static async Task<CryptoPaymentOrder> PayAsync(ServiceProvider services, CryptoPaymentOrder payment)
    {
        var chain = services.GetRequiredService<SandboxChain>();
        chain.Send(Payer, payment.DepositAddress!, payment.Quote.PayAmount);
        chain.Mine(Required);
        return await services.GetRequiredService<CryptoPaymentService>().ProcessAsync(payment.PaymentId, None);
    }

    /// <summary>
    /// A payment paid in rupees whose exact deposit is confirmed and approved, saved with its deposit entry: ready to be sold, with
    /// the sweep not yet run.
    /// </summary>
    private static async Task<CryptoPaymentOrder> ReadyToSellAsync(ServiceProvider services, string merchant)
    {
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var payment = (await store.FindAsync(
            (await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, RupeeCommand(), None)).PaymentId, None))!;
        var now = Start.AddMinutes(5);
        var hash = $"0xdeposit{payment.PaymentId:N}";
        payment.RecordDeposit(new CryptoDeposit(hash, Payer, payment.Quote.PayAmount, Start.AddMinutes(1), Required, null), now);
        payment.RecordConfirmations(hash, Required, Required, now);
        payment.ApplyCompliance(new ComplianceDecision(payment.PaymentId, ComplianceOutcome.Approved, [], "test", now), now);
        await store.SaveAsync(payment, [CryptoPaymentPostings.DepositReceived(payment, "sandbox-custody", now)], None);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        return payment;
    }
}

/// <summary>The sandbox payout network with its clock <paramref name="behind"/> the gateway's, as a real network's often is.</summary>
public sealed class SlowClockPayoutNetwork(SandboxPayoutNetwork inner, TimeSpan behind) : IPayoutNetwork
{
    public string Name => inner.Name;

    public async Task<PayoutSent> SendAsync(PayoutRequest request, CancellationToken cancellationToken)
    {
        var sent = await inner.SendAsync(request, cancellationToken);
        return sent with { InitiatedAt = sent.InitiatedAt - behind };
    }

    public async Task<PayoutProgress> GetProgressAsync(string reference, CancellationToken cancellationToken)
    {
        var progress = await inner.GetProgressAsync(reference, cancellationToken);
        return progress with { At = progress.At - behind };
    }
}

/// <summary>The sandbox payout network, which takes the payouts it is sent while its answers get lost.</summary>
public sealed class LostAnswerPayoutNetwork(SandboxPayoutNetwork inner) : IPayoutNetwork
{
    public bool LoseAnswers { get; set; }

    public string Name => inner.Name;

    public async Task<PayoutSent> SendAsync(PayoutRequest request, CancellationToken cancellationToken)
    {
        var sent = await inner.SendAsync(request, cancellationToken);
        return LoseAnswers ? throw new TimeoutException("The payout network did not answer.") : sent;
    }

    public Task<PayoutProgress> GetProgressAsync(string reference, CancellationToken cancellationToken) => inner.GetProgressAsync(reference, cancellationToken);
}
