using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using static FiatCryptoGateway.Tests.TestPeople;

namespace FiatCryptoGateway.Tests;

/// <summary>Somebody with a wallet: the papers they send, what staff decide about them, freezing, and when their money may move.</summary>
public sealed class WalletHolderTests
{
    private const string Why = "Saw both papers";

    [Fact]
    public void WhoeverSignsUp_IsKnownOnlyByTheirAddress_AndTheirMoneyWaitsForTheirPapers()
    {
        var walletId = Guid.NewGuid();
        var maya = WalletHolder.SignUp(walletId, "maya@example.com", "a hash", At);

        Assert.Equal(new WalletSignIn(walletId, "maya@example.com", "a hash", SignOuts: 0), maya.SignIn);
        Assert.Equal((walletId, At, 0), (maya.WalletId, maya.SignedUpAt, maya.Version));
        Assert.Empty(maya.Papers);
        Assert.Null(maya.LatestPapers);
        Assert.Equal([new WalletHolderAction(1, WalletHolderActionKind.SignedUp, null, null, null, At)], maya.History);
        Assert.Equal(new WalletStanding(null, null, null, MoneyMayGoBack: false), maya.Standing);
        Assert.Equal("PAPERS_NOT_APPROVED", maya.Standing.WhyMoneyStands(At)?.Code);
        Assert.Throws<ArgumentException>(() => WalletHolder.SignUp(walletId, " ", "a hash", At));
        Assert.Throws<ArgumentException>(() => WalletHolder.SignUp(walletId, "maya@example.com", " ", At));
    }

