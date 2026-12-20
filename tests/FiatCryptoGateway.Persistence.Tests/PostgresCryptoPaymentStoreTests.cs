using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>Payments made in crypto, stored in a real PostgreSQL and read back by another gateway instance.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresCryptoPaymentStoreTests(PostgresFixture fixture)
{
    private const string Payer = "0x2222222222222222222222222222222222222222";
    private const int Required = 12;
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheTransitionTables_MatchTheCode()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();

        var statuses = new Dictionary<string, bool>();
        await using (var command = new NpgsqlCommand("SELECT status, is_terminal FROM gateway.crypto_payment_status", connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                statuses[reader.GetString(0)] = reader.GetBoolean(1);
            }
        }

        var transitions = new List<string>();
        await using (var command = new NpgsqlCommand("SELECT from_status || '->' || to_status FROM gateway.crypto_payment_transition", connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                transitions.Add(reader.GetString(0));
            }
        }

        var all = Enum.GetValues<CryptoPaymentStatus>();
        var expectedTransitions = all
            .SelectMany(from => all.Where(to => CryptoPaymentOrder.IsAllowedTransition(from, to)).Select(to => $"{DbName(from)}->{DbName(to)}"))
            .Order(StringComparer.Ordinal);
        var expectedTerminal = all
            .Where(from => !all.Any(to => CryptoPaymentOrder.IsAllowedTransition(from, to)))
            .Select(DbName)
            .Order(StringComparer.Ordinal);

        Assert.Equal(all.Select(DbName).Order(StringComparer.Ordinal), statuses.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(expectedTransitions, transitions.Order(StringComparer.Ordinal));
        Assert.Equal(expectedTerminal, statuses.Where(pair => pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ACompletedPayment_IsIdenticalWhenReloadedByAnotherInstance()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(first);
        var service = first.GetRequiredService<CryptoPaymentService>();
        var chain = first.GetRequiredService<SandboxChain>();
        var created = await service.CreateAsync(merchant, Command(), None);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, created.Status);

        // What the network shows is the evidence the reloaded payment is held to, not the payment as another read of the same row gives it.
        var deposit = chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);
        await service.ProcessAsync(created.PaymentId, None);
        chain.Mine(Required);
        var completed = await service.ProcessAsync(created.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.Completed, completed.Status);
        var usdc = created.Quote.PayAmount.Asset;
        var settlement = Assert.Single(chain.TransfersTo(created.MerchantAddress, usdc));

        // A second instance shares nothing with the first except the database.
        await using var second = fixture.BuildServices(time);
        var reloaded = await second.GetRequiredService<CryptoPaymentService>().GetAsync(merchant, created.PaymentId, None);

        Assert.NotSame(completed, reloaded);
        Assert.Equal(CryptoPaymentStatus.Completed, reloaded.Status);
        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "SETTLEMENT_BROADCAST", "SETTLEMENT_CONFIRMED"],
            reloaded.Events.Select(step => step.Reason));
        Assert.Equal([1, 2, 3, 4, 5, 6], reloaded.Events.Select(step => step.Sequence));
        Assert.Equal(
            [null, CryptoPaymentStatus.AwaitingDeposit, CryptoPaymentStatus.Confirming, CryptoPaymentStatus.Received, CryptoPaymentStatus.ReadyToSettle, CryptoPaymentStatus.SettlementSent],
            reloaded.Events.Select(step => step.From));
        Assert.All(reloaded.Events, step => Assert.Equal(Start, step.OccurredAt));
        Assert.Equal(2, reloaded.ComplianceHistory.Count);                       // before the address was given, and after the deposit
        Assert.All(reloaded.ComplianceHistory, decision =>
            Assert.Equal((created.PaymentId, ComplianceOutcome.Approved, "sandbox-wallet-screening", Start), (decision.OrderId, decision.Outcome, decision.Screener, decision.DecidedAt)));
        Assert.Equal((merchant, SandboxCustomerDirectory.Verified, created.MerchantAddress), (reloaded.ClientId, reloaded.CustomerId, reloaded.MerchantAddress));
        Assert.Equal((Start, Start, Start.AddMinutes(30)), (reloaded.CreatedAt, reloaded.UpdatedAt, reloaded.PayBy));
        Assert.Equal(("sandbox-custody", created.DepositAddress), (reloaded.DepositProvider, reloaded.DepositAddress));
        Assert.Equal(new CryptoDeposit(deposit.Hash, Payer, created.Quote.PayAmount, deposit.SeenAt, Required, Start), reloaded.Deposit);
        Assert.Equal(
            new CryptoTransfer(
                "sandbox-custody",
                settlement.Hash,
                created.PaymentId,
                CryptoTerms(created).Amount,
                created.MerchantAddress,
                new Money(0.0004m, first.GetRequiredService<AssetCatalog>().Get(SandboxAssets.Ether)),
                settlement.SeenAt),
            reloaded.SettlementTransfer);
        Assert.Equal(Required, reloaded.SettlementConfirmations);
        Assert.Equal(Start, reloaded.SettlementDueAt);                           // the standard schedule: due the moment it was approved, as written

        var (quote, original) = (reloaded.Quote, created.Quote);
        Assert.Equal(("10000.00", "118.000000", 0.0118m), (quote.Price.ToFixedString(), quote.PayAmount.ToFixedString(), quote.MarketRate));
        Assert.Equal(original.Settlement, quote.Settlement);
        Assert.Equal(("1.770000", "0.318600", "1.500000", "114.411400"), Terms(quote));
        Assert.Equal(("118.00", original.PricingPolicyVersion, original.CreatedAt, original.PayBy), (quote.PivotAmount.ToFixedString(), quote.PricingPolicyVersion, quote.CreatedAt, quote.PayBy));
        Assert.Equal(2, quote.PricePath.Count);
        Assert.Equal(
            original.PricePath.Select(step => (step.BaseAsset, step.QuoteAsset, step.Rate, step.ObservedAt, step.AvailableAt, step.Source)),
            quote.PricePath.Select(step => (step.BaseAsset, step.QuoteAsset, step.Rate, step.ObservedAt, step.AvailableAt, step.Source)));
        Assert.Equal(("INR", "USD", 0.0118m), (quote.PricePath[0].BaseAsset.ToString(), quote.PricePath[0].QuoteAsset.ToString(), quote.PricePath[0].Rate));

        var entries = await second.GetRequiredService<ILedgerStore>().ListAsync(created.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], entries.Select(entry => entry.Kind));
        Assert.Equal(new ExternalReference("sandbox-custody", deposit.Hash, created.Quote.PayAmount, deposit.SeenAt), entries[0].External);
        Assert.Null(entries[1].External);                                         // nothing moved on the network when the merchant fell due
        Assert.Equal(new ExternalReference("sandbox-custody", settlement.Hash, CryptoTerms(created).Amount, settlement.SeenAt), entries[2].External);
        var balances = LedgerBalances.Compute(entries);
        Assert.All(balances.GroupBy(balance => balance.Asset), asset => Assert.Equal(0m, asset.Sum(balance => balance.DebitMinusCredit)));
        Assert.Equal(0m, balances.Single(balance => balance.Account == "liabilities:funds_held_for_customers").DebitMinusCredit);
    }

    [Fact]
    public async Task ARefundedPayment_IsIdenticalWhenReloaded_AndItsLedgerMatches()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(first);
        var service = first.GetRequiredService<CryptoPaymentService>();
        var chain = first.GetRequiredService<SandboxChain>();
        var created = await service.CreateAsync(merchant, Command(), None);
        var usdc = Usdc(first);
        var deposit = chain.Send(Payer, created.DepositAddress!, new Money(100m, usdc));
        chain.Mine(Required);

        var refunded = await service.ProcessAsync(created.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.Refunded, refunded.Status);
        var sentBack = Assert.Single(chain.TransfersTo(Payer, usdc));

        await using var second = fixture.BuildServices(time);
        var reloaded = await second.GetRequiredService<CryptoPaymentService>().GetAsync(merchant, created.PaymentId, None);

        Assert.Equal(
            new CryptoRefund(
                "sandbox-custody",
                sentBack.Hash,
                created.PaymentId,
                new Money(98.5m, usdc),
                new Money(1.5m, usdc),
                Payer,
                new Money(0.0004m, first.GetRequiredService<AssetCatalog>().Get(SandboxAssets.Ether)),
                sentBack.SeenAt),
            reloaded.Refund);
        Assert.Equal(new CryptoDeposit(deposit.Hash, Payer, new Money(100m, usdc), deposit.SeenAt, Required, Start), reloaded.Deposit);
        Assert.Equal("DEPOSIT_AMOUNT_MISMATCH", reloaded.Events.Single(step => step.To == CryptoPaymentStatus.RefundPending).Reason);
        Assert.Equal(CryptoPaymentStatus.Refunded, reloaded.Status);
        var entries = await second.GetRequiredService<ILedgerStore>().ListAsync(created.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_REFUNDED"], entries.Select(entry => entry.Kind));
        Assert.Equal(new ExternalReference("sandbox-custody", sentBack.Hash, new Money(98.5m, usdc), sentBack.SeenAt), entries[1].External);
        Assert.All(LedgerBalances.Compute(entries).Where(balance => balance.Account == "liabilities:funds_held_for_customers"),
            balance => Assert.Equal(0m, balance.DebitMinusCredit));
    }

    [Fact]
    public async Task ReviewerActions_AreKeptAcrossSeveralSaves_AndReloadedInOrder()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(first);
        var store = first.GetRequiredService<ICryptoPaymentStore>();
        var payment = (await store.FindAsync((await first.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None)).PaymentId, None))!;
        var hash = $"0xdeposit{payment.PaymentId:N}";
        payment.RecordDeposit(new CryptoDeposit(hash, SandboxWalletScreening.HighRiskAddress, payment.Quote.PayAmount, Start.AddMinutes(1), Required, null), Start.AddMinutes(2));
        payment.RecordConfirmations(hash, Required, Required, Start.AddMinutes(2));
        payment.ApplyCompliance(new ComplianceDecision(payment.PaymentId, ComplianceOutcome.ManualReview, ["WALLET_HIGH_RISK"], "test", Start.AddMinutes(3)), Start.AddMinutes(3));
        await store.SaveAsync(payment, [CryptoPaymentPostings.DepositReceived(payment, "sandbox-custody", Start.AddMinutes(3))], None);

        // Each action is saved on its own, so the store has to know how much of the history it already holds.
        payment.Review(ReviewActionKind.Reject, "officer-1", "Wallet linked to a scam.", null, Start.AddMinutes(10));
        await store.SaveAsync(payment, [], None);
        payment.Review(ReviewActionKind.FreezeAndReport, "officer-1", "Reported to the FIU.", "STR-2026-042", Start.AddMinutes(20));
        await store.SaveAsync(payment, [], None);
        payment.Review(ReviewActionKind.ReleaseForRefund, "officer-2", "Release instructed in writing.", null, Start.AddMinutes(30));
        await store.SaveAsync(payment, [], None);

        await using var second = fixture.BuildServices(time);
        var reloaded = (await second.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None))!;

        Assert.Equal(CryptoPaymentStatus.RefundPending, reloaded.Status);
        Assert.Equal(payment.ReviewActions, reloaded.ReviewActions);
        Assert.Equal(
            [(1, ReviewActionKind.Reject, "officer-1", (string?)null), (2, ReviewActionKind.FreezeAndReport, "officer-1", "STR-2026-042"), (3, ReviewActionKind.ReleaseForRefund, "officer-2", null)],
            reloaded.ReviewActions.Select(action => (action.Sequence, action.Kind, action.Reviewer, action.ReportReference)));
        Assert.Equal("STR-2026-042", reloaded.ReportReference);
        Assert.Equal(payment.ComplianceHistory, reloaded.ComplianceHistory, new DecisionComparer());
        Assert.Equal(["WALLET_HIGH_RISK"], reloaded.ComplianceHistory[1].Reasons);        // after the screening before the address was given
        Assert.Equal(payment.Events, reloaded.Events);
        Assert.Equal(3, reloaded.Version - 1);
    }

    [Fact]
    public async Task TheReviewService_ListsHeldPaymentsFromTheRealRows_AndEachDecisionIsActedOnAndKept()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(first);
        var toApprove = await HeldAsync(first, merchant);
        time.Advance(TimeSpan.FromHours(2));
        var toRefund = await HeldAsync(first, merchant);

        // Another gateway instance, with its own memory, is the one the reviewer talks to.
        await using var second = fixture.BuildServices(time);
        var reviews = second.GetRequiredService<CryptoPaymentReviewService>();
        var queue = (await reviews.GetQueueAsync(None)).Where(item => item.Payment.ClientId == merchant).ToList();
        Assert.Equal([toApprove, toRefund], queue.Select(item => item.Payment.PaymentId));
        Assert.Equal([2d, 0d], queue.Select(item => item.Waiting.TotalHours));
        Assert.Equal([Start, Start.AddHours(2)], queue.Select(item => item.HeldSince));

        var approved = await reviews.ReviewAsync(toApprove, ReviewActionKind.Approve, "officer-1", "Checked.", null, None);
        await reviews.ReviewAsync(toRefund, ReviewActionKind.Reject, "officer-1", "Wallet linked to a scam.", null, None);
        await reviews.ReviewAsync(toRefund, ReviewActionKind.FreezeAndReport, "officer-1", "Reported to the FIU.", "STR-2026-009", None);
        var frozen = (await reviews.GetFrozenAsync(None)).Where(item => item.Payment.ClientId == merchant).ToList();
        var refunded = await reviews.ReviewAsync(toRefund, ReviewActionKind.ReleaseForRefund, "officer-2", "Release instructed in writing.", null, None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, approved.Status);            // the merchant is paid in the same call
        Assert.Equal(toRefund, Assert.Single(frozen).Payment.PaymentId);
        Assert.Equal(CryptoPaymentStatus.Refunded, refunded.Status);                  // and the refund goes out in the same call
        Assert.DoesNotContain(await reviews.GetQueueAsync(None), item => item.Payment.ClientId == merchant);
        Assert.DoesNotContain(await reviews.GetFrozenAsync(None), item => item.Payment.ClientId == merchant);

        // The first instance reads what the second one decided and saved.
        var store = first.GetRequiredService<ICryptoPaymentStore>();
        var paid = (await store.FindAsync(toApprove, None))!;
        var sentBack = (await store.FindAsync(toRefund, None))!;
        Assert.Equal(CryptoPaymentStatus.SettlementSent, paid.Status);
        var action = Assert.Single(paid.ReviewActions);
        Assert.Equal((1, ReviewActionKind.Approve, "officer-1", "Checked."), (action.Sequence, action.Kind, action.Reviewer, action.Reason));
        Assert.Equal(("reviewer:officer-1", ComplianceOutcome.Approved), (paid.Compliance!.Screener, paid.Compliance.Outcome));
        Assert.Equal(CryptoPaymentStatus.Refunded, sentBack.Status);
        Assert.Equal(
            [(1, ReviewActionKind.Reject, "officer-1", (string?)null), (2, ReviewActionKind.FreezeAndReport, "officer-1", "STR-2026-009"), (3, ReviewActionKind.ReleaseForRefund, "officer-2", null)],
            sentBack.ReviewActions.Select(entry => (entry.Sequence, entry.Kind, entry.Reviewer, entry.ReportReference)));
        Assert.Equal("STR-2026-009", sentBack.ReportReference);
        var entries = await first.GetRequiredService<ILedgerStore>().ListAsync(toRefund, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_REFUNDED"], entries.Select(entry => entry.Kind));
    }

    [Fact]
    public async Task TheCustodyPartnersReport_MatchesTheRealBooks_AndFlagsATransferNoPaymentAccepted()
    {
        // A day of its own, so the other tests' entries (kept in the same database) are not in the books being compared.
        var time = new ManualTimeProvider(new DateTimeOffset(2031, 3, 15, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var chain = services.GetRequiredService<SandboxChain>();
        var usdc = Usdc(services);
        var created = await service.CreateAsync(merchant, Command(), None);
        var deposit = chain.Send(Payer, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);
        await service.ProcessAsync(created.PaymentId, None);                                    // booked: the deposit, and the merchant paid
        var stray = chain.Send(Payer, created.DepositAddress!, new Money(5m, usdc));            // a second transfer nobody accepted
        time.Advance(TimeSpan.FromDays(1));

        var runs = await services.GetRequiredService<ReconciliationService>().RunAsync(new DateOnly(2031, 3, 15), None);

        var run = Assert.Single(runs, entry => entry.Provider == SandboxCustodyProvider.ProviderName);
        Assert.Equal((3, 2, 2), (run.ReportLines, run.LedgerEntries, run.Matched));
        var difference = Assert.Single(run.Discrepancies);
        Assert.Equal(
            (DiscrepancyType.MissingInLedger, EntryKinds.CryptoReceived, stray.Hash, (Guid?)created.PaymentId),
            (difference.Type, difference.Kind, difference.Reference, difference.OrderId));
        Assert.NotEqual(deposit.Hash, difference.Reference);
        var stored = Assert.Single(await services.GetRequiredService<IReconciliationStore>().ListAsync(new DateOnly(2031, 3, 15), 10, None), entry => entry.Provider == SandboxCustodyProvider.ProviderName);
        Assert.Equal(run.RunId, stored.RunId);
    }

    [Fact]
    public async Task TwoInstances_RacingOnOnePayment_SettleOnlyOnce()
    {
        var time = new ManualTimeProvider(Start);
        await using var instanceA = fixture.BuildServices(time);
        await using var instanceB = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(instanceA);
        var payment = await ReadyToSettleAsync(instanceA, merchant);
        time.Advance(TimeSpan.FromMinutes(5));                                   // the instances look at it after it was approved, as they always do

        await Task.WhenAll(
            instanceA.GetRequiredService<CryptoPaymentService>().ProcessAsync(payment.PaymentId, None),
            instanceB.GetRequiredService<CryptoPaymentService>().ProcessAsync(payment.PaymentId, None));

        // Each instance has its own simulated custody partner, so only the cross-instance lock prevents a double send.
        var usdc = payment.Quote.PayAmount.Asset;
        var sends = instanceA.GetRequiredService<SandboxChain>().TransfersTo(payment.MerchantAddress, usdc).Count
            + instanceB.GetRequiredService<SandboxChain>().TransfersTo(payment.MerchantAddress, usdc).Count;
        Assert.Equal(1, sends);
        var stored = await instanceA.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.SettlementSent, stored!.Status);
        var entries = await instanceA.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], entries.Select(entry => entry.Kind));
    }

    [Fact]
    public async Task ASecondSaveOfAStaleCopy_IsRefused_AndNothingOfItIsKept()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None);
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var one = (await store.FindAsync(payment.PaymentId, None))!;
        var other = (await store.FindAsync(payment.PaymentId, None))!;
        one.ExpireIfOverdue(one.PayBy.AddMinutes(1));
        other.ExpireIfOverdue(other.PayBy.AddMinutes(2));

        await store.SaveAsync(one, [], None);
        var refusal = await Assert.ThrowsAsync<OrderConcurrencyException>(() => store.SaveAsync(other, [], None));

        Assert.Contains("version", refusal.Message, StringComparison.Ordinal);
        var stored = (await store.FindAsync(payment.PaymentId, None))!;
        Assert.Equal(one.UpdatedAt, stored.UpdatedAt);
        Assert.Equal(2, stored.Events.Count);
        Assert.Equal(1, stored.Version);
    }

    [Fact]
    public async Task EachSavedChange_QueuesItsMerchantNotifications_InTheSameTransaction()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var outbox = services.GetRequiredService<IOutbox>();
        var created = await service.CreateAsync(merchant, Command(), None);
        Assert.Equal([1], (await outbox.ListForAggregateAsync(created.PaymentId, None)).Select(message => message.Sequence));

        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var payment = (await store.FindAsync(created.PaymentId, None))!;
        payment.RecordDeposit(new CryptoDeposit("0xnotified", Payer, payment.Quote.PayAmount, Start.AddMinutes(1), 0, null), Start.AddMinutes(1));
        await store.SaveAsync(payment, [], None);
        await store.SaveAsync(payment, [], None);                                // nothing new, so nothing more is queued
        payment.RecordConfirmations("0xnotified", Required, Required, Start.AddMinutes(2));
        await store.SaveAsync(payment, [], None);

        var queued = await outbox.ListForAggregateAsync(created.PaymentId, None);

        Assert.Equal([1, 2, 3], queued.Select(message => message.Sequence));
        Assert.All(queued, message => Assert.Null(message.DeliveredAt));

        // A change the database refuses leaves no notification behind.
        var stray = new JournalEntryBuilder()
            .Debit(LedgerAccount.HotWallet("sandbox-custody", payment.Quote.PayAmount.Asset.Id), new Money(5m, payment.Quote.PayAmount.Asset))
            .Credit(LedgerAccount.FundsHeldForCustomers(payment.Quote.PayAmount.Asset.Id), new Money(5m, payment.Quote.PayAmount.Asset))
            .Build("CRYPTO_RECEIVED", Guid.NewGuid(), Start);
        payment.ApplyCompliance(new ComplianceDecision(payment.PaymentId, ComplianceOutcome.Approved, [], "test", Start.AddMinutes(3)), Start.AddMinutes(3));
        await Assert.ThrowsAsync<PostgresException>(() => store.SaveAsync(payment, [stray], None));
        Assert.Equal(3, (await outbox.ListForAggregateAsync(created.PaymentId, None)).Count);
    }

    [Fact]
    public async Task ATransaction_CanPayOnePaymentOnly()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var one = await service.CreateAsync(merchant, Command(), None);
        var two = await service.CreateAsync(merchant, Command(), None);
        var deposit = new CryptoDeposit("0xthesametransaction", Payer, one.Quote.PayAmount, Start.AddMinutes(1), 0, null);
        one.RecordDeposit(deposit, Start.AddMinutes(1));
        two.RecordDeposit(deposit, Start.AddMinutes(1));

        await store.SaveAsync(one, [], None);
        var refusal = await Assert.ThrowsAsync<PostgresException>(() => store.SaveAsync(two, [], None));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, refusal.SqlState);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, (await store.FindAsync(two.PaymentId, None))!.Status);
    }

    [Fact]
    public async Task AJournalEntryForNeitherAnOrderNorAPayment_IsRefusedAtCommit_AndTheSaveIsUndone()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None);
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var usdc = payment.Quote.PayAmount.Asset;
        var stray = new JournalEntryBuilder()
            .Debit(LedgerAccount.HotWallet("sandbox-custody", usdc.Id), new Money(5m, usdc))
            .Credit(LedgerAccount.FundsHeldForCustomers(usdc.Id), new Money(5m, usdc))
            .Build("CRYPTO_RECEIVED", Guid.NewGuid(), Start);
        payment.ExpireIfOverdue(payment.PayBy.AddMinutes(1));

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => store.SaveAsync(payment, [stray], None));

        Assert.Equal("LG004", refusal.SqlState);
        var stored = (await store.FindAsync(payment.PaymentId, None))!;
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, stored.Status);            // the state change was undone with the entry
        Assert.Single(stored.Events);
    }

    [Fact]
    public async Task APaymentsEntries_AreFoundByItsId_AndBalanceInTheDatabase()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await ReadyToSettleAsync(services, merchant);

        var entries = await services.GetRequiredService<ILedgerStore>().ListAsync(payment.PaymentId, None);

        var entry = Assert.Single(entries);
        Assert.Equal("CRYPTO_RECEIVED", entry.Kind);
        Assert.Equal(["Debit assets:hot_wallet:sandbox-custody 118.000000", "Credit liabilities:funds_held_for_customers 118.000000"],
            entry.Lines.Select(line => $"{line.Side} {line.Account.Code} {line.Amount.ToFixedString()}"));
    }

    [Fact]
    public async Task ThePaymentsTheSweepLooksAt_AreListedFromTheRealRows()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var store = services.GetRequiredService<ICryptoPaymentStore>();

        // One payment in every state the sweep is for, and in every state it leaves to a person or to history.
        var waiting = await service.CreateAsync(merchant, Command(), None);
        var confirming = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Confirming);
        var received = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Received);
        var ready = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.ReadyToSettle);
        var settling = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.SettlementSent);
        var refundDue = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.RefundPending);
        var expired = await service.CreateAsync(merchant, Command(), None);
        expired.ExpireIfOverdue(expired.PayBy.AddSeconds(1));
        await store.SaveAsync(expired, [], None);
        var inReview = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.ComplianceReview);
        var rejected = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.ComplianceRejected);
        var frozen = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Frozen);
        var completed = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Completed);
        var refunded = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Refunded);
        var failed = await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Failed);

        // An expired payment is watched until the cut-off: one whose deadline is exactly at it still counts, one a microsecond earlier does not.
        var atTheDeadline = await store.ListActionableAsync(expired.PayBy, None);
        var aMomentLater = await store.ListActionableAsync(expired.PayBy.AddTicks(10), None);

        Guid[] actionable = [waiting.PaymentId, confirming.PaymentId, received.PaymentId, ready.PaymentId, settling.PaymentId, refundDue.PaymentId];
        Guid[] leftAlone = [inReview.PaymentId, rejected.PaymentId, frozen.PaymentId, completed.PaymentId, refunded.PaymentId, failed.PaymentId];
        Assert.All(actionable, id => Assert.Contains(id, atTheDeadline));
        Assert.All(actionable, id => Assert.Contains(id, aMomentLater));             // payments waiting on the gateway or the network never age out
        Assert.All(leftAlone, id => Assert.DoesNotContain(id, atTheDeadline));
        Assert.Contains(expired.PaymentId, atTheDeadline);
        Assert.DoesNotContain(expired.PaymentId, aMomentLater);

        var byStatus = await store.FindByStatusAsync([CryptoPaymentStatus.Expired, CryptoPaymentStatus.Frozen], None);
        Assert.Equal(new[] { expired.PaymentId, frozen.PaymentId }.Order(), byStatus.Order());
        Assert.Empty(await store.FindByStatusAsync([], None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.FindByStatusAsync(null!, None));
    }

    [Fact]
    public async Task ACustomersVolume_IsCountedFromTheRealRows_InEachWindow_ForLivePaymentsOnly()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var service = services.GetRequiredService<CryptoPaymentService>();
        var store = services.GetRequiredService<ICryptoPaymentStore>();

        await service.CreateAsync(merchant, Command(), None);                               // 32 days before the others: outside the month
        time.Advance(TimeSpan.FromDays(31));
        var older = await service.CreateAsync(merchant, Command(), None);                   // 30 hours before the others
        time.Advance(TimeSpan.FromHours(30));
        var inDay = await service.CreateAsync(merchant, Command(), None);
        var expired = await service.CreateAsync(merchant, Command(), None);
        expired.ExpireIfOverdue(expired.PayBy.AddSeconds(1));
        await store.SaveAsync(expired, [], None);
        var beingScreened = await service.CreateAsync(merchant, Command(), None);
        await PaymentAtAsync(services, merchant, CryptoPaymentStatus.Refunded);               // paid and given back: not counted
        var otherCustomer = await service.CreateAsync(merchant, Command(SandboxCustomerDirectory.BasicKyc), None);
        var now = time.GetUtcNow();
        var usd = AssetId.Fiat("USD");

        var volume = await store.GetCustomerVolumeAsync(merchant, SandboxCustomerDirectory.Verified, usd, now.AddHours(-24), now.AddDays(-30), beingScreened.PaymentId, None);

        Assert.Equal(new CustomerVolume(118m, 236m), volume);                               // inDay in both windows; older in the month; not the expired one
        Assert.Equal(new CustomerVolume(0m, 118m), await store.GetCustomerVolumeAsync(
            merchant, SandboxCustomerDirectory.Verified, usd, inDay.CreatedAt.AddTicks(10), older.CreatedAt.AddTicks(10), beingScreened.PaymentId, None));
        Assert.Equal(new CustomerVolume(118m, 236m), await store.GetCustomerVolumeAsync(
            merchant, SandboxCustomerDirectory.Verified, usd, inDay.CreatedAt, older.CreatedAt, beingScreened.PaymentId, None));
        Assert.Equal(new CustomerVolume(118m, 118m), await store.GetCustomerVolumeAsync(
            merchant, SandboxCustomerDirectory.BasicKyc, usd, now.AddHours(-24), now.AddDays(-30), Guid.NewGuid(), None));
        Assert.Equal(CustomerVolume.None, await store.GetCustomerVolumeAsync(
            merchant, SandboxCustomerDirectory.Verified, AssetId.Fiat("INR"), now.AddHours(-24), now.AddDays(-30), Guid.NewGuid(), None));
        Assert.Equal(CustomerVolume.None, await store.GetCustomerVolumeAsync(
            "merchant-nobody", SandboxCustomerDirectory.Verified, usd, now.AddHours(-24), now.AddDays(-30), Guid.NewGuid(), None));
        Assert.NotEqual(otherCustomer.PaymentId, beingScreened.PaymentId);
    }

    [Fact]
    public async Task APaymentWhoseRowDisagreesWithItsHistory_IsRefusedRatherThanTrusted()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payment = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None);
        await using (var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var command = new NpgsqlCommand("UPDATE gateway.crypto_payment SET status = 'COMPLETED' WHERE payment_id = @id", connection))
        {
            command.Parameters.AddWithValue("id", payment.PaymentId);
            await command.ExecuteNonQueryAsync();
        }

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<ICryptoPaymentStore>().FindAsync(payment.PaymentId, None));

        Assert.Contains("COMPLETED", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("AwaitingDeposit", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingPayment_IsNotFound_AndSavingOneThatWasNeverAddedIsAnError()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var stored = await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None);
        var neverAdded = CryptoPaymentOrder.Create(Guid.NewGuid(), merchant, "cust_verified", stored.Quote, stored.MerchantAddress, stored.CreatedAt);

        Assert.Null(await store.FindAsync(Guid.NewGuid(), None));
        Assert.NotNull(await store.FindAsync(stored.PaymentId, None));
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(neverAdded, [], None));
        Assert.Contains("never added", refusal.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.AddAsync(null!, None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SaveAsync(null!, [], None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SaveAsync(stored, null!, None));
    }

    // ---- helpers ----

    private static Asset Usdc(ServiceProvider services) => services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.UsdcEthereum);

    private static CreateCryptoPaymentCommand Command(string customer = SandboxCustomerDirectory.Verified) =>
        new("INR", 10_000m, "USDC@ethereum", customer);

    /// <summary>A payment from a risky wallet, deposited, confirmed and moved on as far as it goes: held for a person.</summary>
    private static async Task<Guid> HeldAsync(ServiceProvider services, string merchant)
    {
        var service = services.GetRequiredService<CryptoPaymentService>();
        var chain = services.GetRequiredService<SandboxChain>();
        var created = await service.CreateAsync(merchant, Command(), None);
        chain.Send(SandboxWalletScreening.HighRiskAddress, created.DepositAddress!, created.Quote.PayAmount);
        chain.Mine(Required);
        var held = await service.ProcessAsync(created.PaymentId, None);
        Assert.Equal(CryptoPaymentStatus.ComplianceReview, held.Status);
        return created.PaymentId;
    }

    private static string DbName<T>(T value)
        where T : struct, Enum =>
        Regex.Replace(value.ToString(), "(?<!^)([A-Z])", "_$1").ToUpperInvariant();

    private static StablecoinTerms CryptoTerms(CryptoPaymentOrder payment) => Assert.IsType<StablecoinTerms>(payment.Quote.Settlement);

    private static (string Fee, string Gst, string Network, string Merchant) Terms(CryptoPaymentQuote quote)
    {
        var terms = Assert.IsType<StablecoinTerms>(quote.Settlement);
        return (terms.ServiceFee.ToFixedString(), terms.Gst.ToFixedString(), terms.NetworkFee.ToFixedString(), terms.Amount.ToFixedString());
    }

    /// <summary>
    /// A payment whose exact deposit is confirmed and approved, saved with its deposit entry: ready for the merchant to be
    /// paid, with the sweep not yet run.
    /// </summary>
    private static async Task<CryptoPaymentOrder> ReadyToSettleAsync(ServiceProvider services, string merchant)
    {
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var payment = (await store.FindAsync(
            (await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None)).PaymentId, None))!;
        var now = Start.AddMinutes(5);
        payment.RecordDeposit(new CryptoDeposit($"0xdeposit{payment.PaymentId:N}", Payer, payment.Quote.PayAmount, Start.AddMinutes(1), Required, null), now);
        payment.RecordConfirmations($"0xdeposit{payment.PaymentId:N}", Required, Required, now);
        payment.ApplyCompliance(new ComplianceDecision(payment.PaymentId, ComplianceOutcome.Approved, [], "test", now), now);
        await store.SaveAsync(payment, [CryptoPaymentPostings.DepositReceived(payment, "sandbox-custody", now)], None);
        Assert.Equal(CryptoPaymentStatus.ReadyToSettle, payment.Status);
        return payment;
    }

    /// <summary>
    /// A payment of the merchant's, brought to <paramref name="status"/> through the domain's own moves and saved after each, with the
    /// deposit entry once the deposit is confirmed.
    /// </summary>
    private static async Task<CryptoPaymentOrder> PaymentAtAsync(ServiceProvider services, string merchant, CryptoPaymentStatus status)
    {
        var store = services.GetRequiredService<ICryptoPaymentStore>();
        var payment = (await store.FindAsync(
            (await services.GetRequiredService<CryptoPaymentService>().CreateAsync(merchant, Command(), None)).PaymentId, None))!;
        var now = Start.AddMinutes(5);
        var hash = $"0xdeposit{payment.PaymentId:N}";
        var asked = payment.Quote.PayAmount;
        var wrong = status is CryptoPaymentStatus.RefundPending or CryptoPaymentStatus.Refunded;
        var deposited = wrong ? asked.Subtract(new Money(0.000001m, asked.Asset)) : asked;

        async Task SaveAsync(bool depositBooked = false) =>
            await store.SaveAsync(payment, depositBooked ? [CryptoPaymentPostings.DepositReceived(payment, "sandbox-custody", now)] : [], None);

        if (status == CryptoPaymentStatus.Confirming)
        {
            payment.RecordDeposit(new CryptoDeposit(hash, Payer, deposited, Start.AddMinutes(1), 0, null), now);
            await SaveAsync();
            return payment;
        }

        payment.RecordDeposit(new CryptoDeposit(hash, Payer, deposited, Start.AddMinutes(1), Required, null), now);
        payment.RecordConfirmations(hash, Required, Required, now);
        if (wrong)
        {
            await SaveAsync(depositBooked: true);
            if (status == CryptoPaymentStatus.Refunded)
            {
                payment.RecordRefund(
                    new CryptoRefund("sandbox-custody", $"0xrefund{payment.PaymentId:N}", payment.PaymentId, deposited.Subtract(new Money(1.5m, asked.Asset)),
                        new Money(1.5m, asked.Asset), Payer, new Money(0.0004m, services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.Ether)), now), now);
                await SaveAsync();
            }

            return payment;
        }

        if (status == CryptoPaymentStatus.Received)
        {
            await SaveAsync(depositBooked: true);
            return payment;
        }

        var outcome = status is CryptoPaymentStatus.ComplianceReview or CryptoPaymentStatus.ComplianceRejected or CryptoPaymentStatus.Frozen
            ? (status == CryptoPaymentStatus.ComplianceReview ? ComplianceOutcome.ManualReview : ComplianceOutcome.Rejected)
            : ComplianceOutcome.Approved;
        payment.ApplyCompliance(new ComplianceDecision(payment.PaymentId, outcome, [], "test", now), now);
        await SaveAsync(depositBooked: true);
        if (status == CryptoPaymentStatus.Frozen)
        {
            payment.Review(ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-1", now);
            await SaveAsync();
        }

        if (status is CryptoPaymentStatus.SettlementSent or CryptoPaymentStatus.Completed)
        {
            var transfer = new CryptoTransfer(
                "sandbox-custody", $"0xsettle{payment.PaymentId:N}", payment.PaymentId, CryptoTerms(payment).Amount, payment.MerchantAddress,
                new Money(0.0004m, services.GetRequiredService<AssetCatalog>().Get(SandboxAssets.Ether)), now);
            payment.ScheduleSettlement(now, now);                                  // the merchant falls due the moment it is approved, as on the standard schedule
            await SaveAsync();
            // What the merchant owes is decided before the settlement is sent (the database refuses a send without it): nothing was owed here.
            payment.RecordSetOff(SettlementSetOff.Calculate(Money.Zero(payment.Quote.Price.Asset), CryptoTerms(payment).Amount, payment.Quote.MarketRate, now), now);
            await SaveAsync();
            payment.RecordSettlementTransfer(transfer, now);
            await SaveAsync();
            if (status == CryptoPaymentStatus.Completed)
            {
                payment.RecordSettlementConfirmations(transfer.TransactionHash, Required, Required, now);
                await SaveAsync();
            }
        }
        else if (status == CryptoPaymentStatus.Failed)
        {
            payment.MarkFailed("SETTLEMENT_REFUSED", now);
            await SaveAsync();
        }

        return payment;
    }

    private sealed class DecisionComparer : IEqualityComparer<ComplianceDecision>
    {
        public bool Equals(ComplianceDecision? x, ComplianceDecision? y) =>
            x is not null && y is not null
            && x.OrderId == y.OrderId && x.Outcome == y.Outcome && x.Screener == y.Screener && x.DecidedAt == y.DecidedAt
            && x.Reasons.SequenceEqual(y.Reasons, StringComparer.Ordinal);

        public int GetHashCode(ComplianceDecision obj) => HashCode.Combine(obj.OrderId, obj.Outcome, obj.DecidedAt);
    }
}
