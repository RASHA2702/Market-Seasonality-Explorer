using System.Globalization;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// Bank credits on the real database: stored once however often the bank reports them, saved with their history and books, changed only over
/// the version they were read at, and held to the money's rules by the database itself: a credit pays only the bank transfer it was sent to,
/// for exactly the amount asked, in time, for an order that can still be paid, and only one credit pays a payment.
/// </summary>
/// <remarks>
/// The database is shared with every other test, so these tests keep to dates no other test uses and leave no credit undecided: whatever a test
/// leaves received or held is sent back when it ends, where a later sweep would otherwise find it.
/// </remarks>
[Collection(SharedPostgres.Name)]
public sealed class PostgresBankCreditStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Processor = "Processor";
    private const string Provider = "gateway-processor";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly AssetCatalog Catalog = SandboxAssets.CreateCatalog();
    private static readonly DateTimeOffset Far = new(2060, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly List<Guid> _credits = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        foreach (var id in _credits)
        {
            var credit = await store.FindAsync(id, None);
            if (credit is null)
            {
                continue;
            }

            if (credit.Status == BankCreditStatus.Received)
            {
                credit.Hold(BankCreditReturnReasons.UnknownReference, null, credit.CreatedAt);
                await store.SaveAsync(credit, [BankCreditPostings.Held(credit, Provider, credit.CreatedAt)], None);
            }

            if (credit.Status == BankCreditStatus.ToReturn)
            {
                credit.MarkReturned($"RET-{Guid.NewGuid():N}", credit.CreatedAt, credit.CreatedAt);
                await store.SaveAsync(credit, [BankCreditPostings.Returned(credit, Provider, credit.CreatedAt)], None);
            }
        }
    }

    [Fact]
    public async Task ACredit_IsStoredWithItsFirstStep_AndReadBackWhole_ByAnotherInstance()
    {
        var time = new ManualTimeProvider(Far.AddDays(1));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var credit = NewCredit(amount: 12_345.67m, receivedAt: time.GetUtcNow(), network: TransferNetwork.Neft, sender: "Priya S xxxx4321");

        var added = await store.AddIfNewAsync(credit, None);

        Assert.True(added.IsNew);
        Assert.Equal((1, 1), (credit.Version, added.Credit.Version)); // as stored: the version a later change starts from
        await using var other = fixture.BuildServices(time, Processor);
        var read = other.GetRequiredService<IBankCreditStore>();
        foreach (var stored in new[] { (await read.FindAsync(credit.CreditId, None))!, (await read.FindByBankIdAsync(credit.BankCreditId, None))! })
        {
            Assert.Equal(
                (credit.CreditId, credit.BankCreditId, credit.AccountNumber, TransferNetwork.Neft, "Priya S xxxx4321", credit.ReceivedAt, BankCreditStatus.Received),
                (stored.CreditId, stored.BankCreditId, stored.AccountNumber, stored.Network, stored.SenderLabel, stored.ReceivedAt, stored.Status));
            Assert.Equal(new Money(12_345.67m, Inr()), stored.Amount);
            Assert.Null(stored.AttemptId);
            Assert.Null(stored.OrderId);
            Assert.Null(stored.ClientId);
            Assert.Null(stored.ReturnReason);
            Assert.Null(stored.ReturnReference);
            Assert.Null(stored.ReturnedAt);
            Assert.Equal((credit.CreatedAt, credit.UpdatedAt, 1), (stored.CreatedAt, stored.UpdatedAt, stored.Version));
            Assert.Equal(
                [(1, (BankCreditStatus?)null, BankCreditStatus.Received, credit.CreatedAt, "CREDIT_RECEIVED")],
                stored.Events.Select(step => (step.Sequence, step.From, step.To, step.OccurredAt, step.Reason)));
        }

        Assert.Null(await read.FindAsync(Guid.NewGuid(), None));
        Assert.Null(await read.FindByBankIdAsync($"BANK-{Guid.NewGuid():N}", None));
        Assert.Empty(await services.GetRequiredService<ILedgerStore>().ListAsync(credit.CreditId, None)); // received only: nothing booked
    }

    [Fact]
    public async Task ACreditWithoutASender_IsStoredWithoutOne()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var credit = NewCredit(sender: null);

        await store.AddIfNewAsync(credit, None);

        Assert.Null((await store.FindAsync(credit.CreditId, None))!.SenderLabel);
    }

    [Fact]
    public async Task ACreditTheBankReportsAgain_IsStoredOnce_AndTheEarlierOneComesBackAsItNowStands_WithNothingBookedTwice()
    {
        var time = new ManualTimeProvider(Far.AddDays(2));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var first = NewCredit(amount: 10_000m, receivedAt: time.GetUtcNow());
        await store.AddIfNewAsync(first, None);
        var held = (await store.FindAsync(first.CreditId, None))!;
        held.Hold(BankCreditReturnReasons.UnknownReference, null, time.GetUtcNow().AddMinutes(1));
        await store.SaveAsync(held, [BankCreditPostings.Held(held, Provider, time.GetUtcNow().AddMinutes(1))], None);

        var again = BankCredit.Receive(Guid.NewGuid(), first.BankCreditId, first.AccountNumber, new Money(99m, Inr()), TransferNetwork.Rtgs, null, time.GetUtcNow(), time.GetUtcNow());
        var added = await store.AddIfNewAsync(again, None);

        Assert.False(added.IsNew);
        Assert.Equal((first.CreditId, BankCreditStatus.ToReturn, 2, 10_000m), (added.Credit.CreditId, added.Credit.Status, added.Credit.Version, added.Credit.Amount.Amount));
        Assert.Null(await store.FindAsync(again.CreditId, None));
        Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(first.CreditId, None));
    }

    [Fact]
    public async Task TheSameCreditReportedByManyAtOnce_IsStoredOnce()
    {
        var time = new ManualTimeProvider(Far.AddDays(3));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var bankId = $"BANK-{Guid.NewGuid():N}";
        var account = NewAccount();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.AddIfNewAsync(
            BankCredit.Receive(Guid.NewGuid(), bankId, account, new Money(5_000m, Inr()), TransferNetwork.Imps, null, time.GetUtcNow(), time.GetUtcNow()), None)));

        var winner = Assert.Single(results, added => added.IsNew).Credit;
        _credits.Add(winner.CreditId);
        Assert.Single(results.Select(added => added.Credit.CreditId).Distinct());
        Assert.Equal(winner.CreditId, (await store.FindByBankIdAsync(bankId, None))!.CreditId);
    }

    [Fact]
    public async Task TheBanksIdentifier_IsToTheLetter_SoOneInOtherCaseIsAnotherCredit()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var identifier = $"Case{Guid.NewGuid():N}";
        var upper = NewCredit(bankId: identifier.ToUpperInvariant());
        var lower = NewCredit(bankId: identifier.ToLowerInvariant());

        Assert.True((await store.AddIfNewAsync(upper, None)).IsNew);
        Assert.True((await store.AddIfNewAsync(lower, None)).IsNew);

        Assert.Equal(upper.CreditId, (await store.FindByBankIdAsync(identifier.ToUpperInvariant(), None))!.CreditId);
        Assert.Equal(lower.CreditId, (await store.FindByBankIdAsync(identifier.ToLowerInvariant(), None))!.CreditId);
        Assert.Null(await store.FindByBankIdAsync(identifier, None)); // another mix of the same letters is neither
    }

    [Fact]
    public async Task TheGatewaysIdentifier_IsNeverUsedForTwoCredits()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var credit = NewCredit();
        await store.AddIfNewAsync(credit, None);
        var reused = BankCredit.Receive(credit.CreditId, $"BANK-{Guid.NewGuid():N}", NewAccount(), new Money(1m, Inr()), TransferNetwork.Imps, null, Far, Far);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddIfNewAsync(reused, None));

        Assert.Null(await store.FindByBankIdAsync(reused.BankCreditId, None));
    }

    [Fact]
    public async Task AChange_IsSavedWithItsStepsAndItsBooks_AndReadBack()
    {
        var time = new ManualTimeProvider(Far.AddDays(4));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var ledger = services.GetRequiredService<ILedgerStore>();
        var (_, payment) = await WaitingTransferAsync(services, time);
        var credit = NewCredit(account: payment.RailReference!, amount: 9_000m, receivedAt: time.GetUtcNow().AddMinutes(2));
        await store.AddIfNewAsync(credit, None);
        var loaded = (await store.FindAsync(credit.CreditId, None))!;
        var heldAt = time.GetUtcNow().AddMinutes(3);
        loaded.Hold(BankCreditReturnReasons.WrongAmount, payment, heldAt);

        await store.SaveAsync(loaded, [BankCreditPostings.Held(loaded, Provider, heldAt)], None);

        Assert.Equal(2, loaded.Version);
        var stored = (await store.FindAsync(credit.CreditId, None))!;
        Assert.Equal((BankCreditStatus.ToReturn, "WRONG_AMOUNT", payment.AttemptId, payment.OrderId, payment.ClientId, 2), (stored.Status, stored.ReturnReason, stored.AttemptId, stored.OrderId, stored.ClientId, stored.Version));
        Assert.Equal(heldAt, stored.UpdatedAt);
        Assert.Equal(
            [(1, (BankCreditStatus?)null, BankCreditStatus.Received, "CREDIT_RECEIVED"), (2, BankCreditStatus.Received, BankCreditStatus.ToReturn, "WRONG_AMOUNT")],
            stored.Events.Select(step => (step.Sequence, step.From, step.To, step.Reason)));
        var held = Assert.Single(await ledger.ListAsync(credit.CreditId, None));
        Assert.Equal((EntryKinds.BankCreditHeld, credit.CreditId), (held.Kind, held.OrderId));
        Assert.Equal(
            [
                (EntrySide.Debit, $"assets:psp_clearing:{Provider}", 9_000m),
                (EntrySide.Credit, "liabilities:unmatched_bank_credits", 9_000m),
            ],
            held.Lines.Select(line => (line.Side, line.Account.Code, line.Amount.Amount)));
        Assert.Equal((Provider, credit.BankCreditId, 9_000m, credit.ReceivedAt), (held.External!.Provider, held.External.Id, held.External.Amount.Amount, held.External.OccurredAt));

        var returnedAt = time.GetUtcNow().AddHours(3);
        loaded.MarkReturned($"RET-{Guid.NewGuid():N}", returnedAt, returnedAt.AddMinutes(1));
        await store.SaveAsync(loaded, [BankCreditPostings.Returned(loaded, Provider, returnedAt.AddMinutes(1))], None);

        var done = (await store.FindAsync(credit.CreditId, None))!;
        Assert.Equal((BankCreditStatus.Returned, loaded.ReturnReference, (DateTimeOffset?)returnedAt, 3), (done.Status, done.ReturnReference, done.ReturnedAt, done.Version));
        Assert.Equal([EntryKinds.BankCreditHeld, EntryKinds.BankCreditReturned], (await ledger.ListAsync(credit.CreditId, None)).Select(entry => entry.Kind).Order());
    }

    [Fact]
    public async Task AChangeMadeOverAVersionThatIsGone_IsRefused_AndBooksNothing()
    {
        var time = new ManualTimeProvider(Far.AddDays(5));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var credit = NewCredit(receivedAt: time.GetUtcNow());
        await store.AddIfNewAsync(credit, None);
        var first = (await store.FindAsync(credit.CreditId, None))!;
        var second = (await store.FindAsync(credit.CreditId, None))!;
        first.Hold(BankCreditReturnReasons.UnknownReference, null, time.GetUtcNow());
        await store.SaveAsync(first, [BankCreditPostings.Held(first, Provider, time.GetUtcNow())], None);

        second.Hold(BankCreditReturnReasons.UnknownReference, null, time.GetUtcNow());
        await Assert.ThrowsAsync<BankCreditConcurrencyException>(
            () => store.SaveAsync(second, [BankCreditPostings.Held(second, Provider, time.GetUtcNow())], None));

        Assert.Equal(1, second.Version); // the copy that lost still carries the version it was made from
        Assert.Equal(2, (await store.FindAsync(credit.CreditId, None))!.Version);
        Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(credit.CreditId, None)); // the refused change booked nothing

        var neverStored = NewCredit(receivedAt: time.GetUtcNow());
        neverStored.Hold(BankCreditReturnReasons.UnknownReference, null, time.GetUtcNow());
        await Assert.ThrowsAsync<BankCreditConcurrencyException>(() => store.SaveAsync(neverStored, [], None)); // a credit that is not in the store cannot be saved
    }

    [Fact]
    public async Task ACreditThatFits_IsMatched_AndTheDatabaseKeepsOneCreditToAPayment()
    {
        var time = new ManualTimeProvider(Far.AddDays(6));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var (_, payment) = await WaitingTransferAsync(services, time);
        var exact = await StoredAsync(services, NewCredit(payment.RailReference!, payment.Amount.Amount, time.GetUtcNow().AddMinutes(1)));
        var twin = await StoredAsync(services, NewCredit(payment.RailReference!, payment.Amount.Amount, time.GetUtcNow().AddMinutes(2)));

        exact.Match(payment, time.GetUtcNow().AddMinutes(3));
        await store.SaveAsync(exact, [], None);
        twin.Match(payment, time.GetUtcNow().AddMinutes(3));

        Assert.Equal("duplicate", await TrySaveAsync(store, twin)); // a second credit cannot pay the same payment
        Assert.Equal(BankCreditStatus.Received, (await store.FindAsync(twin.CreditId, None))!.Status);
        var matched = (await store.FindAsync(exact.CreditId, None))!;
        Assert.Equal((BankCreditStatus.Matched, payment.AttemptId, payment.OrderId, payment.ClientId), (matched.Status, matched.AttemptId, matched.OrderId, matched.ClientId));
        Assert.Equal(exact.CreditId, (await store.FindMatchedForAttemptAsync(payment.AttemptId, None))!.CreditId);

        // The twin may still be held, against the same payment, to be sent back.
        var again = (await store.FindAsync(twin.CreditId, None))!;
        again.Hold(BankCreditReturnReasons.AlreadyPaid, payment, time.GetUtcNow().AddMinutes(3));
        Assert.Equal("saved", await TrySaveAsync(store, again, [BankCreditPostings.Held(again, Provider, time.GetUtcNow().AddMinutes(3))]));

        await TakeAsync(services, payment, exact, time.GetUtcNow().AddMinutes(4));
    }

    [Fact]
    public async Task TheDatabaseRefusesACreditThatDoesNotFitThePaymentItIsMatchedTo()
    {
        var time = new ManualTimeProvider(Far.AddDays(7));
        await using var services = fixture.BuildServices(time, Processor);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var (order, payment) = await WaitingTransferAsync(services, time);
        var now = time.GetUtcNow();

        // Another amount, above or below.
        Assert.Equal("BC003", await TryMatchAsync(services, payment, NewCredit(payment.RailReference!, payment.Amount.Amount - 0.01m, now.AddMinutes(1))));
        Assert.Equal("BC003", await TryMatchAsync(services, payment, NewCredit(payment.RailReference!, payment.Amount.Amount + 0.01m, now.AddMinutes(1))));

        // Money that came as the payment timed out, or after.
        Assert.Equal("BC003", await TryMatchAsync(services, payment, NewCredit(payment.RailReference!, payment.Amount.Amount, payment.ExpiresAt)));
        Assert.Equal("BC003", await TryMatchAsync(services, payment, NewCredit(payment.RailReference!, payment.Amount.Amount, payment.ExpiresAt.AddMinutes(1))));

        // Money that came at or after the order's own deadline, for a payment whose window outlasts it.
        var (longOrder, longPayment) = await WaitingTransferAsync(services, time, window: TimeSpan.FromHours(3));
        Assert.True(longOrder.PaymentDeadline < longPayment.ExpiresAt);
        Assert.Equal("BC003", await TryMatchAsync(services, longPayment, NewCredit(longPayment.RailReference!, longPayment.Amount.Amount, longOrder.PaymentDeadline)));
        Assert.Equal("saved", await TryMatchAsync(services, longPayment, NewCredit(longPayment.RailReference!, longPayment.Amount.Amount, longOrder.PaymentDeadline.AddTicks(-10)), complete: true));

        // A payment that is no longer waiting.
        var (_, expired) = await WaitingTransferAsync(services, time);
        expired.Expire(DeclineCodes.TimedOut, expired.ExpiresAt);
        await attempts.SaveAsync(expired, None);
        Assert.Equal("BC003", await TryMatchAsync(services, expired, NewCredit(expired.RailReference!, expired.Amount.Amount, now.AddMinutes(1))));

        // A payment that is not a bank transfer.
        var upi = PaymentAttempt.Start(Guid.NewGuid(), order.OrderId, order.ClientId, order.Quote.SourceAmount, new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"), now, TimeSpan.FromMinutes(10));
        await attempts.AddAsync(upi, None);
        upi.RequireAuthentication(NewAccount(), ChallengeKind.UpiApproval, 1, now);
        await attempts.SaveAsync(upi, None);
        Assert.Equal("BC003", await TryMatchAsync(services, upi, NewCredit(upi.RailReference!, upi.Amount.Amount, now.AddMinutes(1))));

        // An account that is not the one the payment was given.
        Assert.Equal("BC003", await TryMatchAsync(services, payment, NewCredit(NewAccount(), payment.Amount.Amount, now.AddMinutes(1))));

        // The money that fits is accepted, whatever was refused before it: right to the last instant the payment waits.
        Assert.Equal("saved", await TryMatchAsync(services, payment, NewCredit(payment.RailReference!, payment.Amount.Amount, payment.ExpiresAt.AddTicks(-10)), complete: true));
    }

    [Fact]
    public async Task ABankTransfer_IsApprovedOnlyForMoneyMatchedToIt_AndMatchedMoneyHoldsItsPaymentOpen()
    {
        var time = new ManualTimeProvider(Far.AddDays(8));
        await using var services = fixture.BuildServices(time, Processor);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var store = services.GetRequiredService<IBankCreditStore>();
        var now = time.GetUtcNow();
        var (_, unpaid) = await WaitingTransferAsync(services, time);
        var (_, paid) = await WaitingTransferAsync(services, time);

        // No money, no approval.
        unpaid.Authorize(unpaid.RailReference!, now.AddMinutes(1));
        Assert.Equal("BC004", (await Assert.ThrowsAsync<PostgresException>(() => attempts.SaveAsync(unpaid, None))).SqlState);

        // Money matched: the payment may be approved, and cannot time out or fail under it.
        var credit = await StoredAsync(services, NewCredit(paid.RailReference!, paid.Amount.Amount, now.AddMinutes(1)));
        credit.Match(paid, now.AddMinutes(2));
        await store.SaveAsync(credit, [], None);
        var expiring = (await attempts.FindAsync(paid.AttemptId, None))!;
        expiring.Expire(DeclineCodes.TimedOut, expiring.ExpiresAt);
        Assert.Equal("BC005", (await Assert.ThrowsAsync<PostgresException>(() => attempts.SaveAsync(expiring, None))).SqlState);
        var failing = (await attempts.FindAsync(paid.AttemptId, None))!;
        failing.Fail("PROCESSOR_ERROR", now.AddMinutes(3));
        Assert.Equal("BC005", (await Assert.ThrowsAsync<PostgresException>(() => attempts.SaveAsync(failing, None))).SqlState);

        var approved = (await attempts.FindAsync(paid.AttemptId, None))!;
        approved.Authorize(paid.RailReference!, now.AddMinutes(3));
        await attempts.SaveAsync(approved, None);
        approved.Capture($"pay_{Guid.NewGuid():N}", now.AddMinutes(4));
        approved.MarkRecordedOnOrder(now.AddMinutes(4));
        await attempts.SaveAsync(approved, None);

        // Applied once the payment was taken.
        var applied = (await store.FindAsync(credit.CreditId, None))!;
        applied.Apply(now.AddMinutes(5));
        await store.SaveAsync(applied, [], None);
        Assert.Equal(BankCreditStatus.Applied, (await store.FindAsync(credit.CreditId, None))!.Status);
        Assert.Null(await store.FindMatchedForAttemptAsync(paid.AttemptId, None));
    }

    [Fact]
    public async Task APayment_IsHeldWhileMoneyIsBeingMatchedToIt_SoItCannotBeEndedAtTheSameTime()
    {
        var time = new ManualTimeProvider(Far.AddDays(9));
        await using var services = fixture.BuildServices(time, Processor);
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var now = time.GetUtcNow();
        var (_, payment) = await WaitingTransferAsync(services, time);
        var credit = await StoredAsync(services, NewCredit(payment.RailReference!, payment.Amount.Amount, now.AddMinutes(1)));

        // One connection matches the money and has not finished: from the moment the database checks that the money fits, it holds the payment.
        await using var matching = new NpgsqlConnection(fixture.ConnectionString);
        await matching.OpenAsync();
        await using var transaction = await matching.BeginTransactionAsync();
        await using (var match = new NpgsqlCommand(
            """
            UPDATE gateway.bank_credit
               SET status = 'MATCHED', attempt_id = @attempt, order_id = @order, client_id = @client, updated_at = @at, row_version = row_version + 1
             WHERE credit_id = @credit;
            INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
            VALUES (@credit, 2, 'RECEIVED', 'MATCHED', @at, 'MATCHED_TO_PAYMENT');
            """,
            matching,
            transaction))
        {
            match.Parameters.AddWithValue("credit", credit.CreditId);
            match.Parameters.AddWithValue("attempt", payment.AttemptId);
            match.Parameters.AddWithValue("order", payment.OrderId);
            match.Parameters.AddWithValue("client", payment.ClientId);
            match.Parameters.AddWithValue("at", now.AddMinutes(2).UtcDateTime);
            await match.ExecuteNonQueryAsync();
        }

        // Meanwhile the payment is ended from another connection. It has to wait for the first: it cannot see money that is not yet kept, and without
        // waiting it would end a payment whose money is being matched. The change names only what ending a payment changes: the attempt store's own
        // change also names columns that no ending changes, and the database then takes a stronger lock before anything runs, which would hold this
        // one back for another reason and hide whether the payment is held by the matching.
        await using var other = new NpgsqlConnection(fixture.ConnectionString);
        await other.OpenAsync();
        await using var end = new NpgsqlCommand(
            """
            UPDATE gateway.payment_attempt
               SET status = 'EXPIRED', decline_code = @code, updated_at = @at, row_version = row_version + 1
             WHERE attempt_id = @attempt
            """,
            other);
        end.Parameters.AddWithValue("code", DeclineCodes.TimedOut);
        end.Parameters.AddWithValue("at", payment.ExpiresAt.UtcDateTime);
        end.Parameters.AddWithValue("attempt", payment.AttemptId);
        var ending = end.ExecuteNonQueryAsync();
        Assert.NotSame(ending, await Task.WhenAny(ending, Task.Delay(TimeSpan.FromSeconds(2))));

        await transaction.CommitAsync();

        // Once the money is kept, the end is refused.
        Assert.Equal("BC005", (await Assert.ThrowsAsync<PostgresException>(() => ending)).SqlState);
        await TakeAsync(services, payment, (await services.GetRequiredService<IBankCreditStore>().FindAsync(credit.CreditId, None))!, now.AddMinutes(3));
    }

    [Fact]
    public async Task ACreditIsNotAppliedToAPaymentThatWasNotTaken()
    {
        var time = new ManualTimeProvider(Far.AddDays(9));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var (_, payment) = await WaitingTransferAsync(services, time);
        var credit = await StoredAsync(services, NewCredit(payment.RailReference!, payment.Amount.Amount, time.GetUtcNow().AddMinutes(1)));
        credit.Match(payment, time.GetUtcNow().AddMinutes(2));
        await store.SaveAsync(credit, [], None);

        credit.Apply(time.GetUtcNow().AddMinutes(3));

        Assert.Equal("BC003", await TrySaveAsync(store, credit)); // the payment is still waiting: it was not taken
        Assert.Equal(BankCreditStatus.Matched, (await store.FindAsync(credit.CreditId, None))!.Status);

        await TakeAsync(services, payment, credit, time.GetUtcNow().AddMinutes(4));
    }

    [Fact]
    public async Task MoneyThatPaysNothing_NamesAPayment_OnlyIfItIsTheBankTransferItWasSentTo()
    {
        var time = new ManualTimeProvider(Far.AddDays(10));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var (order, payment) = await WaitingTransferAsync(services, time);
        var now = time.GetUtcNow();
        var upi = PaymentAttempt.Start(Guid.NewGuid(), order.OrderId, order.ClientId, order.Quote.SourceAmount, new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"), now, TimeSpan.FromMinutes(10));
        await attempts.AddAsync(upi, None);
        upi.RequireAuthentication(NewAccount(), ChallengeKind.UpiApproval, 1, now);
        await attempts.SaveAsync(upi, None);

        var forUpi = await StoredAsync(services, NewCredit(upi.RailReference!, 1m, now));
        forUpi.Hold(BankCreditReturnReasons.WrongAmount, upi, now);
        Assert.Equal("BC003", await TrySaveAsync(store, forUpi));

        var forTransfer = await StoredAsync(services, NewCredit(payment.RailReference!, 1m, now));
        forTransfer.Hold(BankCreditReturnReasons.WrongAmount, payment, now);
        Assert.Equal("saved", await TrySaveAsync(store, forTransfer, [BankCreditPostings.Held(forTransfer, Provider, now)]));
    }

    [Fact]
    public async Task CreditsInAStatus_AreListedOldestFirst_UpToTheLimit()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        // Earlier than any other test's credit, so these are the oldest the shared database holds.
        var start = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // Their identifiers run the other way to their times, so a list that went by identifier would show it.
        var third = NewCredit(receivedAt: start.AddMinutes(3), creditId: new Guid("00000000-0000-0000-0000-0000000000a1"));
        var first = NewCredit(receivedAt: start.AddMinutes(1), creditId: new Guid("00000000-0000-0000-0000-0000000000a3"));
        var second = NewCredit(receivedAt: start.AddMinutes(2), creditId: new Guid("00000000-0000-0000-0000-0000000000a2"));
        foreach (var credit in new[] { third, first, second })
        {
            await store.AddIfNewAsync(credit, None);
        }

        Assert.Equal([first.CreditId, second.CreditId], Ids(await store.ListByStatusAsync(BankCreditStatus.Received, 2, None)));
        Assert.Equal([first.CreditId], Ids(await store.ListByStatusAsync(BankCreditStatus.Received, 1, None)));
        var everyReceived = await store.ListByStatusAsync(BankCreditStatus.Received, 10_000, None);
        Assert.All(everyReceived, credit => Assert.Equal(BankCreditStatus.Received, credit.Status));
        Assert.Equal([first.CreditId, second.CreditId, third.CreditId], Ids(everyReceived).Where(id => id == first.CreditId || id == second.CreditId || id == third.CreditId).ToList());
        Assert.DoesNotContain(first.CreditId, Ids(await store.ListByStatusAsync(BankCreditStatus.ToReturn, 10_000, None)));
    }

    [Fact]
    public async Task UnfinishedCredits_AreListedWhateverStepTheyAreAt_TheOneThatArrivedFirstFirst_UpToTheLimit_AndNeverFinishedOnes()
    {
        // Earlier than every other test's credit, so these are the oldest the shared database holds.
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(start);
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var (_, payment) = await WaitingTransferAsync(services, time);
        var (_, appliedPayment) = await WaitingTransferAsync(services, time);

        var received = await StoredAsync(services, NewCredit(receivedAt: start.AddMinutes(3)));
        var toReturn = await StoredAsync(services, NewCredit(receivedAt: start.AddMinutes(2)));
        toReturn.Hold(BankCreditReturnReasons.UnknownReference, null, start.AddMinutes(4));
        await store.SaveAsync(toReturn, [BankCreditPostings.Held(toReturn, Provider, start.AddMinutes(4))], None);
        var matched = NewCredit(payment.RailReference!, payment.Amount.Amount, start.AddMinutes(1));
        Assert.Equal("saved", await TryMatchAsync(services, payment, matched));
        var applied = NewCredit(appliedPayment.RailReference!, appliedPayment.Amount.Amount, start.AddMinutes(1));
        Assert.Equal("saved", await TryMatchAsync(services, appliedPayment, applied, complete: true));
        var returned = await StoredAsync(services, NewCredit(receivedAt: start));
        returned.Hold(BankCreditReturnReasons.UnknownReference, null, start.AddMinutes(4));
        await store.SaveAsync(returned, [BankCreditPostings.Held(returned, Provider, start.AddMinutes(4))], None);
        returned.MarkReturned($"RET-{Guid.NewGuid():N}", start.AddMinutes(5), start.AddMinutes(5));
        await store.SaveAsync(returned, [BankCreditPostings.Returned(returned, Provider, start.AddMinutes(5))], None);

        Assert.Equal([matched.CreditId, toReturn.CreditId, received.CreditId], Ids(await store.ListUnfinishedAsync(3, None)));
        Assert.Equal([matched.CreditId, toReturn.CreditId], Ids(await store.ListUnfinishedAsync(2, None)));
        var everything = Ids(await store.ListUnfinishedAsync(10_000, None));
        Assert.DoesNotContain(applied.CreditId, everything);
        Assert.DoesNotContain(returned.CreditId, everything);

        // What was matched takes its payment, so that nothing is left waiting for a later sweep.
        await TakeAsync(services, payment, (await store.FindAsync(matched.CreditId, None))!, start.AddMinutes(6));
    }

    [Fact]
    public async Task MoneySentBack_IsListedTheOneSentBackLastFirst_UpToTheLimit()
    {
        // Later than every other test's money, so these are the latest sent back that the shared database holds.
        var later = Far.AddYears(30);
        var time = new ManualTimeProvider(later);
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        // Identifiers run the other way to the times sent back; two are sent back at the same moment.
        var first = await StoredAsync(services, NewCredit(receivedAt: later.AddMinutes(9), creditId: new Guid("ffffffff-0000-0000-0000-0000000000b9")));
        var tiedLower = await StoredAsync(services, NewCredit(receivedAt: later, creditId: new Guid("ffffffff-0000-0000-0000-0000000000b1")));
        var tiedHigher = await StoredAsync(services, NewCredit(receivedAt: later, creditId: new Guid("ffffffff-0000-0000-0000-0000000000b2")));
        var last = await StoredAsync(services, NewCredit(receivedAt: later, creditId: new Guid("ffffffff-0000-0000-0000-0000000000b0")));
        foreach (var (credit, minute) in new[] { (first, 1), (tiedHigher, 2), (tiedLower, 2), (last, 3) })
        {
            credit.Hold(BankCreditReturnReasons.UnknownReference, null, later);
            await store.SaveAsync(credit, [BankCreditPostings.Held(credit, Provider, later)], None);
            credit.MarkReturned($"RET-{Guid.NewGuid():N}", later.AddMinutes(minute), later.AddMinutes(10));
            await store.SaveAsync(credit, [BankCreditPostings.Returned(credit, Provider, later.AddMinutes(10))], None);
        }

        Assert.Equal([last.CreditId, tiedHigher.CreditId, tiedLower.CreditId, first.CreditId], Ids(await store.ListLatestReturnedAsync(4, None)));
        Assert.Equal([last.CreditId, tiedHigher.CreditId], Ids(await store.ListLatestReturnedAsync(2, None)));
        var everything = await store.ListLatestReturnedAsync(10_000, None);
        Assert.All(everything, credit => Assert.Equal(BankCreditStatus.Returned, credit.Status));
    }

    [Fact]
    public async Task MoneyHeldForWantOfAPayment_IsOnTheDayItArrivedAt_AndMoneySentBack_OnTheDayItWent()
    {
        var day = Far.AddYears(1);
        var time = new ManualTimeProvider(day);
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var end = day.AddDays(1);
        var arrivedLate = await StoredAsync(services, NewCredit(receivedAt: end.AddMicroseconds(-1)));
        var arrivedNextDay = await StoredAsync(services, NewCredit(receivedAt: end));
        var received = await StoredAsync(services, NewCredit(receivedAt: day.AddHours(2)));

        foreach (var credit in new[] { arrivedLate, arrivedNextDay })
        {
            credit.Hold(BankCreditReturnReasons.UnknownReference, null, end.AddHours(1));
            await store.SaveAsync(credit, [BankCreditPostings.Held(credit, Provider, end.AddHours(1))], None);
        }

        // Received on the day it arrived by the bank's clock, whatever became of it, the earliest first; the day's last instant is in it.
        Assert.Equal([received.CreditId, arrivedLate.CreditId], Ids(await store.ListReceivedBetweenAsync(day, end, None)));
        Assert.Equal([arrivedNextDay.CreditId], Ids(await store.ListReceivedBetweenAsync(end, end.AddDays(1), None)));
        Assert.Empty(await store.ListReceivedBetweenAsync(day.AddDays(-1), day, None));

        // Held on the day the money arrived, by the bank's clock, not the day it was decided; and not what was only received.
        Assert.Equal([arrivedLate.CreditId], Ids(await store.ListHeldBetweenAsync(day, end, None)));
        Assert.Equal([arrivedNextDay.CreditId], Ids(await store.ListHeldBetweenAsync(end, end.AddDays(1), None)));
        Assert.DoesNotContain(received.CreditId, Ids(await store.ListHeldBetweenAsync(day, end, None)));

        arrivedLate.MarkReturned($"RET-{Guid.NewGuid():N}", end.AddMicroseconds(-1), end.AddHours(2));
        arrivedNextDay.MarkReturned($"RET-{Guid.NewGuid():N}", end, end.AddHours(2));
        await store.SaveAsync(arrivedLate, [BankCreditPostings.Returned(arrivedLate, Provider, end.AddHours(2))], None);
        await store.SaveAsync(arrivedNextDay, [BankCreditPostings.Returned(arrivedNextDay, Provider, end.AddHours(2))], None);

        Assert.Equal([arrivedLate.CreditId], Ids(await store.ListReturnedBetweenAsync(day, end, None)));
        Assert.Equal([arrivedNextDay.CreditId], Ids(await store.ListReturnedBetweenAsync(end, end.AddDays(1), None)));
        Assert.Equal([arrivedLate.CreditId], Ids(await store.ListHeldBetweenAsync(day, end, None))); // sent back, it was still held on its day
        Assert.Empty(await store.ListReturnedBetweenAsync(day.AddDays(-1), day, None));
    }

    [Fact]
    public async Task ABankReference_IsUsedOnceForMoneySentBack_AndNoCreditIsEverDeleted()
    {
        var time = new ManualTimeProvider(Far.AddDays(11));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var now = time.GetUtcNow();
        var reference = $"RET-{Guid.NewGuid():N}";
        var first = await StoredAsync(services, NewCredit(receivedAt: now));
        var second = await StoredAsync(services, NewCredit(receivedAt: now));
        foreach (var credit in new[] { first, second })
        {
            credit.Hold(BankCreditReturnReasons.UnknownReference, null, now);
            await store.SaveAsync(credit, [BankCreditPostings.Held(credit, Provider, now)], None);
        }

        first.MarkReturned(reference, now, now);
        await store.SaveAsync(first, [BankCreditPostings.Returned(first, Provider, now)], None);
        second.MarkReturned(reference, now, now);

        Assert.Equal("duplicate", await TrySaveAsync(store, second, [BankCreditPostings.Returned(second, Provider, now)]));
        Assert.Equal(BankCreditStatus.ToReturn, (await store.FindAsync(second.CreditId, None))!.Status);
        Assert.Single(await services.GetRequiredService<ILedgerStore>().ListAsync(second.CreditId, None)); // only what was held: the refused return booked nothing

        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var delete = new NpgsqlCommand("DELETE FROM gateway.bank_credit WHERE credit_id = @id", connection);
        delete.Parameters.AddWithValue("id", first.CreditId);
        Assert.Equal("LG003", (await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync())).SqlState);
    }

    [Fact]
    public async Task OfTheMoneyHeldForAnOrder_TheOneThatArrivedLast_IsFound_AndNeverAnotherOrdersOrMoneyStillUndecided()
    {
        var time = new ManualTimeProvider(Far.AddDays(12));
        await using var services = fixture.BuildServices(time, Processor);
        var store = services.GetRequiredService<IBankCreditStore>();
        var (order, payment) = await WaitingTransferAsync(services, time);
        var (otherOrder, otherPayment) = await WaitingTransferAsync(services, time);
        var now = time.GetUtcNow();
        Assert.Null(await store.FindLatestHeldForOrderAsync(order.OrderId, None));

        // Stored newest first, so an answer that went by the order of storing would show it.
        var newest = await StoredAsync(services, NewCredit(payment.RailReference!, 3m, now.AddMinutes(3)));
        var older = await StoredAsync(services, NewCredit(payment.RailReference!, 2m, now.AddMinutes(2)));
        await StoredAsync(services, NewCredit(payment.RailReference!, 4m, now.AddMinutes(4))); // not yet decided: not held
        var others = await StoredAsync(services, NewCredit(otherPayment.RailReference!, 5m, now.AddMinutes(5)));
        foreach (var (credit, to) in new[] { (newest, payment), (older, payment), (others, otherPayment) })
        {
            credit.Hold(BankCreditReturnReasons.WrongAmount, to, now.AddMinutes(6));
            await store.SaveAsync(credit, [BankCreditPostings.Held(credit, Provider, now.AddMinutes(6))], None);
        }

        // Money that did pay the order arrived after all of it, and is not held.
        var exact = await StoredAsync(services, NewCredit(payment.RailReference!, payment.Amount.Amount, now.AddMinutes(5)));
        exact.Match(payment, now.AddMinutes(6));
        await store.SaveAsync(exact, [], None);

        var held = (await store.FindLatestHeldForOrderAsync(order.OrderId, None))!;
        Assert.Equal((newest.CreditId, BankCreditStatus.ToReturn, 3m), (held.CreditId, held.Status, held.Amount.Amount));

        held.MarkReturned($"RET-{Guid.NewGuid():N}", now.AddMinutes(7), now.AddMinutes(7));
        await store.SaveAsync(held, [BankCreditPostings.Returned(held, Provider, now.AddMinutes(7))], None);

        var sentBack = (await store.FindLatestHeldForOrderAsync(order.OrderId, None))!;
        Assert.Equal((newest.CreditId, BankCreditStatus.Returned), (sentBack.CreditId, sentBack.Status)); // sent back, it is still the latest
        Assert.Equal(others.CreditId, (await store.FindLatestHeldForOrderAsync(otherOrder.OrderId, None))!.CreditId);
    }

    // --------------------------------------------------------------------------------------------------------------------

    private static string NewAccount() => Random.Shared.NextInt64(1_000_000_000_000_000L, 9_999_999_999_999_999L).ToString(CultureInfo.InvariantCulture);

    private static Asset Inr() => Catalog.Get(AssetId.Fiat("INR"));

    private static List<Guid> Ids(IEnumerable<BankCredit> credits) => [.. credits.Select(credit => credit.CreditId)];

    /// <summary>A credit the bank reported, not yet stored, to an account of its own unless one is named. It is sent back when the test ends, if nothing else happened to it.</summary>
    private BankCredit NewCredit(
        string? account = null, decimal amount = 10_000m, DateTimeOffset? receivedAt = null, TransferNetwork network = TransferNetwork.Imps, string? sender = "A Sender xxxx1234",
        Guid? creditId = null, string? bankId = null)
    {
        var at = receivedAt ?? Far;
        var credit = BankCredit.Receive(creditId ?? Guid.NewGuid(), bankId ?? $"BANK-{Guid.NewGuid():N}", account ?? NewAccount(), new Money(amount, Inr()), network, sender, at, at);
        _credits.Add(credit.CreditId);
        return credit;
    }

    private static async Task<BankCredit> StoredAsync(ServiceProvider services, BankCredit credit)
    {
        var store = services.GetRequiredService<IBankCreditStore>();
        await store.AddIfNewAsync(credit, None);
        return (await store.FindAsync(credit.CreditId, None))!;
    }

    /// <summary>A real order and a bank transfer for it that is waiting for its money, in an account made for it.</summary>
    private static async Task<(PaymentOrder Order, PaymentAttempt Payment)> WaitingTransferAsync(ServiceProvider services, TimeProvider time, TimeSpan? window = null)
    {
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var order = await PostgresOrders.CreateForAsync(services, merchant);
        var now = time.GetUtcNow();
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var payment = PaymentAttempt.Start(
            Guid.NewGuid(), order.OrderId, order.ClientId, order.Quote.SourceAmount, new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"), now, window ?? TimeSpan.FromMinutes(10));
        await attempts.AddAsync(payment, None);
        payment.RequireAuthentication(NewAccount(), ChallengeKind.BankTransfer, 1, now);
        await attempts.SaveAsync(payment, None);
        return (order, payment);
    }

    /// <summary>
    /// Stores the credit and matches it to the payment: "saved", or the database's refusal code. The domain refuses a credit that does not fit the
    /// payment it is shown, so it is shown a bank transfer as the credit would have it: the database, which holds the payment as it really is, is what is
    /// under test. With <paramref name="complete"/> a credit that was accepted goes on to take its payment, so that nothing is left waiting.
    /// </summary>
    private static async Task<string> TryMatchAsync(ServiceProvider services, PaymentAttempt payment, BankCredit credit, bool complete = false)
    {
        var store = services.GetRequiredService<IBankCreditStore>();
        await store.AddIfNewAsync(credit, None);
        var loaded = (await store.FindAsync(credit.CreditId, None))!;
        var shown = PaymentAttempt.Start(
            payment.AttemptId, payment.OrderId, payment.ClientId, credit.Amount, new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"), payment.CreatedAt, TimeSpan.FromMinutes(10));
        shown.RequireAuthentication(credit.AccountNumber, ChallengeKind.BankTransfer, 1, payment.CreatedAt);
        loaded.Match(shown, credit.CreatedAt);
        var result = await TrySaveAsync(store, loaded);
        if (complete && result == "saved")
        {
            await TakeAsync(services, payment, loaded, credit.CreatedAt);
        }

        return result;
    }

    /// <summary>How a matched credit ends: its payment is approved, taken and noted on the order, and the credit is applied to it.</summary>
    private static async Task TakeAsync(ServiceProvider services, PaymentAttempt payment, BankCredit credit, DateTimeOffset at)
    {
        var attempts = services.GetRequiredService<IPaymentAttemptStore>();
        var store = services.GetRequiredService<IBankCreditStore>();
        var current = (await attempts.FindAsync(payment.AttemptId, None))!;
        current.Authorize(current.RailReference!, at);
        await attempts.SaveAsync(current, None);
        current.Capture($"pay_{Guid.NewGuid():N}", at);
        current.MarkRecordedOnOrder(at);
        await attempts.SaveAsync(current, None);
        var matched = (await store.FindAsync(credit.CreditId, None))!;
        matched.Apply(at);
        await store.SaveAsync(matched, [], None);
    }

    /// <summary>Saves and says "saved", "duplicate" for a repeat the store refuses as a programming error, or the database's refusal code.</summary>
    private static async Task<string> TrySaveAsync(IBankCreditStore store, BankCredit credit, IReadOnlyList<JournalEntry>? entries = null)
    {
        try
        {
            await store.SaveAsync(credit, entries ?? [], None);
            return "saved";
        }
        catch (PostgresException exception)
        {
            return exception.SqlState;
        }
        catch (InvalidOperationException)
        {
            return "duplicate";
        }
    }
}
