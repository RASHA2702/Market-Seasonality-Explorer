using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The in-memory credit store keeps the promises the database keeps: a credit the bank reports twice is stored once, a change is saved with its
/// journal entries or not at all and only over the version it was made from, one credit pays a payment, and lists come in a fixed order with
/// windows that end just before their end.
/// </summary>
public sealed class InMemoryBankCreditStoreTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset At = Fixtures.Start.AddMinutes(5);
    private readonly InMemoryLedgerStore _ledger = new();
    private readonly InMemoryBankCreditStore _store;

    public InMemoryBankCreditStoreTests() => _store = new InMemoryBankCreditStore(_ledger);

    [Fact]
    public async Task ACredit_IsStoredOnce_AsACopyAtVersionOne()
    {
        var credit = NewCredit();

        var added = await _store.AddIfNewAsync(credit, None);

        Assert.True(added.IsNew);
        Assert.Equal((1, 1), (credit.Version, added.Credit.Version));
        Assert.NotSame(credit, added.Credit);
        var stored = (await _store.FindAsync(credit.CreditId, None))!;
        Assert.NotSame(added.Credit, stored);
        Assert.Equal((credit.BankCreditId, credit.AccountNumber, credit.Amount, credit.Status, credit.ReceivedAt), (stored.BankCreditId, stored.AccountNumber, stored.Amount, stored.Status, stored.ReceivedAt));
        Assert.Equal(credit.CreditId, (await _store.FindByBankIdAsync(credit.BankCreditId, None))!.CreditId);
        Assert.Null(await _store.FindAsync(Guid.NewGuid(), None));
        Assert.Null(await _store.FindByBankIdAsync("BANK-NOPE", None));
        Assert.Empty(await _ledger.ListAsync(null, None)); // a credit that has only been received books nothing
    }

    [Fact]
    public async Task ACreditTheBankReportsAgain_IsNotStoredAgain_AndTheOneStoredEarlierComesBackAsItNowStands()
    {
        var first = NewCredit(bankId: "BANK-7", amount: 10_000m);
        await _store.AddIfNewAsync(first, None);
        var held = (await _store.FindAsync(first.CreditId, None))!;
        held.Hold(BankCreditReturnReasons.UnknownReference, null, At.AddMinutes(1));
        await _store.SaveAsync(held, [BankCreditPostings.Held(held, "gateway-processor", At.AddMinutes(1))], None);

        // The feed delivers it again, as it may, even with another gateway identifier and other details: the bank's identifier is what counts.
        var again = NewCredit(bankId: "BANK-7", amount: 20_000m);
        var added = await _store.AddIfNewAsync(again, None);

        Assert.False(added.IsNew);
        Assert.Equal((first.CreditId, BankCreditStatus.ToReturn, 2, Inr(10_000m)), (added.Credit.CreditId, added.Credit.Status, added.Credit.Version, added.Credit.Amount));
        Assert.Null(await _store.FindAsync(again.CreditId, None));
        Assert.Equal([first.CreditId], (await _store.ListByStatusAsync(BankCreditStatus.ToReturn, 10, None)).Select(credit => credit.CreditId));
        Assert.Single(await _ledger.ListAsync(null, None)); // and nothing more was booked
    }

    [Fact]
    public async Task TheBanksIdentifier_IsToTheLetter_SoOneInOtherCaseIsAnotherCredit()
    {
        var upper = NewCredit(bankId: "BANK-A");
        var lower = NewCredit(bankId: "bank-a");

        Assert.True((await _store.AddIfNewAsync(upper, None)).IsNew);
        Assert.True((await _store.AddIfNewAsync(lower, None)).IsNew);

        Assert.Equal(upper.CreditId, (await _store.FindByBankIdAsync("BANK-A", None))!.CreditId);
        Assert.Equal(lower.CreditId, (await _store.FindByBankIdAsync("bank-a", None))!.CreditId);
        Assert.Null(await _store.FindByBankIdAsync("Bank-A", None));
    }

    [Fact]
    public async Task WhatIsStored_IsNotTheCreditTheCallerKeepsHolding()
    {
        var credit = NewCredit();
        await _store.AddIfNewAsync(credit, None);
        credit.Hold(BankCreditReturnReasons.UnknownReference, null, At); // changed here, never saved

        Assert.Equal(BankCreditStatus.Received, (await _store.FindAsync(credit.CreditId, None))!.Status);

        var loaded = (await _store.FindAsync(credit.CreditId, None))!;
        loaded.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        await _store.SaveAsync(loaded, [BankCreditPostings.Held(loaded, "gateway-processor", At)], None);
        loaded.MarkReturned("RET-1", At, At); // changed here, never saved

        Assert.Equal(BankCreditStatus.ToReturn, (await _store.FindAsync(credit.CreditId, None))!.Status);
    }

    [Fact]
    public async Task TheGatewaysIdentifier_IsNeverUsedForTwoCredits()
    {
        var credit = NewCredit(bankId: "BANK-1");
        await _store.AddIfNewAsync(credit, None);
        var reused = BankCredit.Receive(credit.CreditId, "BANK-2", "1000000000000002", Inr(1m), TransferNetwork.Imps, null, At, At);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.AddIfNewAsync(reused, None));

        Assert.Null(await _store.FindByBankIdAsync("BANK-2", None));
    }

    [Fact]
    public async Task AChange_IsSavedWithItsEntries_AsACopy_AndTheVersionGoesUp()
    {
        var credit = NewCredit();
        await _store.AddIfNewAsync(credit, None);
        var loaded = (await _store.FindAsync(credit.CreditId, None))!;
        loaded.Hold(BankCreditReturnReasons.WrongAmount, TransferAttempt(), At.AddMinutes(1));

        await _store.SaveAsync(loaded, [BankCreditPostings.Held(loaded, "gateway-processor", At.AddMinutes(1))], None);

        Assert.Equal(2, loaded.Version);
        var stored = (await _store.FindAsync(credit.CreditId, None))!;
        Assert.NotSame(loaded, stored);
        Assert.Equal((BankCreditStatus.ToReturn, "WRONG_AMOUNT", loaded.AttemptId, 2, 2), (stored.Status, stored.ReturnReason, stored.AttemptId, stored.Version, stored.Events.Count));
        Assert.Equal([EntryKinds.BankCreditHeld], (await _ledger.ListAsync(null, None)).Select(entry => entry.Kind));
        Assert.Equal(credit.CreditId, (await _ledger.ListAsync(null, None)).Single().OrderId); // the entry belongs to the credit

        loaded.MarkReturned("RET-1", At.AddHours(1), At.AddHours(1));
        await _store.SaveAsync(loaded, [BankCreditPostings.Returned(loaded, "gateway-processor", At.AddHours(1))], None);

        Assert.Equal(3, loaded.Version);
        Assert.Equal(("RET-1", BankCreditStatus.Returned, 3), (loaded.ReturnReference, (await _store.FindAsync(credit.CreditId, None))!.Status, (await _store.FindAsync(credit.CreditId, None))!.Version));
        Assert.Equal([EntryKinds.BankCreditHeld, EntryKinds.BankCreditReturned], (await _ledger.ListAsync(null, None)).Select(entry => entry.Kind));
    }

    [Fact]
    public async Task AChangeMadeOverAVersionThatIsGone_IsRefused_AndBooksNothing()
    {
        var credit = NewCredit();
        await _store.AddIfNewAsync(credit, None);
        var first = (await _store.FindAsync(credit.CreditId, None))!;
        var second = (await _store.FindAsync(credit.CreditId, None))!;
        first.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        await _store.SaveAsync(first, [BankCreditPostings.Held(first, "gateway-processor", At)], None);

        second.Hold(BankCreditReturnReasons.LateOrClosed, TransferAttempt(), At);
        await Assert.ThrowsAsync<BankCreditConcurrencyException>(
            () => _store.SaveAsync(second, [BankCreditPostings.Held(second, "gateway-processor", At)], None));

        var stored = (await _store.FindAsync(credit.CreditId, None))!;
        Assert.Equal(("UNKNOWN_REFERENCE", 2), (stored.ReturnReason, stored.Version));
        Assert.Single(await _ledger.ListAsync(null, None)); // the refused change's entry was not booked
        Assert.Equal(1, second.Version); // and the copy that lost still carries the version it was made from

        var unknown = NewCredit(bankId: "BANK-NEVER-STORED");
        unknown.Version = 1;
        unknown.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        await Assert.ThrowsAsync<BankCreditConcurrencyException>(() => _store.SaveAsync(unknown, [], None)); // a credit that is not stored cannot be saved
    }

    [Fact]
    public async Task OneCreditPaysAPayment_FromTheMomentItIsMatched_AndASecondIsAProgrammingError()
    {
        var payment = TransferAttempt();
        var first = await StoredAsync(NewCredit(bankId: "BANK-1"));
        var second = await StoredAsync(NewCredit(bankId: "BANK-2"));
        first.Match(payment, At);
        await _store.SaveAsync(first, [], None);

        second.Match(payment, At);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.SaveAsync(second, [], None));
        Assert.Equal(BankCreditStatus.Received, (await _store.FindAsync(second.CreditId, None))!.Status); // refused, so not stored

        first.Apply(At.AddSeconds(1));
        await _store.SaveAsync(first, [], None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.SaveAsync(second, [], None)); // still, once applied
    }

    [Fact]
    public async Task ACreditHeldForAPayment_DoesNotBlockTheCreditThatPaysIt()
    {
        var payment = TransferAttempt();
        var late = await StoredAsync(NewCredit(bankId: "BANK-1", amount: 9_000m));
        var exact = await StoredAsync(NewCredit(bankId: "BANK-2"));

        late.Hold(BankCreditReturnReasons.WrongAmount, payment, At);
        await _store.SaveAsync(late, [BankCreditPostings.Held(late, "gateway-processor", At)], None);
        exact.Match(payment, At);
        await _store.SaveAsync(exact, [], None);

        Assert.Equal(BankCreditStatus.ToReturn, (await _store.FindAsync(late.CreditId, None))!.Status);
        Assert.Equal(BankCreditStatus.Matched, (await _store.FindAsync(exact.CreditId, None))!.Status);
    }

    [Fact]
    public async Task TheCreditMatchedToAPayment_IsFoundWhileItsPaymentIsBeingCompleted_AndNotAfter()
    {
        var payment = TransferAttempt();
        var credit = await StoredAsync(NewCredit());
        Assert.Null(await _store.FindMatchedForAttemptAsync(payment.AttemptId, None));

        credit.Match(payment, At);
        await _store.SaveAsync(credit, [], None);
        Assert.Equal(credit.CreditId, (await _store.FindMatchedForAttemptAsync(payment.AttemptId, None))!.CreditId);
        Assert.Null(await _store.FindMatchedForAttemptAsync(Guid.NewGuid(), None));

        credit.Apply(At.AddSeconds(1));
        await _store.SaveAsync(credit, [], None);
        Assert.Null(await _store.FindMatchedForAttemptAsync(payment.AttemptId, None)); // the payment was taken: nothing is left to complete
    }

    [Fact]
    public async Task CreditsInAStatus_AreListedOldestFirst_UpToTheLimit_AndTheOldestIsTheOneTheBankReceivedFirst()
    {
        // Their identifiers run the other way to their times, so a list that went by identifier would show it.
        var third = NewCredit(bankId: "BANK-3", receivedAt: At.AddMinutes(3), creditId: new Guid("00000000-0000-0000-0000-0000000000a1"));
        var first = NewCredit(bankId: "BANK-1", receivedAt: At.AddMinutes(1), creditId: new Guid("00000000-0000-0000-0000-0000000000a3"));
        var second = NewCredit(bankId: "BANK-2", receivedAt: At.AddMinutes(2), creditId: new Guid("00000000-0000-0000-0000-0000000000a2"));
        foreach (var credit in new[] { third, first, second })
        {
            await _store.AddIfNewAsync(credit, None);
        }

        Assert.Equal([first.CreditId, second.CreditId, third.CreditId], Ids(await _store.ListByStatusAsync(BankCreditStatus.Received, 10, None)));
        Assert.Equal([first.CreditId, second.CreditId], Ids(await _store.ListByStatusAsync(BankCreditStatus.Received, 2, None)));
        Assert.Empty(await _store.ListByStatusAsync(BankCreditStatus.Matched, 10, None));

        // Credits received at the same moment come in the order of their identifiers, so the same ones are listed each time: here the one stored
        // first has the later identifier.
        var later = NewCredit(bankId: "BANK-4", receivedAt: At, creditId: new Guid("00000000-0000-0000-0000-000000000002"));
        var earlier = NewCredit(bankId: "BANK-5", receivedAt: At, creditId: new Guid("00000000-0000-0000-0000-000000000001"));
        await _store.AddIfNewAsync(later, None);
        await _store.AddIfNewAsync(earlier, None);

        Assert.Equal([earlier.CreditId, later.CreditId], Ids(await _store.ListByStatusAsync(BankCreditStatus.Received, 2, None)));
    }

    [Fact]
    public async Task MoneyHeldForWantOfAPayment_IsOnTheDayItArrivedAt_AndMoneySentBack_OnTheDayItWent()
    {
        var day = Fixtures.Start;
        var end = day.AddDays(1);
        var arrivedLate = await StoredAsync(NewCredit(bankId: "BANK-A", receivedAt: end.AddTicks(-1)));
        var arrivedNextDay = await StoredAsync(NewCredit(bankId: "BANK-B", receivedAt: end));
        var paid = await StoredAsync(NewCredit(bankId: "BANK-C", receivedAt: day.AddHours(1)));
        await StoredAsync(NewCredit(bankId: "BANK-D", receivedAt: day.AddHours(2))); // received and not decided: neither held nor sent back

        arrivedLate.Hold(BankCreditReturnReasons.UnknownReference, null, end.AddHours(1));
        arrivedNextDay.Hold(BankCreditReturnReasons.UnknownReference, null, end.AddHours(1));
        paid.Match(TransferAttempt(), end);
        await _store.SaveAsync(arrivedLate, [], None);
        await _store.SaveAsync(arrivedNextDay, [], None);
        await _store.SaveAsync(paid, [], None);

        // Received on the day it arrived by the bank's clock, whatever became of it, the earliest first.
        Assert.Equal(["BANK-C", "BANK-D", "BANK-A"], (await _store.ListReceivedBetweenAsync(day, end, None)).Select(credit => credit.BankCreditId));
        Assert.Equal(["BANK-B"], (await _store.ListReceivedBetweenAsync(end, end.AddDays(1), None)).Select(credit => credit.BankCreditId));
        Assert.Empty(await _store.ListReceivedBetweenAsync(day.AddDays(-1), day, None));

        // Held on the day the money arrived by the bank's clock: not the day the gateway got round to deciding it, and not money that paid a payment.
        Assert.Equal([arrivedLate.CreditId], Ids(await _store.ListHeldBetweenAsync(day, end, None)));
        Assert.Equal([arrivedNextDay.CreditId], Ids(await _store.ListHeldBetweenAsync(end, end.AddDays(1), None)));

        arrivedLate.MarkReturned("RET-1", end.AddTicks(-1), end.AddHours(2));
        arrivedNextDay.MarkReturned("RET-2", end, end.AddHours(2));
        await _store.SaveAsync(arrivedLate, [], None);
        await _store.SaveAsync(arrivedNextDay, [], None);

        Assert.Equal([arrivedLate.CreditId], Ids(await _store.ListReturnedBetweenAsync(day, end, None)));
        Assert.Equal([arrivedNextDay.CreditId], Ids(await _store.ListReturnedBetweenAsync(end, end.AddDays(1), None)));
        Assert.Equal([arrivedLate.CreditId], Ids(await _store.ListHeldBetweenAsync(day, end, None))); // sent back, it was still held on its day
        Assert.Empty(await _store.ListReturnedBetweenAsync(day.AddDays(-1), day, None));
    }

    [Fact]
    public async Task UnfinishedCredits_AreListedWhateverStepTheyAreAt_TheOneThatArrivedFirstFirst_UpToTheLimit_AndNeverFinishedOnes()
    {
        // Identifiers run the other way to times, so a list that went by identifier would show it.
        var received = await StoredAsync(NewCredit(bankId: "BANK-1", receivedAt: At.AddMinutes(3), creditId: new Guid("00000000-0000-0000-0000-0000000000a1")));
        var matched = await StoredAsync(NewCredit(bankId: "BANK-2", receivedAt: At.AddMinutes(1), creditId: new Guid("00000000-0000-0000-0000-0000000000a3")));
        var toReturn = await StoredAsync(NewCredit(bankId: "BANK-3", receivedAt: At.AddMinutes(2), creditId: new Guid("00000000-0000-0000-0000-0000000000a2")));
        var applied = await StoredAsync(NewCredit(bankId: "BANK-4", receivedAt: At));
        var returned = await StoredAsync(NewCredit(bankId: "BANK-5", receivedAt: At));
        matched.Match(TransferAttempt(), At);
        toReturn.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        applied.Match(TransferAttempt(), At);
        returned.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        foreach (var credit in new[] { matched, toReturn, applied, returned })
        {
            await _store.SaveAsync(credit, [], None);
        }

        applied.Apply(At);
        returned.MarkReturned("RET-1", At, At);
        await _store.SaveAsync(applied, [], None);
        await _store.SaveAsync(returned, [], None);

        Assert.Equal([matched.CreditId, toReturn.CreditId, received.CreditId], Ids(await _store.ListUnfinishedAsync(10, None)));
        Assert.Equal([matched.CreditId, toReturn.CreditId], Ids(await _store.ListUnfinishedAsync(2, None)));
        (await _store.ListUnfinishedAsync(10, None))[0].Apply(At); // a copy, so this changes nothing stored
        Assert.Equal(BankCreditStatus.Matched, (await _store.FindAsync(matched.CreditId, None))!.Status);
    }

    [Fact]
    public async Task MoneySentBack_IsListedTheOneSentBackLastFirst_UpToTheLimit()
    {
        // Sent back in another order than received, and two at the same moment: those come in the order of their identifiers, last first.
        var first = await StoredAsync(NewCredit(bankId: "BANK-1", receivedAt: At.AddMinutes(9)));
        var last = await StoredAsync(NewCredit(bankId: "BANK-2", receivedAt: At));
        var tiedLower = await StoredAsync(NewCredit(bankId: "BANK-3", receivedAt: At, creditId: new Guid("00000000-0000-0000-0000-000000000001")));
        var tiedHigher = await StoredAsync(NewCredit(bankId: "BANK-4", receivedAt: At, creditId: new Guid("00000000-0000-0000-0000-000000000002")));
        var held = await StoredAsync(NewCredit(bankId: "BANK-5"));
        foreach (var credit in new[] { first, last, tiedLower, tiedHigher, held })
        {
            credit.Hold(BankCreditReturnReasons.UnknownReference, null, At);
            await _store.SaveAsync(credit, [], None);
        }

        var moments = new[] { (first, 1), (tiedHigher, 2), (tiedLower, 2), (last, 3) };
        foreach (var (credit, minute) in moments)
        {
            credit.MarkReturned($"RET-{credit.BankCreditId}", At.AddMinutes(minute), At.AddMinutes(10));
            await _store.SaveAsync(credit, [], None);
        }

        Assert.Equal([last.CreditId, tiedHigher.CreditId, tiedLower.CreditId, first.CreditId], Ids(await _store.ListLatestReturnedAsync(10, None)));
        Assert.Equal([last.CreditId, tiedHigher.CreditId], Ids(await _store.ListLatestReturnedAsync(2, None)));
        Assert.Equal(BankCreditStatus.ToReturn, (await _store.FindAsync(held.CreditId, None))!.Status); // not sent back, so not listed
    }

    [Fact]
    public async Task AFoundCredit_IsACopy_SoChangingItChangesNothingStored()
    {
        var credit = NewCredit();
        await _store.AddIfNewAsync(credit, None);
        var found = (await _store.FindAsync(credit.CreditId, None))!;
        var byBankId = (await _store.FindByBankIdAsync(credit.BankCreditId, None))!;
        var listed = (await _store.ListByStatusAsync(BankCreditStatus.Received, 10, None)).Single();

        found.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        byBankId.Hold(BankCreditReturnReasons.UnknownReference, null, At);
        listed.Hold(BankCreditReturnReasons.UnknownReference, null, At);

        Assert.Equal(BankCreditStatus.Received, (await _store.FindAsync(credit.CreditId, None))!.Status);
        Assert.Single((await _store.FindAsync(credit.CreditId, None))!.Events);
    }

    [Fact]
    public async Task TheStore_NeedsWhatItIsGiven()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.AddIfNewAsync(null!, None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.SaveAsync(null!, [], None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _store.SaveAsync(NewCredit(), null!, None));
    }

    // --------------------------------------------------------------------------------------------------------------------

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static BankCredit NewCredit(
        string bankId = "BANK-1", decimal amount = 10_000m, DateTimeOffset? receivedAt = null, string account = "1000000000000001", Guid? creditId = null) =>
        BankCredit.Receive(creditId ?? Guid.NewGuid(), bankId, account, Inr(amount), TransferNetwork.Imps, "A Sender xxxx1234", receivedAt ?? At, At.AddSeconds(5));

    private static PaymentAttempt TransferAttempt() => BankCreditTests.TransferAttempt();

    private async Task<BankCredit> StoredAsync(BankCredit credit)
    {
        await _store.AddIfNewAsync(credit, None);
        return (await _store.FindAsync(credit.CreditId, None))!;
    }

    private static List<Guid> Ids(IEnumerable<BankCredit> credits) => [.. credits.Select(credit => credit.CreditId)];
}
