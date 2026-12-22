using System.Globalization;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

[Collection(SharedPostgres.Name)]
public sealed class PostgresPaymentAttemptStoreTests(PostgresFixture fixture)
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2028, 5, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task AnAttempt_IsStoredWithEverythingAboutIt_AndComesBackIdentical()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await OrderAsync(services);
        var paymentId = Unique("gp_pay");
        var attempt = NewAttempt(order, Start, PaymentMethod.Card);
        await store.AddAsync(attempt, None);
        attempt.RequireAuthentication("card_1", ChallengeKind.Otp, 3, Start.AddSeconds(1));
        attempt.RejectAuthentication(Start.AddSeconds(2));
        await store.SaveAsync(attempt, None);
        attempt.Authorize("card_1", Start.AddSeconds(3));
        attempt.Capture(paymentId, Start.AddSeconds(4));
        attempt.MarkRecordedOnOrder(Start.AddSeconds(5));
        await store.SaveAsync(attempt, None);

        var found = (await store.FindAsync(attempt.AttemptId, None))!;

        Assert.Equal(3, found.Version);
        Assert.Equal((order.OrderId, order.ClientId, PaymentMethod.Card, order.Quote.SourceAmount), (found.OrderId, found.ClientId, found.Method, found.Amount));
        Assert.Equal(("Visa ····1111", "Visa", "1111", "IN"), (found.Instrument.Label, found.Instrument.Brand, found.Instrument.Last4, found.Instrument.IssuerCountry));
        Assert.Equal(attempt.Instrument, found.Instrument);
        Assert.Equal((PaymentAttemptStatus.Captured, "card_1", paymentId), (found.Status, found.RailReference, found.ProviderPaymentId));
        Assert.Equal(new AuthenticationChallenge(ChallengeKind.Otp, 3, 1), found.Challenge);
        Assert.Equal((Start.AddSeconds(4), Start.AddSeconds(5)), (found.CapturedAt, found.RecordedOnOrderAt));
        Assert.Equal(attempt.Events, found.Events);
        Assert.Equal(
            [PaymentAttemptStatus.Started, PaymentAttemptStatus.AwaitingAuthentication, PaymentAttemptStatus.Authorized, PaymentAttemptStatus.Captured],
            found.Events.Select(entry => entry.To));
    }

    [Theory]
    [InlineData(PaymentMethod.Card, "GB")]
    [InlineData(PaymentMethod.Card, null)]
    [InlineData(PaymentMethod.Upi, null)]
    [InlineData(PaymentMethod.Netbanking, null)]
    public async Task TheIssuingCountry_IsKeptAsTheCardNetworkGaveIt(PaymentMethod method, string? country)
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var attempt = NewAttempt(await OrderAsync(services), Start, method, country);
        await store.AddAsync(attempt, None);
        attempt.Decline(DeclineCodes.CardCountryNotAccepted, Start.AddSeconds(1));
        await store.SaveAsync(attempt, None);

        var found = (await store.FindAsync(attempt.AttemptId, None))!;

        Assert.Equal((method, country, DeclineCodes.CardCountryNotAccepted), (found.Method, found.Instrument.IssuerCountry, found.DeclineCode));
    }

    [Fact]
    public async Task ANetbankingAttempt_WaitingForTheCustomersBank_IsKeptAsGiven_WithNothingButTheBanksName()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await OrderAsync(services);
        var attempt = NewAttempt(order, Start, PaymentMethod.Netbanking);
        await store.AddAsync(attempt, None);
        attempt.RequireAuthentication("nb_1", ChallengeKind.BankApproval, 1, Start.AddSeconds(1));
        await store.SaveAsync(attempt, None);

        var waiting = (await store.FindAsync(attempt.AttemptId, None))!;

        Assert.Equal((PaymentMethod.Netbanking, PaymentAttemptStatus.AwaitingAuthentication, "nb_1"), (waiting.Method, waiting.Status, waiting.RailReference));
        Assert.Equal(new AuthenticationChallenge(ChallengeKind.BankApproval, 1, 0), waiting.Challenge);
        Assert.Equal(new PaymentInstrument(PaymentMethod.Netbanking, "Sandbox Bank"), waiting.Instrument);
        Assert.Equal((null, null, null), (waiting.Instrument.Brand, waiting.Instrument.Last4, waiting.Instrument.IssuerCountry));
        Assert.Equal(attempt.Events, waiting.Events);

        // The customer approves at the bank, and the payment goes on as any other.
        attempt.Authorize("nb_1", Start.AddSeconds(2));
        attempt.Capture(Unique("gp_pay"), Start.AddSeconds(3));
        attempt.MarkRecordedOnOrder(Start.AddSeconds(4));
        await store.SaveAsync(attempt, None);

        var paid = (await store.FindAsync(attempt.AttemptId, None))!;

        Assert.Equal((PaymentAttemptStatus.Captured, PaymentMethod.Netbanking), (paid.Status, paid.Method));
        Assert.Equal(
            [PaymentAttemptStatus.Started, PaymentAttemptStatus.AwaitingAuthentication, PaymentAttemptStatus.Authorized, PaymentAttemptStatus.Captured],
            paid.Events.Select(entry => entry.To));
    }

    [Fact]
    public async Task ABankTransfer_WaitingForItsMoney_IsKeptAsGiven_AndFoundByItsAccount_AndNoOther()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var account = UniqueAccount();
        var attempt = NewAttempt(await OrderAsync(services), Start, PaymentMethod.BankTransfer);
        await store.AddAsync(attempt, None);
        attempt.RequireAuthentication(account, ChallengeKind.BankTransfer, 1, Start.AddSeconds(1));
        await store.SaveAsync(attempt, None);
        var other = NewAttempt(await OrderAsync(services), Start, PaymentMethod.BankTransfer);
        await store.AddAsync(other, None);
        other.RequireAuthentication(UniqueAccount(), ChallengeKind.BankTransfer, 1, Start.AddSeconds(1));
        await store.SaveAsync(other, None);

        var found = (await store.FindBankTransferByAccountAsync(account, None))!;

        Assert.Equal((attempt.AttemptId, PaymentMethod.BankTransfer, PaymentAttemptStatus.AwaitingAuthentication, account), (found.AttemptId, found.Method, found.Status, found.RailReference));
        Assert.Equal(new AuthenticationChallenge(ChallengeKind.BankTransfer, 1, 0), found.Challenge);
        Assert.Equal(new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"), found.Instrument);
        Assert.Equal((null, null, null), (found.Instrument.Brand, found.Instrument.Last4, found.Instrument.IssuerCountry));
        Assert.Equal(attempt.Events, found.Events);
        Assert.Equal(found.Version, (await store.FindAsync(attempt.AttemptId, None))!.Version);
        Assert.Null(await store.FindBankTransferByAccountAsync(UniqueAccount(), None));
        Assert.Null(await store.FindBankTransferByAccountAsync(account[..^1], None));              // an account is matched whole, never by a part of it
        Assert.Null(await store.FindBankTransferByAccountAsync(account + "0", None));
        Assert.Null(await store.FindBankTransferByAccountAsync(" " + account, None));
    }

    [Fact]
    public async Task AnAccount_BelongsToOneBankTransferOnly_AndReuseIsABugNotALostRace()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var account = UniqueAccount();
        var first = NewAttempt(await OrderAsync(services), Start, PaymentMethod.BankTransfer);
        var second = NewAttempt(await OrderAsync(services), Start, PaymentMethod.BankTransfer);
        await store.AddAsync(first, None);
        await store.AddAsync(second, None);
        first.RequireAuthentication(account, ChallengeKind.BankTransfer, 1, Start.AddSeconds(1));
        await store.SaveAsync(first, None);
        second.RequireAuthentication(account, ChallengeKind.BankTransfer, 1, Start.AddSeconds(1));

        // Not a PaymentAttemptConcurrencyException: callers handle that one as a lost race, and this is not one.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(second, None));

        Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Contains("bank account", failure.Message, StringComparison.Ordinal);
        Assert.Equal(PaymentAttemptStatus.Started, (await store.FindAsync(second.AttemptId, None))!.Status);
        Assert.Equal(first.AttemptId, (await store.FindBankTransferByAccountAsync(account, None))!.AttemptId);
    }

    [Fact]
    public async Task AnAttemptOfAnotherKind_IsNeverFoundAsABankTransfer_EvenWithTheSameReference()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var account = UniqueAccount();
        var upi = NewAttempt(await OrderAsync(services), Start);
        await store.AddAsync(upi, None);
        upi.RequireAuthentication(account, ChallengeKind.UpiApproval, 3, Start.AddSeconds(1));
        await store.SaveAsync(upi, None);

        Assert.Null(await store.FindBankTransferByAccountAsync(account, None));

        var transfer = NewAttempt(await OrderAsync(services), Start, PaymentMethod.BankTransfer);   // the same reference on a UPI attempt does not stand in the way
        await store.AddAsync(transfer, None);
        transfer.RequireAuthentication(account, ChallengeKind.BankTransfer, 1, Start.AddSeconds(1));
        await store.SaveAsync(transfer, None);
        Assert.Equal(transfer.AttemptId, (await store.FindBankTransferByAccountAsync(account, None))!.AttemptId);
    }

    [Fact]
    public async Task AFailedAttempt_KeepsItsReason()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var attempt = NewAttempt(await OrderAsync(services), Start);
        await store.AddAsync(attempt, None);
        attempt.Decline(DeclineCodes.InsufficientFunds, Start.AddSeconds(1));
        await store.SaveAsync(attempt, None);

        var found = (await store.FindAsync(attempt.AttemptId, None))!;

        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.InsufficientFunds), (found.Status, found.DeclineCode));
        Assert.Null(await store.FindAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task AStaleCopy_CannotOverwriteANewerOne()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var attempt = NewAttempt(await OrderAsync(services), Start);
        await store.AddAsync(attempt, None);
        var first = (await store.FindAsync(attempt.AttemptId, None))!;
        var second = (await store.FindAsync(attempt.AttemptId, None))!;
        first.Authorize("rail_1", Start.AddSeconds(1));
        await store.SaveAsync(first, None);
        second.Decline(DeclineCodes.DoNotHonor, Start.AddSeconds(2));

        await Assert.ThrowsAsync<PaymentAttemptConcurrencyException>(() => store.SaveAsync(second, None));

        Assert.Equal(PaymentAttemptStatus.Authorized, (await store.FindAsync(attempt.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task AnOrder_CanHaveSeveralAttempts_ButOnlyOneCaptured()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await OrderAsync(services);
        var declined = NewAttempt(order, Start);
        var paid = NewAttempt(order, Start.AddMinutes(1));
        var second = NewAttempt(order, Start.AddMinutes(2));
        await store.AddAsync(declined, None);
        await store.AddAsync(paid, None);
        await store.AddAsync(second, None);
        declined.Decline(DeclineCodes.DoNotHonor, Start.AddSeconds(30));
        await store.SaveAsync(declined, None);
        paid.Authorize("rail_1", Start.AddMinutes(1));
        paid.Capture(Unique("gp_pay"), Start.AddMinutes(1));
        await store.SaveAsync(paid, None);
        second.Authorize("rail_2", Start.AddMinutes(2));
        second.Capture(Unique("gp_pay"), Start.AddMinutes(2));

        await Assert.ThrowsAsync<PaymentAttemptConcurrencyException>(() => store.SaveAsync(second, None));

        Assert.Equal([declined.AttemptId, paid.AttemptId, second.AttemptId], (await store.ListForOrderAsync(order.OrderId, None)).Select(attempt => attempt.AttemptId));
        Assert.Equal(paid.AttemptId, (await store.FindCapturedForOrderAsync(order.OrderId, None))!.AttemptId);
    }

    [Fact]
    public async Task TwoInstancesCapturingForTheSameOrder_AtOnce_OnlyOneWins()
    {
        await using var instanceA = fixture.BuildServices(TimeProvider.System);
        await using var instanceB = fixture.BuildServices(TimeProvider.System);
        var order = await OrderAsync(instanceA);
        var storeA = instanceA.GetRequiredService<IPaymentAttemptStore>();
        var storeB = instanceB.GetRequiredService<IPaymentAttemptStore>();
        var one = NewAttempt(order, Start);
        var other = NewAttempt(order, Start.AddSeconds(1));
        await storeA.AddAsync(one, None);
        await storeA.AddAsync(other, None);
        one.Authorize("rail_1", Start.AddSeconds(2));
        other.Authorize("rail_2", Start.AddSeconds(2));
        await storeA.SaveAsync(one, None);
        await storeA.SaveAsync(other, None);
        one.Capture(Unique("gp_pay"), Start.AddSeconds(3));
        other.Capture(Unique("gp_pay"), Start.AddSeconds(3));

        var outcomes = await Task.WhenAll(Try(storeA.SaveAsync(one, None)), Try(storeB.SaveAsync(other, None)));

        Assert.Single(outcomes, saved => saved);
        Assert.Equal(1, (await storeA.ListForOrderAsync(order.OrderId, None)).Count(attempt => attempt.WasCaptured));
    }

    [Fact]
    public async Task ARefundedAttempt_IsStillTheOrdersCapturedPayment_AndEndsFinal()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await OrderAsync(services);
        var attempt = NewAttempt(order, Start);
        await store.AddAsync(attempt, None);
        attempt.Authorize("rail_1", Start.AddSeconds(1));
        attempt.Capture(Unique("gp_pay"), Start.AddSeconds(1));
        attempt.MarkRecordedOnOrder(Start.AddSeconds(2));
        await store.SaveAsync(attempt, None);
        var refundId = Unique("gp_rfd");
        attempt.Refund(refundId, Start.AddHours(1));
        await store.SaveAsync(attempt, None);

        var found = (await store.FindCapturedForOrderAsync(order.OrderId, None))!;

        Assert.Equal((PaymentAttemptStatus.Refunded, refundId, Start.AddHours(1)), (found.Status, found.RefundId, found.RefundedAt));
        Assert.Null(await store.FindCapturedForOrderAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task AnAttempt_IsAddedOnce()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await OrderAsync(services);
        var attempt = NewAttempt(order, Start);
        await store.AddAsync(attempt, None);
        var again = PaymentAttempt.Start(attempt.AttemptId, order.OrderId, order.ClientId, order.Quote.SourceAmount, attempt.Instrument, Start, Window);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync(again, None));

        Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Single(await store.ListForOrderAsync(order.OrderId, None));
    }

    [Fact]
    public async Task APaymentIdentifier_BelongsToOneAttemptOnly_AndReuseIsABugNotALostRace()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var paymentId = Unique("gp_pay");
        var first = NewAttempt(await OrderAsync(services), Start);
        var second = NewAttempt(await OrderAsync(services), Start);
        await store.AddAsync(first, None);
        await store.AddAsync(second, None);
        first.Authorize("rail_1", Start.AddSeconds(1));
        first.Capture(paymentId, Start.AddSeconds(1));
        await store.SaveAsync(first, None);
        second.Authorize("rail_2", Start.AddSeconds(1));
        second.Capture(paymentId, Start.AddSeconds(1));

        // Not a PaymentAttemptConcurrencyException: callers handle that one as a lost race, and this is not one.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(second, None));

        Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(PaymentAttemptStatus.Started, (await store.FindAsync(second.AttemptId, None))!.Status);
        Assert.Null(await store.FindCapturedForOrderAsync(second.OrderId, None));
    }

    [Fact]
    public async Task ARefundIdentifier_BelongsToOneAttemptOnly_AndReuseIsABugNotALostRace()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var refundId = Unique("gp_rfd");
        var first = await CapturedAsync(store, await OrderAsync(services));
        var second = await CapturedAsync(store, await OrderAsync(services));
        first.Refund(refundId, Start.AddHours(1));
        await store.SaveAsync(first, None);
        second.Refund(refundId, Start.AddHours(1));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(second, None));

        Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(PaymentAttemptStatus.Captured, (await store.FindAsync(second.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task TheQueries_FindWhatNeedsDoing_OldestFirst()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var order = await OrderAsync(services);
        var other = await OrderAsync(services);
        var yetOther = await OrderAsync(services);

        // Times far from any other test's, so these lists hold only this test's attempts.
        var at = new DateTimeOffset(2031, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var unrecorded = NewAttempt(order, at);
        var recorded = NewAttempt(other, at.AddMinutes(1));
        var waiting = NewAttempt(yetOther, at.AddMinutes(2));
        foreach (var attempt in new[] { unrecorded, recorded, waiting })
        {
            await store.AddAsync(attempt, None);
        }

        foreach (var (attempt, when) in new[] { (unrecorded, at), (recorded, at.AddMinutes(1)) })
        {
            attempt.Authorize("rail", when.AddSeconds(1));
            attempt.Capture($"gp_pay_{attempt.AttemptId:N}", when.AddSeconds(1));
            await store.SaveAsync(attempt, None);
        }

        recorded.MarkRecordedOnOrder(at.AddMinutes(3));
        await store.SaveAsync(recorded, None);

        var notRecorded = await store.ListCapturedNotRecordedAsync(500, None);
        Assert.Contains(unrecorded.AttemptId, notRecorded.Select(attempt => attempt.AttemptId));
        Assert.DoesNotContain(recorded.AttemptId, notRecorded.Select(attempt => attempt.AttemptId));

        var expired = await store.ListPendingExpiredAsync(at.AddMinutes(30), 500, None);
        var expiredIds = expired.Select(attempt => attempt.AttemptId).ToList();
        Assert.Contains(waiting.AttemptId, expiredIds);
        Assert.DoesNotContain(unrecorded.AttemptId, expiredIds);
        Assert.DoesNotContain(waiting.AttemptId, (await store.ListPendingExpiredAsync(at.AddMinutes(5), 500, None)).Select(attempt => attempt.AttemptId));

        // Due exactly at its time limit, and not a moment before.
        Assert.Contains(waiting.AttemptId, (await store.ListPendingExpiredAsync(waiting.ExpiresAt, 500, None)).Select(attempt => attempt.AttemptId));
        Assert.DoesNotContain(waiting.AttemptId, (await store.ListPendingExpiredAsync(waiting.ExpiresAt.AddMicroseconds(-1), 500, None)).Select(attempt => attempt.AttemptId));

        var settled = (await store.ListSettledBetweenAsync(at, at.AddHours(1), None)).Select(attempt => attempt.AttemptId).ToList();
        Assert.Equal([unrecorded.AttemptId, recorded.AttemptId], settled);
        Assert.Empty(await store.ListSettledBetweenAsync(at.AddHours(2), at.AddHours(3), None));

        // A window includes its start and excludes its end, so a payment is in exactly one day's report.
        Assert.Equal(
            [unrecorded.AttemptId],
            (await store.ListSettledBetweenAsync(at.AddSeconds(1), at.AddMinutes(1).AddSeconds(1), None)).Select(attempt => attempt.AttemptId));
    }

    [Fact]
    public async Task OnlyApprovedPayments_NotYetCaptured_AreListedOldestFirst_ForTheSweep()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();

        // Times far from any other test's. Other tests may leave approved attempts behind, so only this test's are compared.
        var at = new DateTimeOffset(2032, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var older = await ApprovedAsync(store, await OrderAsync(services), at);
        var newer = await ApprovedAsync(store, await OrderAsync(services), at.AddMinutes(5));
        var tooRecent = await ApprovedAsync(store, await OrderAsync(services), at.AddMinutes(30));
        var captured = await CapturedAsync(store, await OrderAsync(services));
        var started = NewAttempt(await OrderAsync(services), at);
        await store.AddAsync(started, None);
        var mine = new[] { older.AttemptId, newer.AttemptId, tooRecent.AttemptId, captured.AttemptId, started.AttemptId };

        async Task<List<Guid>> Stuck(DateTimeOffset cutoff) =>
            [.. (await store.ListStuckAuthorizedAsync(cutoff, 500, None)).Select(attempt => attempt.AttemptId).Where(mine.Contains)];

        Assert.Equal([older.AttemptId, newer.AttemptId], await Stuck(at.AddMinutes(10)));
        Assert.Single(await store.ListStuckAuthorizedAsync(at.AddMinutes(10), 1, None));

        // Last changed exactly at the cutoff counts as stuck, and a moment before does not.
        Assert.Equal([older.AttemptId], await Stuck(at));
        Assert.Empty(await Stuck(at.AddMicroseconds(-1)));
    }

    [Fact]
    public async Task OnlyApprovalsGivenUp_AreListedOldestFirst_ForTheAlertCheck()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();

        // Times far from any other test's. Other tests may leave lapsed attempts behind, so only this test's are compared.
        var at = new DateTimeOffset(2033, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var older = await LapsedAsync(store, await OrderAsync(services), at, at.AddHours(25));
        var newer = await LapsedAsync(store, await OrderAsync(services), at.AddHours(1), at.AddHours(26));
        var waiting = await ApprovedAsync(store, await OrderAsync(services), at);
        var captured = await CapturedAsync(store, await OrderAsync(services));
        var networkFailure = NewAttempt(await OrderAsync(services), at);
        await store.AddAsync(networkFailure, None);
        networkFailure.Fail(DeclineCodes.RailUnavailable, at.AddHours(26));
        await store.SaveAsync(networkFailure, None);
        var mine = new[] { older.AttemptId, newer.AttemptId, waiting.AttemptId, captured.AttemptId, networkFailure.AttemptId };

        async Task<List<Guid>> Lapsed(DateTimeOffset since) =>
            [.. (await store.ListLapsedAsync(since, 500, None)).Select(attempt => attempt.AttemptId).Where(mine.Contains)];

        Assert.Equal([older.AttemptId, newer.AttemptId], await Lapsed(at));
        Assert.Single(await store.ListLapsedAsync(at.AddYears(-1), 1, None));

        // Given up exactly at the start of the window counts, and a moment later does not.
        Assert.Equal([newer.AttemptId], await Lapsed(at.AddHours(26)));
        Assert.Empty(await Lapsed(at.AddHours(26).AddMicroseconds(1)));
    }

    [Fact]
    public async Task TheTriesWithACardOrAddress_AreCountedAcrossMerchants_FromTheStartOfTheWindow_ByMethodAndLabel()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var t = new DateTimeOffset(2034, 3, 1, 9, 0, 0, TimeSpan.Zero); // far from any other test's times
        var label = RandomLetters() + "@sandbox";                        // and an address nobody else uses
        var address = new PaymentInstrument(PaymentMethod.Upi, label);
        var x = await OrderAsync(services);
        var y = await OrderAsync(services);

        await MakeAsync(store, x, address, 100m, t);                                                                           // a try, still waiting
        await MakeAsync(store, y, address, 100m, t.AddMinutes(10), decline: DeclineCodes.DoNotHonor);                          // another merchant's, refused
        await MakeAsync(store, x, address, 100m, t.AddMinutes(20), failAuthentication: true);                                  // its authentication failed
        await MakeAsync(store, x, new PaymentInstrument(PaymentMethod.Upi, RandomLetters() + "@sandbox"), 100m, t);            // another address
        await MakeAsync(store, x, new PaymentInstrument(PaymentMethod.Card, label), 100m, t);                                  // the same label, but a card
        await MakeAsync(store, x, address, 100m, t.AddHours(-1));                                                              // before the window

        Assert.Equal(new InstrumentActivity(3, 2), await store.GetInstrumentActivityAsync(PaymentMethod.Upi, label, t, None));

        // The window includes its start, and nothing earlier.
        Assert.Equal(new InstrumentActivity(2, 2), await store.GetInstrumentActivityAsync(PaymentMethod.Upi, label, t.AddMinutes(10), None));
        Assert.Equal(new InstrumentActivity(1, 1), await store.GetInstrumentActivityAsync(PaymentMethod.Upi, label, t.AddMinutes(10).AddMicroseconds(1), None));
        Assert.Equal(new InstrumentActivity(0, 0), await store.GetInstrumentActivityAsync(PaymentMethod.Upi, label, t.AddMinutes(21), None));
        Assert.Equal(new InstrumentActivity(1, 0), await store.GetInstrumentActivityAsync(PaymentMethod.Card, label, t, None));
    }

    [Fact]
    public async Task AMerchantsActivity_CountsItsOwnTries_AndWhatIsTakenOrInProgress_InOneCurrency()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var store = services.GetRequiredService<IPaymentAttemptStore>();
        var usd = services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("USD"));
        var inr = services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("INR"));
        var t = new DateTimeOffset(2034, 3, 1, 9, 0, 0, TimeSpan.Zero);
        var upi = new PaymentInstrument(PaymentMethod.Upi, RandomLetters() + "@sandbox");
        var first = await OrderAsync(services);
        var merchant = first.ClientId;
        var other = await OrderAsync(services);

        async Task<PaymentOrder> Next() => await PostgresOrders.CreateForAsync(services, merchant);
        await MakeAsync(store, first, upi, 10_000m, t, finish: "captured");
        await MakeAsync(store, await Next(), upi, 5_000m, t.AddHours(1), finish: "authorized");
        await MakeAsync(store, await Next(), upi, 2_000m, t.AddHours(2), finish: "awaiting");
        await MakeAsync(store, await Next(), upi, 400m, t.AddHours(2), finish: "started");
        await MakeAsync(store, await Next(), upi, 7_000m, t.AddHours(3), decline: DeclineCodes.DoNotHonor);
        await MakeAsync(store, await Next(), upi, 1_000m, t.AddHours(3), finish: "refunded");
        await MakeAsync(store, await Next(), upi, 900m, t.AddHours(3), finish: "expired");
        await MakeAsync(store, await Next(), upi, 800m, t.AddHours(3), finish: "failed");
        await MakeAsync(store, await Next(), upi, 3_000m, t.AddHours(-25), finish: "captured");
        await MakeAsync(store, await Next(), upi, 100m, t.AddHours(3), finish: "captured", currency: usd);
        await MakeAsync(store, other, upi, 50_000m, t.AddHours(3), finish: "captured");

        // The day counts what is captured, approved, waiting for the bank or not yet answered, in the asked currency:
        // 10,000 + 5,000 + 2,000 + 400.
        Assert.Equal(new MerchantActivity(9, 17_400m), await store.GetMerchantActivityAsync(merchant, inr.Id, t, t, None));

        // The two windows are separate: a short one for tries, a long one for the day.
        Assert.Equal(new MerchantActivity(5, 20_400m), await store.GetMerchantActivityAsync(merchant, inr.Id, t.AddHours(2).AddMinutes(30), t.AddHours(-26), None));

        // Created exactly at the start of a window counts, and a moment earlier does not.
        Assert.Equal(new MerchantActivity(8, 7_400m), await store.GetMerchantActivityAsync(merchant, inr.Id, t.AddHours(1), t.AddHours(1), None));
        Assert.Equal(new MerchantActivity(7, 2_400m), await store.GetMerchantActivityAsync(merchant, inr.Id, t.AddHours(1).AddMicroseconds(1), t.AddHours(1).AddMicroseconds(1), None));
        Assert.Equal(new MerchantActivity(0, 0m), await store.GetMerchantActivityAsync(merchant, inr.Id, t.AddDays(2), t.AddDays(2), None));

        // Another currency is counted on its own: the tries are the same, the money is only the dollars.
        Assert.Equal(new MerchantActivity(9, 100m), await store.GetMerchantActivityAsync(merchant, usd.Id, t, t, None));
    }

    [Fact]
    public async Task TheDatabase_RefusesAnythingThatLooksLikeACardNumber_EvenIfTheCodeSlips()
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var order = await OrderAsync(services);
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO gateway.payment_attempt (
                attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, created_at, updated_at, expires_at, row_version)
            VALUES (@id, @order, @client, 'CARD', 'INR', 10000, 'STARTED', 'Visa 4111 1111 1111 1111', now(), now(), now() + interval '10 minutes', 1)
            """,
            connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("order", order.OrderId);
        command.Parameters.AddWithValue("client", order.ClientId);

        var failure = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
    }

    [Theory]
    [InlineData("NETBANKING", "Sandbox Bank", "Visa", null, null, null, "ck_payment_attempt_netbanking_is_a_bank_name")]
    [InlineData("NETBANKING", "Sandbox Bank", null, "1111", null, null, "ck_payment_attempt_netbanking_is_a_bank_name")]
    [InlineData("NETBANKING", "Sandbox Bank", null, null, "IN", null, "ck_payment_attempt_issuer_country_on_cards")]
    [InlineData("NETBANKING", "Bank 4111 1111 1111 1111", null, null, null, null, "payment_attempt_instrument_label_check")]
    [InlineData("UPI", "success@sandbox", null, null, null, "BANK_APPROVAL", "ck_payment_attempt_bank_approval_is_netbanking")]
    [InlineData("CARD", "Visa ····1111", "Visa", "1111", "IN", "BANK_APPROVAL", "ck_payment_attempt_bank_approval_is_netbanking")]
    [InlineData("NETBANKING", "Sandbox Bank", null, null, null, "SMS_LINK", "payment_attempt_challenge_kind_check")]
    [InlineData("WALLET", "Sandbox Wallet", null, null, null, null, "payment_attempt_method_check")]
    public async Task TheDatabase_RefusesAPaymentThatItsMethodDoesNotAllow_EvenIfTheCodeSlips(
        string method, string label, string? brand, string? last4, string? issuerCountry, string? challenge, string rule)
    {
        await using var services = fixture.BuildServices(TimeProvider.System);
        var order = await OrderAsync(services);
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO gateway.payment_attempt (
                attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand, instrument_last4,
                instrument_issuer_country, rail_reference, challenge_kind, challenge_max_tries, challenge_tries_used,
                created_at, updated_at, expires_at, row_version)
            VALUES (@id, @order, @client, @method, 'INR', 10000, @status, @label, @brand, @last4,
                @country, @rail, @challenge, @max, @used,
                now(), now(), now() + interval '10 minutes', 1)
            """,
            connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("order", order.OrderId);
        command.Parameters.AddWithValue("client", order.ClientId);
        command.Parameters.AddWithValue("method", method);
        command.Parameters.AddWithValue("status", challenge is null ? "STARTED" : "AWAITING_AUTHENTICATION");
        command.Parameters.AddWithValue("label", label);
        command.Parameters.AddWithValue("brand", (object?)brand ?? DBNull.Value);
        command.Parameters.AddWithValue("last4", (object?)last4 ?? DBNull.Value);
        command.Parameters.AddWithValue("country", (object?)issuerCountry ?? DBNull.Value);
        command.Parameters.AddWithValue("rail", challenge is null ? DBNull.Value : "rail_1");
        command.Parameters.AddWithValue("challenge", (object?)challenge ?? DBNull.Value);
        command.Parameters.AddWithValue("max", challenge is null ? DBNull.Value : 1);
        command.Parameters.AddWithValue("used", challenge is null ? DBNull.Value : 0);

        var failure = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        // Each row breaks exactly one rule, and the database says which: not just that something was wrong.
        Assert.Equal((PostgresErrorCodes.CheckViolation, rule), (failure.SqlState, failure.ConstraintName));
    }

    /// <summary>Identifiers are unique in the database for good, and tests share one, so each test makes its own.</summary>
    private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    /// <summary>A 16-digit account number no other test uses (the database keeps one account for one bank transfer only).</summary>
    private static string UniqueAccount() => "92" + Random.Shared.NextInt64(10_000_000_000_000L, 100_000_000_000_000L).ToString(CultureInfo.InvariantCulture);

    /// <summary>A name made of letters only, so it can never look like a card number to the database's check.</summary>
    private static string RandomLetters() => string.Concat(Enumerable.Range(0, 12).Select(_ => (char)('a' + Random.Shared.Next(26))));

    /// <summary>An attempt of an order with any instrument and amount, taken to the state asked for.</summary>
    private static async Task<PaymentAttempt> MakeAsync(
        IPaymentAttemptStore store,
        PaymentOrder order,
        PaymentInstrument instrument,
        decimal amount,
        DateTimeOffset at,
        string? decline = null,
        bool failAuthentication = false,
        string? finish = null,
        Asset? currency = null)
    {
        var attempt = PaymentAttempt.Start(
            Guid.NewGuid(), order.OrderId, order.ClientId, new Money(amount, currency ?? order.Quote.SourceAmount.Asset), instrument, at, Window);
        await store.AddAsync(attempt, None);
        if (decline is not null)
        {
            attempt.Decline(decline, at);
        }
        else if (failAuthentication)
        {
            attempt.RequireAuthentication("rail", ChallengeKind.Otp, 3, at);
            attempt.FailAuthentication(DeclineCodes.AuthenticationFailed, at);
        }
        else
        {
            switch (finish)
            {
                case "awaiting":
                    attempt.RequireAuthentication("rail", ChallengeKind.Otp, 3, at);
                    break;
                case "authorized":
                    attempt.Authorize("rail", at);
                    break;
                case "captured":
                case "refunded":
                    attempt.Authorize("rail", at);
                    attempt.Capture(Unique("gp_pay"), at);
                    if (finish == "refunded")
                    {
                        attempt.MarkRecordedOnOrder(at);
                        attempt.Refund(Unique("gp_rfd"), at);
                    }

                    break;
                case "expired":
                    attempt.Expire(DeclineCodes.TimedOut, at);
                    break;
                case "failed":
                    attempt.Fail(DeclineCodes.RailUnavailable, at);
                    break;
                default:
                    break; // still started
            }
        }

        await store.SaveAsync(attempt, None);
        return attempt;
    }

    /// <summary>An attempt on the order that the network approved at <paramref name="at"/> and that was not captured.</summary>
    private static async Task<PaymentAttempt> ApprovedAsync(IPaymentAttemptStore store, PaymentOrder order, DateTimeOffset at)
    {
        var attempt = NewAttempt(order, at);
        await store.AddAsync(attempt, None);
        attempt.Authorize("rail", at);
        await store.SaveAsync(attempt, None);
        return attempt;
    }

    /// <summary>An attempt on the order that was captured and recorded on it, ready to be refunded.</summary>
    /// <summary>An approval the gateway gave up on, as the sweep does after the lapse time.</summary>
    private static async Task<PaymentAttempt> LapsedAsync(IPaymentAttemptStore store, PaymentOrder order, DateTimeOffset approvedAt, DateTimeOffset givenUpAt)
    {
        var attempt = NewAttempt(order, approvedAt);
        await store.AddAsync(attempt, None);
        attempt.Authorize("rail", approvedAt);
        attempt.Fail(DeclineCodes.AuthorizationLapsed, givenUpAt);
        await store.SaveAsync(attempt, None);
        return attempt;
    }

    private static async Task<PaymentAttempt> CapturedAsync(IPaymentAttemptStore store, PaymentOrder order)
    {
        var attempt = NewAttempt(order, Start);
        await store.AddAsync(attempt, None);
        attempt.Authorize("rail", Start.AddSeconds(1));
        attempt.Capture(Unique("gp_pay"), Start.AddSeconds(1));
        attempt.MarkRecordedOnOrder(Start.AddSeconds(2));
        await store.SaveAsync(attempt, None);
        return attempt;
    }

    private static async Task<bool> Try(Task save)
    {
        try
        {
            await save;
            return true;
        }
        catch (PaymentAttemptConcurrencyException)
        {
            return false;
        }
    }

    private static PaymentAttempt NewAttempt(PaymentOrder order, DateTimeOffset at, PaymentMethod method = PaymentMethod.Upi, string? issuerCountry = "IN") =>
        PaymentAttempt.Start(
            Guid.NewGuid(),
            order.OrderId,
            order.ClientId,
            order.Quote.SourceAmount,
            method switch
            {
                PaymentMethod.Card => new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", issuerCountry),
                PaymentMethod.Netbanking => new PaymentInstrument(PaymentMethod.Netbanking, "Sandbox Bank"),
                PaymentMethod.BankTransfer => new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"),
                _ => new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"),
            },
            at,
            Window);

    /// <summary>A real order in the database for attempts to refer to, from its own merchant.</summary>
    private static Task<PaymentOrder> OrderAsync(ServiceProvider services) => PostgresOrders.CreateAsync(services);
}
