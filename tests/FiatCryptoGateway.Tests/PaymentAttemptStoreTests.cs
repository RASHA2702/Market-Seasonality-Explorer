using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

public sealed class PaymentAttemptStoreTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = Fixtures.Start;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly InMemoryPaymentAttemptStore _store = new();

    [Fact]
    public async Task TheDeclinesBeforeAPayment_AreCountedAsTheRuleDefinesThem()
    {
        var at = Start.AddHours(2);
        var card = new PaymentInstrument(PaymentMethod.Card, "Visa ····4242", "Visa", "4242", "IN");
        async Task TryAsync(PaymentInstrument instrument, DateTimeOffset when, string code, bool failedTheBanksCheck = false)
        {
            var attempt = PaymentAttempt.Start(Guid.NewGuid(), Guid.NewGuid(), "client-a", new Money(10_000m, Fixtures.Inr), instrument, when, Window);
            await _store.AddAsync(attempt, None);
            if (failedTheBanksCheck)
            {
                attempt.RequireAuthentication("card_1", ChallengeKind.Otp, 3, when);
                attempt.FailAuthentication(code, when);
            }
            else
            {
                attempt.Decline(code, when);
            }

            await _store.SaveAsync(attempt, None);
        }

        await TryAsync(card, at.AddMinutes(-61), DeclineCodes.DoNotHonor);                      // before the window
        await TryAsync(card, at.AddMinutes(-60), DeclineCodes.DoNotHonor);                      // at its start
        await TryAsync(card, at.AddMinutes(-2), DeclineCodes.AuthenticationFailed, failedTheBanksCheck: true);
        await TryAsync(card, at.AddMinutes(-1), DeclineCodes.CustomerDeclined);                 // the customer said no: not counted
        await TryAsync(card, at, DeclineCodes.InsufficientFunds);                               // at its end
        await TryAsync(card, at.AddSeconds(1), DeclineCodes.DoNotHonor);                        // after it
        await TryAsync(new PaymentInstrument(PaymentMethod.Card, "Mastercard ····4444", "Mastercard", "4444", "IN"), at, DeclineCodes.DoNotHonor);
        var paid = PaymentAttempt.Start(Guid.NewGuid(), Guid.NewGuid(), "client-a", new Money(10_000m, Fixtures.Inr), card, at, Window);
        await _store.AddAsync(paid, None);                                                       // a try that did not end in a decline

        Assert.Equal(3, await _store.CountDeclinesAsync(PaymentMethod.Card, "Visa ····4242", at.AddMinutes(-60), at, None));
        Assert.Equal(0, await _store.CountDeclinesAsync(PaymentMethod.Upi, "Visa ····4242", at.AddMinutes(-60), at, None));
    }

    [Fact]
    public async Task ASavedAttempt_IsFoundAsACopy_NotTheSameObject()
    {
        var attempt = New(Guid.NewGuid(), Start);
        await _store.AddAsync(attempt, None);

        var found = await _store.FindAsync(attempt.AttemptId, None);
        found!.Authorize("rail_1", Start.AddSeconds(1)); // not saved

        Assert.Equal(PaymentAttemptStatus.Started, (await _store.FindAsync(attempt.AttemptId, None))!.Status);
        Assert.Null(await _store.FindAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task EachSave_RaisesTheVersion_AndAStaleCopyCannotOverwriteANewerOne()
    {
        var attempt = New(Guid.NewGuid(), Start);
        await _store.AddAsync(attempt, None);
        var first = (await _store.FindAsync(attempt.AttemptId, None))!;
        var second = (await _store.FindAsync(attempt.AttemptId, None))!;

        first.Authorize("rail_1", Start.AddSeconds(1));
        await _store.SaveAsync(first, None);
        second.Decline(DeclineCodes.DoNotHonor, Start.AddSeconds(2));

        Assert.Equal(2, first.Version);
        await Assert.ThrowsAsync<PaymentAttemptConcurrencyException>(() => _store.SaveAsync(second, None));
        Assert.Equal(PaymentAttemptStatus.Authorized, (await _store.FindAsync(attempt.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task AnOrder_CanHaveSeveralAttempts_ButOnlyOneCaptured()
    {
        var orderId = Guid.NewGuid();
        var declined = New(orderId, Start);
        var paid = New(orderId, Start.AddMinutes(1));
        var secondPayment = New(orderId, Start.AddMinutes(2));
        await _store.AddAsync(declined, None);
        await _store.AddAsync(paid, None);
        await _store.AddAsync(secondPayment, None);
        declined.Decline(DeclineCodes.DoNotHonor, Start.AddSeconds(30));
        await _store.SaveAsync(declined, None);
        paid.Authorize("rail_1", Start.AddMinutes(1));
        paid.Capture("gp_pay_1", Start.AddMinutes(1));
        await _store.SaveAsync(paid, None);
        secondPayment.Authorize("rail_2", Start.AddMinutes(2));
        secondPayment.Capture("gp_pay_2", Start.AddMinutes(2));

        await Assert.ThrowsAsync<PaymentAttemptConcurrencyException>(() => _store.SaveAsync(secondPayment, None));

        Assert.Equal([declined.AttemptId, paid.AttemptId, secondPayment.AttemptId], (await _store.ListForOrderAsync(orderId, None)).Select(attempt => attempt.AttemptId));
        Assert.Equal(paid.AttemptId, (await _store.FindCapturedForOrderAsync(orderId, None))!.AttemptId);
        Assert.Null(await _store.FindCapturedForOrderAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task ARefundedAttempt_IsStillTheOrdersCapturedPayment()
    {
        var attempt = New(Guid.NewGuid(), Start);
        await _store.AddAsync(attempt, None);
        attempt.Authorize("rail_1", Start.AddSeconds(1));
        attempt.Capture("gp_pay_1", Start.AddSeconds(1));
        attempt.Refund("gp_rfd_1", Start.AddHours(1));
        await _store.SaveAsync(attempt, None);

        Assert.Equal(PaymentAttemptStatus.Refunded, (await _store.FindCapturedForOrderAsync(attempt.OrderId, None))!.Status);
    }

    [Fact]
    public async Task AnAttempt_IsAddedOnce()
    {
        var attempt = New(Guid.NewGuid(), Start);
        await _store.AddAsync(attempt, None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.AddAsync(attempt, None));
    }

    [Fact]
    public async Task APaymentIdentifier_BelongsToOneAttemptOnly_AndReuseIsABugNotALostRace()
    {
        var first = await Captured(Start);
        var other = New(Guid.NewGuid(), Start);
        await _store.AddAsync(other, None);
        other.Authorize("rail", Start);
        other.Capture(first.ProviderPaymentId!, Start);

        // Not a PaymentAttemptConcurrencyException: callers handle that one as a lost race, and this is not one.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.SaveAsync(other, None));

        Assert.Equal(PaymentAttemptStatus.Started, (await _store.FindAsync(other.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task ARefundIdentifier_BelongsToOneAttemptOnly_AndReuseIsABugNotALostRace()
    {
        var refunded = await Captured(Start.AddHours(-30), refundedAt: Start.AddHours(1));
        var other = await Captured(Start);
        other.MarkRecordedOnOrder(Start);
        other.Refund(refunded.RefundId!, Start.AddHours(2));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.SaveAsync(other, None));

        Assert.Equal(PaymentAttemptStatus.Captured, (await _store.FindAsync(other.AttemptId, None))!.Status);
    }

    [Fact]
    public async Task CapturedPayments_NotYetOnTheirOrder_AreListedOldestFirst_UntilRecorded()
    {
        var older = await Captured(Start);
        var newer = await Captured(Start.AddMinutes(5));
        var recorded = await Captured(Start.AddMinutes(1));
        recorded.MarkRecordedOnOrder(Start.AddMinutes(2));
        await _store.SaveAsync(recorded, None);
        await _store.AddAsync(New(Guid.NewGuid(), Start), None); // not captured

        var pending = await _store.ListCapturedNotRecordedAsync(10, None);

        Assert.Equal([older.AttemptId, newer.AttemptId], pending.Select(attempt => attempt.AttemptId));
        Assert.Single(await _store.ListCapturedNotRecordedAsync(1, None));
    }

    [Fact]
    public async Task OnlyApprovedPayments_NotYetCaptured_AreListedOldestFirst_ForTheSweep()
    {
        var older = await Authorized(Start);
        var newer = await Authorized(Start.AddMinutes(5));
        await Authorized(Start.AddMinutes(30)); // too recent to be stuck
        await Captured(Start);                  // finished
        await _store.AddAsync(New(Guid.NewGuid(), Start), None); // only started, never approved

        var stuck = await _store.ListStuckAuthorizedAsync(Start.AddMinutes(10), 10, None);

        Assert.Equal([older.AttemptId, newer.AttemptId], stuck.Select(attempt => attempt.AttemptId));
        Assert.Single(await _store.ListStuckAuthorizedAsync(Start.AddMinutes(10), 1, None));

        // Last changed exactly at the cutoff counts as stuck, and a moment later does not.
        Assert.Equal([older.AttemptId], (await _store.ListStuckAuthorizedAsync(Start, 10, None)).Select(attempt => attempt.AttemptId));
        Assert.Empty(await _store.ListStuckAuthorizedAsync(Start.AddTicks(-1), 10, None));
    }

    [Fact]
    public async Task OnlyApprovalsGivenUp_AreListedOldestFirst_ForTheAlertCheck()
    {
        var older = await Lapsed(Start, Start.AddHours(25));
        var newer = await Lapsed(Start.AddHours(1), Start.AddHours(26));
        await Authorized(Start);  // still waiting to be captured
        await Captured(Start);    // finished
        var network = New(Guid.NewGuid(), Start);
        await _store.AddAsync(network, None);
        network.Fail(DeclineCodes.RailUnavailable, Start.AddHours(26)); // a network failure is not an approval given up
        await _store.SaveAsync(network, None);
        var declined = New(Guid.NewGuid(), Start);
        await _store.AddAsync(declined, None);
        declined.Decline(DeclineCodes.DoNotHonor, Start.AddHours(26));
        await _store.SaveAsync(declined, None);

        var lapsed = await _store.ListLapsedAsync(Start, 10, None);

        Assert.Equal([older.AttemptId, newer.AttemptId], lapsed.Select(attempt => attempt.AttemptId));
        Assert.Single(await _store.ListLapsedAsync(Start, 1, None));

        // Given up exactly at the start of the window counts, and a moment later does not.
        Assert.Equal([newer.AttemptId], (await _store.ListLapsedAsync(Start.AddHours(26), 10, None)).Select(attempt => attempt.AttemptId));
        Assert.Empty(await _store.ListLapsedAsync(Start.AddHours(26).AddTicks(1), 10, None));
    }

    [Fact]
    public async Task TheTriesWithACardOrAddress_AreCountedAcrossMerchants_FromTheStartOfTheWindow_ByMethodAndLabel()
    {
        var address = new PaymentInstrument(PaymentMethod.Upi, "a@sandbox");
        await Made("merchant-x", address, 100m, Start);                                                       // a try, still waiting
        await Made("merchant-y", address, 100m, Start.AddMinutes(10), decline: DeclineCodes.DoNotHonor);      // another merchant's, refused
        await Made("merchant-x", address, 100m, Start.AddMinutes(20), failAuthentication: true);              // its authentication failed
        await Made("merchant-x", new PaymentInstrument(PaymentMethod.Upi, "b@sandbox"), 100m, Start);          // another address
        await Made("merchant-x", new PaymentInstrument(PaymentMethod.Card, "a@sandbox"), 100m, Start);         // the same label, but a card
        await Made("merchant-x", address, 100m, Start.AddHours(-1));                                          // before the window

        Assert.Equal(new InstrumentActivity(3, 2), await _store.GetInstrumentActivityAsync(PaymentMethod.Upi, "a@sandbox", Start, None));

        // The window includes its start, and nothing earlier.
        Assert.Equal(new InstrumentActivity(2, 2), await _store.GetInstrumentActivityAsync(PaymentMethod.Upi, "a@sandbox", Start.AddMinutes(10), None));
        Assert.Equal(new InstrumentActivity(1, 1), await _store.GetInstrumentActivityAsync(PaymentMethod.Upi, "a@sandbox", Start.AddMinutes(10).AddTicks(1), None));
        Assert.Equal(new InstrumentActivity(0, 0), await _store.GetInstrumentActivityAsync(PaymentMethod.Upi, "a@sandbox", Start.AddMinutes(21), None));
        Assert.Equal(new InstrumentActivity(0, 0), await _store.GetInstrumentActivityAsync(PaymentMethod.Upi, "nobody@sandbox", Start.AddDays(-9), None));
    }

    [Fact]
    public async Task AMerchantsActivity_CountsItsOwnTries_AndWhatIsTakenOrInProgress_InOneCurrency()
    {
        var upi = new PaymentInstrument(PaymentMethod.Upi, "a@sandbox");
        await Made("merchant-x", upi, 10_000m, Start, finish: "captured");
        await Made("merchant-x", upi, 5_000m, Start.AddHours(1), finish: "authorized");
        await Made("merchant-x", upi, 2_000m, Start.AddHours(2), finish: "awaiting");
        await Made("merchant-x", upi, 400m, Start.AddHours(2), finish: "started");                            // saved, the network not yet answered: in progress
        await Made("merchant-x", upi, 7_000m, Start.AddHours(3), decline: DeclineCodes.DoNotHonor);          // never taken
        await Made("merchant-x", upi, 1_000m, Start.AddHours(3), finish: "refunded");                        // taken and given back
        await Made("merchant-x", upi, 900m, Start.AddHours(3), finish: "expired");
        await Made("merchant-x", upi, 800m, Start.AddHours(3), finish: "failed");
        await Made("merchant-x", upi, 3_000m, Start.AddHours(-25), finish: "captured");                      // a day and an hour before
        await Made("merchant-x", upi, 100m, Start.AddHours(3), finish: "captured", currency: Fixtures.Usd);  // another currency
        await Made("merchant-y", upi, 50_000m, Start.AddHours(3), finish: "captured");                       // another merchant

        // The day counts what is captured, approved, waiting for the bank or not yet answered, in the asked currency:
        // 10,000 + 5,000 + 2,000 + 400.
        Assert.Equal(new MerchantActivity(9, 17_400m), await _store.GetMerchantActivityAsync("merchant-x", Fixtures.Inr.Id, Start, Start, None));

        // The two windows are separate: a short one for tries, a long one for the day.
        Assert.Equal(new MerchantActivity(5, 20_400m), await _store.GetMerchantActivityAsync("merchant-x", Fixtures.Inr.Id, Start.AddHours(2).AddMinutes(30), Start.AddHours(-26), None));

        // Created exactly at the start of a window counts, and a moment earlier does not.
        Assert.Equal(new MerchantActivity(8, 7_400m), await _store.GetMerchantActivityAsync("merchant-x", Fixtures.Inr.Id, Start.AddHours(1), Start.AddHours(1), None));
        Assert.Equal(new MerchantActivity(7, 2_400m), await _store.GetMerchantActivityAsync("merchant-x", Fixtures.Inr.Id, Start.AddHours(1).AddTicks(1), Start.AddHours(1).AddTicks(1), None));
        Assert.Equal(new MerchantActivity(0, 0m), await _store.GetMerchantActivityAsync("merchant-x", Fixtures.Inr.Id, Start.AddDays(2), Start.AddDays(2), None));
        Assert.Equal(new MerchantActivity(0, 0m), await _store.GetMerchantActivityAsync("nobody", Fixtures.Inr.Id, Start.AddDays(-9), Start.AddDays(-9), None));
    }

    [Fact]
    public async Task OnlyPendingAttempts_PastTheirTimeLimit_AreListedForExpiry()
    {
        var late = New(Guid.NewGuid(), Start);
        var later = New(Guid.NewGuid(), Start.AddMinutes(1));
        var notYet = New(Guid.NewGuid(), Start.AddMinutes(20));
        var captured = await Captured(Start);
        await _store.AddAsync(late, None);
        await _store.AddAsync(later, None);
        await _store.AddAsync(notYet, None);

        var due = await _store.ListPendingExpiredAsync(Start.AddMinutes(12), 10, None);

        Assert.Equal([late.AttemptId, later.AttemptId], due.Select(attempt => attempt.AttemptId));
        Assert.DoesNotContain(captured.AttemptId, due.Select(attempt => attempt.AttemptId));
        Assert.Single(await _store.ListPendingExpiredAsync(Start.AddMinutes(12), 1, None));

        // Due exactly at its time limit, and not a moment before.
        Assert.Equal([late.AttemptId], (await _store.ListPendingExpiredAsync(late.ExpiresAt, 10, None)).Select(attempt => attempt.AttemptId));
        Assert.Empty(await _store.ListPendingExpiredAsync(late.ExpiresAt.AddTicks(-1), 10, None));
    }

    [Fact]
    public async Task TheDailyReport_ListsWhatWasCapturedOrRefundedInTheWindow()
    {
        var inWindow = await Captured(Start.AddHours(1));
        var before = await Captured(Start.AddHours(-30));
        var refundedInWindow = await Captured(Start.AddHours(-30), refundedAt: Start.AddHours(2));
        var refundedAfter = await Captured(Start.AddHours(-30), refundedAt: Start.AddHours(30));
        var atTheStart = await Captured(Start);
        var atTheEnd = await Captured(Start.AddDays(1));

        var settled = await _store.ListSettledBetweenAsync(Start, Start.AddDays(1), None);

        // A window includes its start and excludes its end, so a payment is in exactly one day's report.
        Assert.Equal(
            new[] { inWindow.AttemptId, refundedInWindow.AttemptId, atTheStart.AttemptId }.Order(),
            settled.Select(attempt => attempt.AttemptId).Order());
        Assert.DoesNotContain(before.AttemptId, settled.Select(attempt => attempt.AttemptId));
        Assert.DoesNotContain(refundedAfter.AttemptId, settled.Select(attempt => attempt.AttemptId));
        Assert.DoesNotContain(atTheEnd.AttemptId, settled.Select(attempt => attempt.AttemptId));
    }

    [Fact]
    public async Task ABankTransfer_IsFoundByItsAccount_AsACopy_AndOnlyByThatAccount()
    {
        var transfer = await Transfer("9200000000000001");
        await Transfer("9200000000000002");

        var found = (await _store.FindBankTransferByAccountAsync("9200000000000001", None))!;
        found.Authorize("9200000000000001", Start.AddSeconds(1)); // not saved

        Assert.Equal((transfer.AttemptId, PaymentMethod.BankTransfer, PaymentAttemptStatus.AwaitingAuthentication), (found.AttemptId, found.Method, (await _store.FindAsync(transfer.AttemptId, None))!.Status));
        Assert.Null(await _store.FindBankTransferByAccountAsync("9200000000000003", None));
        Assert.Null(await _store.FindBankTransferByAccountAsync("920000000000000", None));      // an account is matched whole, never by a part of it
        Assert.Null(await _store.FindBankTransferByAccountAsync(" 9200000000000001", None));
    }

    [Fact]
    public async Task AnAttemptOfAnotherKind_IsNeverFoundAsABankTransfer_EvenWithTheSameReference()
    {
        var upi = New(Guid.NewGuid(), Start);
        await _store.AddAsync(upi, None);
        upi.RequireAuthentication("9200000000000001", ChallengeKind.UpiApproval, 3, Start);
        await _store.SaveAsync(upi, None);

        Assert.Null(await _store.FindBankTransferByAccountAsync("9200000000000001", None));
        _ = await Transfer("9200000000000001"); // the same reference on a UPI attempt does not stand in the way of a transfer's account
        Assert.NotNull(await _store.FindBankTransferByAccountAsync("9200000000000001", None));
    }

    [Fact]
    public async Task AnAccount_IsMadeForOneBankTransferOnly_AsInTheDatabase()
    {
        await Transfer("9200000000000001");
        var second = PaymentAttempt.Start(
            Guid.NewGuid(), Guid.NewGuid(), Fixtures.ClientId, new Money(10_000m, Fixtures.Inr), new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"), Start, Window);
        await _store.AddAsync(second, None);
        second.RequireAuthentication("9200000000000001", ChallengeKind.BankTransfer, 3, Start);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => _store.SaveAsync(second, None));

        Assert.Contains("bank account", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(PaymentAttemptStatus.Started, (await _store.FindAsync(second.AttemptId, None))!.Status);   // the refused save changed nothing
        var third = await Transfer("9200000000000002");                                                       // another account is fine
        Assert.Equal(third.AttemptId, (await _store.FindBankTransferByAccountAsync("9200000000000002", None))!.AttemptId);
        Assert.NotEqual(second.AttemptId, (await _store.FindBankTransferByAccountAsync("9200000000000001", None))!.AttemptId);
    }

    private async Task<PaymentAttempt> Transfer(string account)
    {
        var attempt = PaymentAttempt.Start(
            Guid.NewGuid(), Guid.NewGuid(), Fixtures.ClientId, new Money(10_000m, Fixtures.Inr), new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"), Start, Window);
        await _store.AddAsync(attempt, None);
        attempt.RequireAuthentication(account, ChallengeKind.BankTransfer, 3, Start);
        await _store.SaveAsync(attempt, None);
        return attempt;
    }

    private static PaymentAttempt New(Guid orderId, DateTimeOffset at) =>
        PaymentAttempt.Start(
            Guid.NewGuid(), orderId, Fixtures.ClientId, new Money(10_000m, Fixtures.Inr),
            new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"), at, Window);

    /// <summary>An attempt of any merchant with any instrument, taken to the state asked for.</summary>
    private async Task<PaymentAttempt> Made(
        string clientId,
        PaymentInstrument instrument,
        decimal amount,
        DateTimeOffset at,
        string? decline = null,
        bool failAuthentication = false,
        string? finish = null,
        Asset? currency = null)
    {
        var attempt = PaymentAttempt.Start(Guid.NewGuid(), Guid.NewGuid(), clientId, new Money(amount, currency ?? Fixtures.Inr), instrument, at, Window);
        await _store.AddAsync(attempt, None);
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
                    attempt.Capture($"gp_pay_{attempt.AttemptId:N}", at);
                    if (finish == "refunded")
                    {
                        attempt.MarkRecordedOnOrder(at);
                        attempt.Refund($"gp_rfd_{attempt.AttemptId:N}", at);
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

        await _store.SaveAsync(attempt, None);
        return attempt;
    }

    private async Task<PaymentAttempt> Authorized(DateTimeOffset at)
    {
        var attempt = New(Guid.NewGuid(), at);
        await _store.AddAsync(attempt, None);
        attempt.Authorize("rail", at);
        await _store.SaveAsync(attempt, None);
        return attempt;
    }

    /// <summary>An approval the gateway gave up on, as the sweep does after the lapse time.</summary>
    private async Task<PaymentAttempt> Lapsed(DateTimeOffset approvedAt, DateTimeOffset givenUpAt)
    {
        var attempt = New(Guid.NewGuid(), approvedAt);
        await _store.AddAsync(attempt, None);
        attempt.Authorize("rail", approvedAt);
        attempt.Fail(DeclineCodes.AuthorizationLapsed, givenUpAt);
        await _store.SaveAsync(attempt, None);
        return attempt;
    }

    private async Task<PaymentAttempt> Captured(DateTimeOffset capturedAt, DateTimeOffset? refundedAt = null)
    {
        var attempt = New(Guid.NewGuid(), capturedAt);
        await _store.AddAsync(attempt, None);
        attempt.Authorize("rail", capturedAt);
        attempt.Capture($"gp_pay_{attempt.AttemptId:N}", capturedAt);
        if (refundedAt is { } refunded)
        {
            attempt.MarkRecordedOnOrder(capturedAt);
            attempt.Refund($"gp_rfd_{attempt.AttemptId:N}", refunded);
        }

        await _store.SaveAsync(attempt, None);
        return attempt;
    }
}