    [Fact]
    public void PapersWaitForStaff_AndOnlyTheEndOfTheirNumbersIsKept()
    {
        var maya = Maya();
        var checkId = Guid.NewGuid();
        var sent = maya.SendPapers(
            checkId, Passport, Visa, Report(findings: [PersonFinding.OnSanctionsList, PersonFinding.HoldsPublicOffice, PersonFinding.OnSanctionsList]), At);

        Assert.Equal(
            (checkId, PersonCheckStatus.UnderReview, "XXXX2341", "XXXX0030", "a-company", "check-1", "person-maya", "Maya Testperson", "UTO", Today.AddDays(30), At, At),
            (sent.CheckId, sent.Status, sent.Passport, sent.Visa, sent.Provider, sent.Reference, sent.PersonReference, sent.Name, sent.Nationality, sent.VisaUntil, sent.SentAt, sent.Since));
        Assert.Equal([PersonFinding.HoldsPublicOffice, PersonFinding.OnSanctionsList], sent.Findings);
        Assert.Same(sent, maya.LatestPapers);
        Assert.Same(sent, Assert.Single(maya.Papers));
        Assert.Equal(new WalletHolderAction(2, WalletHolderActionKind.PapersSent, null, null, checkId, At), maya.History[^1]);
        Assert.Null(maya.Standing.ApprovedUntil);
        AssertRefused("PAPERS_UNDER_REVIEW", () => maya.EnsureCanSendPapers(At.AddDays(100)));
        AssertRefused("PAPERS_UNDER_REVIEW", () => maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At));
        Assert.Single(maya.Papers);
    }

    [Fact]
    public void WhenStaffApprove_MoneyMovesUntilTheVisaEnds()
    {
        var maya = Maya();
        var sent = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At);
        var later = At.AddHours(3);

        maya.ApprovePapers(sent.CheckId, "asha", Why, later);

        Assert.Equal(sent with { Status = PersonCheckStatus.Approved, Since = later }, Assert.Single(maya.Papers));
        Assert.Equal(new WalletHolderAction(3, WalletHolderActionKind.PapersApproved, "asha", Why, sent.CheckId, later), maya.History[^1]);
        Assert.Equal(new WalletStanding(Today.AddDays(30), null, null, MoneyMayGoBack: true), maya.Standing);

        // The last day ends at midnight in India, which is half past six in the evening in Greenwich.
        var midnight = new DateTimeOffset(2026, 3, 31, 18, 30, 0, TimeSpan.Zero);
        Assert.Null(maya.Standing.WhyMoneyStands(later));
        Assert.Null(maya.Standing.WhyMoneyStands(midnight.AddTicks(-1)));
        Assert.Equal("VISA_OVER", maya.Standing.WhyMoneyStands(midnight)?.Code);
        Assert.Equal([false, true], new[] { midnight.AddTicks(-1), midnight }.Select(maya.LatestPapers!.IsOverAt));
        AssertRefused("PAPERS_ALREADY_APPROVED", () => maya.EnsureCanSendPapers(midnight.AddTicks(-1)));
        AssertRefused("PAPERS_NOT_UNDER_REVIEW", () => maya.ApprovePapers(sent.CheckId, "asha", Why, later));
        AssertRefused("PAPERS_NOT_UNDER_REVIEW", () => maya.RejectPapers(sent.CheckId, "asha", Why, later));
        Assert.Equal(3, maya.History.Count);
    }

    [Fact]
    public void OnceTheVisaHasEnded_NewerPapersTakeThePlaceOfTheOld()
    {
        var maya = Maya();
        var first = maya.Approve(At);
        var after = At.AddDays(31);

        var second = maya.SendPapers(Guid.NewGuid(), Passport, PapersNumber.ReadVisa("VISA00077"), Report(visaDays: 77), after);

        Assert.Equal(
            [(first, PersonCheckStatus.Replaced, after), (second.CheckId, PersonCheckStatus.UnderReview, after)],
            maya.Papers.Select(papers => (papers.CheckId, papers.Status, papers.Since)));
        Assert.Equal("PAPERS_NOT_APPROVED", maya.Standing.WhyMoneyStands(after)?.Code);
        Assert.Equal(WalletHolderActionKind.PapersSent, maya.History[^1].Kind);
        AssertRefused("PAPERS_NOT_APPROVED", () => maya.RevokeApproval(first, "asha", Why, after));

        maya.ApprovePapers(second.CheckId, "asha", Why, after);
        Assert.Equal(Today.AddDays(77), maya.Standing.ApprovedUntil);
    }

    [Fact]
    public void PapersThatStaffRefuse_StayOnRecord_AndOthersCanBeSent()
    {
        var maya = Maya();
        var sent = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At);

        AssertRefused("PAPERS_NOT_UNDER_REVIEW", () => maya.RejectPapers(Guid.NewGuid(), "asha", Why, At));
        maya.RejectPapers(sent.CheckId, "asha", "Somebody else's passport", At.AddHours(1));

        Assert.Equal((PersonCheckStatus.Rejected, At.AddHours(1), false), (maya.LatestPapers!.Status, maya.LatestPapers.Since, maya.LatestPapers.WasApproved));
        Assert.Equal(
            new WalletHolderAction(3, WalletHolderActionKind.PapersRejected, "asha", "Somebody else's passport", sent.CheckId, At.AddHours(1)), maya.History[^1]);
        Assert.Null(maya.Standing.ApprovedUntil);
        AssertRefused("PAPERS_NOT_UNDER_REVIEW", () => maya.ApprovePapers(sent.CheckId, "asha", Why, At.AddHours(2)));

        maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At.AddHours(2));
        Assert.Equal([PersonCheckStatus.Rejected, PersonCheckStatus.UnderReview], maya.Papers.Select(papers => papers.Status));
    }

    [Fact]
    public void AnApprovalCanBeTakenBack_AlsoWhenTheVisaIsOver()
    {
        var maya = Maya();
        var approved = maya.Approve(At);

        AssertRefused("PAPERS_NOT_APPROVED", () => maya.RevokeApproval(Guid.NewGuid(), "asha", Why, At));
        maya.RevokeApproval(approved, "asha", "Learned more", At.AddDays(40));

        Assert.Equal((PersonCheckStatus.Revoked, At.AddDays(40), true), (maya.LatestPapers!.Status, maya.LatestPapers.Since, maya.LatestPapers.WasApproved));
        Assert.Equal(new WalletHolderAction(4, WalletHolderActionKind.ApprovalRevoked, "asha", "Learned more", approved, At.AddDays(40)), maya.History[^1]);
        Assert.Equal("PAPERS_NOT_APPROVED", maya.Standing.WhyMoneyStands(At)?.Code);
        AssertRefused("PAPERS_NOT_APPROVED", () => maya.RevokeApproval(approved, "asha", Why, At.AddDays(40)));
        maya.EnsureCanSendPapers(At.AddDays(40));

        var ravi = Maya();
        var waiting = ravi.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At);
        AssertRefused("PAPERS_NOT_APPROVED", () => ravi.RevokeApproval(waiting.CheckId, "asha", Why, At));
    }

    [Theory]
    [InlineData(PersonFinding.PassportReportedLost, "PERSON_BLOCKED")]
    [InlineData(PersonFinding.OnSanctionsList, "PERSON_BLOCKED")]
    [InlineData(PersonFinding.HoldsPublicOffice, null)]
    public void SomeFindings_CanNeverBeApproved(PersonFinding finding, string? refusal)
    {
        var maya = Maya();
        var sent = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(findings: finding), At);

        Assert.Equal(refusal is null, sent.CanBeApproved);
        if (refusal is null)
        {
            maya.ApprovePapers(sent.CheckId, "asha", Why, At);
        }
        else
        {
            AssertRefused(refusal, () => maya.ApprovePapers(sent.CheckId, "asha", Why, At));
            maya.RejectPapers(sent.CheckId, "asha", Why, At);
        }
    }

    [Fact]
    public void AVisaThatEndedWhileItWaited_CannotBeApproved()
    {
        var maya = Maya();
        var sent = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(visaDays: 0), At);
        var midnight = new DateTimeOffset(2026, 3, 1, 18, 30, 0, TimeSpan.Zero);

        AssertRefused("VISA_OVER", () => maya.ApprovePapers(sent.CheckId, "asha", Why, midnight));
        maya.ApprovePapers(sent.CheckId, "asha", Why, midnight.AddTicks(-1));
        Assert.Equal(Today, maya.Standing.ApprovedUntil);
    }

    [Fact]
    public void AWalletStaysWithThePersonItWasApprovedFor()
    {
        var maya = Maya();
        var refused = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report("person-somebody"), At);
        maya.RejectPapers(refused.CheckId, "asha", Why, At); // it was never theirs
        maya.RevokeApproval(maya.Approve(At), "asha", Why, At);

        var ravi = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report("person-ravi"), At);
        AssertRefused("ANOTHER_PERSON", () => maya.ApprovePapers(ravi.CheckId, "asha", Why, At));
        maya.RejectPapers(ravi.CheckId, "asha", Why, At);

        var elsewhere = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report() with { Provider = "another-company" }, At);
        AssertRefused("ANOTHER_PERSON", () => maya.ApprovePapers(elsewhere.CheckId, "asha", Why, At)); // the same name with another company is nobody we know
        maya.RejectPapers(elsewhere.CheckId, "asha", Why, At);

        maya.Approve(At.AddDays(2)); // herself, with whatever papers she has now
        Assert.Equal(5, maya.Papers.Count);
    }

    [Fact]
    public void AWalletStaysWithThePerson_AlsoOnceTheirVisaHasEnded()
    {
        var maya = Maya();
        maya.Approve(At);
        var after = At.AddDays(31);

        var ravi = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report("person-ravi", visaDays: 60), after); // hers are replaced by his now

        AssertRefused("ANOTHER_PERSON", () => maya.ApprovePapers(ravi.CheckId, "asha", Why, after));
        maya.RejectPapers(ravi.CheckId, "asha", Why, after);
        maya.Approve(after, Report(visaDays: 60));
        Assert.Equal(Today.AddDays(60), maya.Standing.ApprovedUntil);
    }

    [Fact]
    public void SomebodyUnder18_OrWithAVisaThatHasEnded_CannotSendPapers()
    {
        var maya = Maya();
        AssertRefused("UNDER_AGE", () => maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(isAdult: false), At));
        AssertRefused("UNDER_AGE", () => maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(isAdult: false, visaDays: -1), At));
        AssertRefused("VISA_OVER", () => maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(visaDays: -1), At));
        Assert.Equal((0, 1), (maya.Papers.Count, maya.History.Count));

        Assert.Null(Report(visaDays: 0).WhyRefused(At));
        maya.NotePapersNotAccepted(At);
        Assert.Equal(new WalletHolderAction(2, WalletHolderActionKind.PapersNotAccepted, null, null, null, At), maya.History[^1]);
        Assert.Empty(maya.Papers);
    }

    [Fact]
    public void PapersCanBeSentFiveTimesInADay_HoweverTheyEnd()
    {
        var maya = Maya();
        maya.NotePapersNotAccepted(At);
        maya.NotePapersNotAccepted(At.AddHours(1));
        for (var hour = 2; hour <= 4; hour++)
        {
            var sent = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At.AddHours(hour));
            maya.RejectPapers(sent.CheckId, "asha", Why, At.AddHours(hour));
        }

        var dayLater = At.AddDays(1);
        AssertRefused("TOO_MANY_PAPERS", () => maya.EnsureCanSendPapers(dayLater.AddTicks(-1)));
        AssertRefused("TOO_MANY_PAPERS", () => maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), dayLater.AddTicks(-1)));
        AssertRefused("TOO_MANY_PAPERS", () => maya.NotePapersNotAccepted(dayLater.AddTicks(-1)));

        maya.NotePapersNotAccepted(dayLater); // the first one no longer counts
        AssertRefused("TOO_MANY_PAPERS", () => maya.EnsureCanSendPapers(dayLater));
        maya.EnsureCanSendPapers(dayLater.AddHours(1));
    }

    [Fact]
    public void WhoeverFreezesTheirWallet_StopsItsMoney_SignsEverybodyOut_AndLiftsItThemselves()
    {
        var maya = Maya();
        maya.Approve(At);
        var before = maya.History.Count;

        maya.Freeze(At.AddHours(1));
        Assert.Equal((At.AddHours(1), null, 1), (maya.FrozenByHolderAt, maya.FrozenByStaffAt, maya.SignIn.SignOuts));
        Assert.Equal("WALLET_FROZEN", maya.Standing.WhyMoneyStands(At.AddHours(1))?.Code);
        Assert.Equal(new WalletHolderAction(before + 1, WalletHolderActionKind.Frozen, null, null, null, At.AddHours(1)), maya.History[^1]);

        maya.Freeze(At.AddHours(2)); // somebody may have signed in since
        Assert.Equal((At.AddHours(1), 2, before + 1), (maya.FrozenByHolderAt, maya.SignIn.SignOuts, maya.History.Count));

        AssertRefused("WALLET_NOT_FROZEN", () => maya.LiftFreezeByStaff("asha", Why, At.AddHours(3)));
        maya.LiftFreeze(At.AddHours(3));
        Assert.Equal((null, 2), (maya.FrozenByHolderAt, maya.SignIn.SignOuts));
        Assert.Null(maya.Standing.WhyMoneyStands(At.AddHours(3)));
        Assert.Equal(new WalletHolderAction(before + 2, WalletHolderActionKind.FreezeLifted, null, null, null, At.AddHours(3)), maya.History[^1]);

        maya.LiftFreeze(At.AddHours(4)); // there is none
        Assert.Equal(before + 2, maya.History.Count);
    }

    [Fact]
    public void WhatStaffFroze_OnlyStaffLift()
    {
        var maya = Maya();
        maya.Approve(At);
        var before = maya.History.Count;

        maya.FreezeByStaff("asha", "Reported stolen", At.AddHours(1));
        Assert.Equal((null, At.AddHours(1), 1), (maya.FrozenByHolderAt, maya.FrozenByStaffAt, maya.SignIn.SignOuts));
        Assert.Equal("WALLET_FROZEN", maya.Standing.WhyMoneyStands(At.AddHours(1))?.Code);
        Assert.Equal(new WalletHolderAction(before + 1, WalletHolderActionKind.Frozen, "asha", "Reported stolen", null, At.AddHours(1)), maya.History[^1]);
        AssertRefused("WALLET_ALREADY_FROZEN", () => maya.FreezeByStaff("ravi", Why, At.AddHours(2)));

        maya.LiftFreeze(At.AddHours(2));
        Assert.Equal((At.AddHours(1), before + 1), (maya.FrozenByStaffAt, maya.History.Count)); // not theirs to lift

        maya.Freeze(At.AddHours(2));
        maya.LiftFreezeByStaff("ravi", "Found again", At.AddHours(3));
        Assert.Equal((At.AddHours(2), null, 2), (maya.FrozenByHolderAt, maya.FrozenByStaffAt, maya.SignIn.SignOuts));
        Assert.Equal(new WalletHolderAction(before + 3, WalletHolderActionKind.FreezeLifted, "ravi", "Found again", null, At.AddHours(3)), maya.History[^1]);
        Assert.Equal("WALLET_FROZEN", maya.Standing.WhyMoneyStands(At.AddHours(3))?.Code); // the person's own is still there
        AssertRefused("WALLET_NOT_FROZEN", () => maya.LiftFreezeByStaff("ravi", Why, At.AddHours(3)));
        maya.LiftFreeze(At.AddHours(3));
        Assert.Null(maya.Standing.WhyMoneyStands(At.AddHours(3)));
    }

    [Fact]
    public void AFrozenWallet_DoesNotKeepPapersFromBeingSentOrDecided()
    {
        var maya = Maya();
        maya.Freeze(At);
        maya.Approve(At);
        Assert.Equal(new WalletStanding(Today.AddDays(30), At, null, MoneyMayGoBack: true), maya.Standing);
    }

    [Fact]
    public void WhatIsLeft_MayGoBack_FromTheFirstApprovalOn_AlsoAfterTheVisa()
    {
        var maya = Maya();
        AssertStays(maya);
        var first = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At);
        AssertStays(maya); // nothing of theirs was ever approved
        maya.RejectPapers(first.CheckId, "asha", Why, At);
        AssertStays(maya);
        maya.Approve(At);
        Assert.Null(maya.Standing.WhyNothingGoesBack());

        var after = At.AddDays(31);
        foreach (var kind in Enum.GetValues<WalletMovementKind>())
        {
            Assert.Null(maya.Standing.WhyNot(kind, At));
            Assert.Equal(kind == WalletMovementKind.SentBack ? null : "VISA_OVER", maya.Standing.WhyNot(kind, after)?.Code);
        }

        // While newer papers wait, and when staff turn them down, the money can still go home.
        var second = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(visaDays: 77, findings: PersonFinding.HoldsPublicOffice), after);
        Assert.Null(maya.Standing.WhyNothingGoesBack());
        maya.RejectPapers(second.CheckId, "asha", Why, after);
        Assert.Null(maya.Standing.WhyNothingGoesBack());
        Assert.Equal("PAPERS_NOT_APPROVED", maya.Standing.WhyNot(WalletMovementKind.Payment, after)?.Code);
    }

    [Theory]
    [InlineData(PersonFinding.PassportReportedLost)]
    [InlineData(PersonFinding.OnSanctionsList)]
    public void NothingGoesBack_ToSomebodyWhoseLastPapersCannotBeApproved(PersonFinding finding)
    {
        var maya = Maya();
        maya.Approve(At);
        var after = At.AddDays(31);

        var second = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(visaDays: 77, findings: finding), after);
        AssertStays(maya);
        maya.RejectPapers(second.CheckId, "asha", Why, after);
        AssertStays(maya); // a person has to look at this, and staff cannot send it

        maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(visaDays: 77), after.AddDays(1));
        Assert.Null(maya.Standing.WhyNothingGoesBack());
    }

    [Fact]
    public void AnApprovalThatIsTakenBack_KeepsTheMoneyWhereItIs_UntilAnotherIsGiven()
    {
        var maya = Maya();
        maya.RevokeApproval(maya.Approve(At), "asha", Why, At.AddHours(1));
        AssertStays(maya);

        var again = maya.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At.AddHours(2));
        AssertStays(maya); // newer papers that nobody has approved do not undo that
        maya.ApprovePapers(again.CheckId, "ravi", Why, At.AddHours(3));
        Assert.Null(maya.Standing.WhyNothingGoesBack());
    }

    [Fact]
    public void AFrozenWallet_SendsNothingBack()
    {
        var maya = Maya();
        maya.Freeze(At);
        Assert.Equal("WALLET_FROZEN", maya.Standing.WhyNothingGoesBack()?.Code); // whatever else there is to say
        maya.LiftFreeze(At);
        maya.Approve(At);

        maya.FreezeByStaff("asha", Why, At);
        var refusal = maya.Standing.WhyNothingGoesBack();
        Assert.Equal(("WALLET_FROZEN", "The wallet is frozen, so no money can go back to your card."), (refusal!.Code, refusal.Message));
        Assert.Equal("WALLET_FROZEN", maya.Standing.WhyNot(WalletMovementKind.SentBack, At)?.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too long")]
    public void StaffAlwaysSayWhy(string? given)
    {
        var reason = given == "too long" ? new string('x', 2_001) : given;
        var waiting = Maya();
        var papers = waiting.SendPapers(Guid.NewGuid(), Passport, Visa, Report(), At).CheckId;
        var approved = Maya();
        var approval = approved.Approve(At);
        var frozen = Maya();
        frozen.FreezeByStaff("asha", new string('x', 2_000), At);

        foreach (var (holder, act) in new (WalletHolder, Action)[]
                 {
                     (waiting, () => waiting.ApprovePapers(papers, "asha", reason, At)),
                     (waiting, () => waiting.RejectPapers(papers, "asha", reason, At)),
                     (waiting, () => waiting.FreezeByStaff("asha", reason, At)),
                     (approved, () => approved.RevokeApproval(approval, "asha", reason, At)),
                     (frozen, () => frozen.LiftFreezeByStaff("asha", reason, At)),
                 })
        {
            var before = (holder.Standing, holder.SignIn, holder.History.Count, holder.LatestPapers);
            AssertRefused("REASON_REQUIRED", act);
            Assert.Equal(before, (holder.Standing, holder.SignIn, holder.History.Count, holder.LatestPapers));
        }

        Assert.Throws<ArgumentException>(() => waiting.ApprovePapers(papers, " ", Why, At)); // somebody has to have done it
        Assert.Equal(PersonCheckStatus.UnderReview, waiting.LatestPapers!.Status);
    }

    [Fact]
    public void TheHistory_NamesNobody()
    {
        var maya = Maya();
        maya.NotePapersNotAccepted(At);
        maya.RevokeApproval(maya.Approve(At), "asha", Why, At);
        maya.Freeze(At);
        maya.LiftFreeze(At);
        maya.FreezeByStaff("asha", Why, At);

        var written = string.Join("\n", maya.History);
        foreach (var secret in new[] { "maya@example.com", "Maya", "Testperson", "2341", "0030", "UTO", "person-maya", "check-1", "hashed" })
        {
            Assert.DoesNotContain(secret, written, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ACopy_ChangesNothingInTheOther()
    {
        var maya = Maya();
        var checkId = maya.Approve(At);
        maya.FreezeByStaff("asha", Why, At);
        maya.Freeze(At);
        var copy = maya.Copy();
        Assert.Equal(
            (maya.SignIn, maya.SignedUpAt, maya.Standing, maya.Version), (copy.SignIn, copy.SignedUpAt, copy.Standing, copy.Version));
        Assert.Equal(maya.Papers, copy.Papers);
        Assert.Equal(maya.History, copy.History);

        copy.RevokeApproval(checkId, "asha", Why, At);
        copy.LiftFreeze(At);
        copy.LiftFreezeByStaff("asha", Why, At);
        copy.Freeze(At);

        Assert.Equal((PersonCheckStatus.Approved, 5, 2), (maya.LatestPapers!.Status, maya.History.Count, maya.SignIn.SignOuts));
        Assert.Equal((At, At), (maya.FrozenByHolderAt, maya.FrozenByStaffAt));
    }

    [Fact]
    public void WhatIsReadBack_IsWhatWasKept_WithTheHistoryInOrder()
    {
        var maya = Maya();
        maya.Approve(At);
        maya.Freeze(At);
        maya.FreezeByStaff("asha", Why, At.AddHours(1));

        var restored = WalletHolder.Restore(
            maya.SignIn, maya.SignedUpAt, maya.FrozenByHolderAt, maya.FrozenByStaffAt, maya.Pin, maya.Phones, maya.Papers, maya.History.Reverse(), version: 7);

        Assert.Equal((maya.SignIn, maya.SignedUpAt, maya.Standing, 7), (restored.SignIn, restored.SignedUpAt, restored.Standing, restored.Version));
        Assert.Equal(maya.Papers, restored.Papers);
        Assert.Equal(maya.History, restored.History);
    }

    [Theory]
    [InlineData("TEST12341", "TEST12341", "XXXX2341")]
    [InlineData(" test 123-41 ", "TEST12341", "XXXX2341")]
    [InlineData("Z1234Q", "Z1234Q", "XXXX234Q")]
    [InlineData("ABCDEFGHIJ0123456789", "ABCDEFGHIJ0123456789", "XXXX6789")]
    public void ANumber_IsReadAsPeopleTypeIt_AndShowsOnlyItsEnd(string typed, string number, string masked)
    {
        foreach (var read in new[] { PapersNumber.ReadPassport(typed), PapersNumber.ReadVisa(typed) })
        {
            Assert.Equal((number, masked, masked, masked), (read.Value, read.Masked, read.ToString(), $"{read}"));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("A1234")]
    [InlineData("ABCDEFGHIJ01234567890")]
    [InlineData("TEST_12341")]
    [InlineData("TEST12341\n")]
    [InlineData("TÉST12341")]
    [InlineData("TEST१२३४१")]
    public void WhatCannotBeANumber_IsRefused(string? typed)
    {
        AssertRefused("INVALID_PASSPORT_NUMBER", () => PapersNumber.ReadPassport(typed));
        AssertRefused("INVALID_VISA_NUMBER", () => PapersNumber.ReadVisa(typed));
    }

    [Fact]
    public void WhatTheCompanySays_MustBeUsable()
    {
        foreach (var report in new[]
                 {
                     Report() with { Provider = " " }, Report() with { Reference = " " }, Report(person: " "),
                     Report() with { Name = " " }, Report() with { Name = new string('x', 201) }, Report() with { Name = "Maya\u202Eayam" },
                     Report() with { Nationality = "UT" }, Report() with { Nationality = "UTOP" }, Report() with { Nationality = "uto" }, Report() with { Nationality = "UTO\n" },
                 })
        {
            var maya = Maya();
            Assert.Throws<ArgumentException>(() => maya.SendPapers(Guid.NewGuid(), Passport, Visa, report, At));
            Assert.Equal((0, 1), (maya.Papers.Count, maya.History.Count));
        }

        Maya().SendPapers(Guid.NewGuid(), Passport, Visa, Report() with { Name = new string('x', 200) }, At);
    }

    [Fact]
    public void ADayInIndia_BeginsFiveAndAHalfHoursEarlier()
    {
        Assert.Equal(new DateOnly(2026, 12, 31), DaysInIndia.Of(new DateTimeOffset(2026, 12, 31, 18, 29, 59, TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2027, 1, 1), DaysInIndia.Of(new DateTimeOffset(2026, 12, 31, 18, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2027, 1, 1), DaysInIndia.Of(new DateTimeOffset(2026, 12, 31, 10, 30, 0, TimeSpan.FromHours(-8))));
    }

    private static void AssertStays(WalletHolder holder)
    {
        var refusal = holder.Standing.WhyNothingGoesBack();
        Assert.Equal(
            ("PAPERS_NOT_APPROVED", "Your passport and visa are not approved, so no money can go back to your card."), (refusal?.Code, refusal?.Message));
    }
}
