using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>The business behind a merchant: how it is sent, what a reviewer decides, and what is kept of it.</summary>
public sealed class MerchantBusinessTests
{
    private const string Why = "Spoke to the owner.";
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 9, 30, 0, TimeSpan.Zero);
    private static readonly BusinessNumber Number = BusinessNumber.Read("TESTBIZ0001");

    [Theory]
    [InlineData("TESTBIZ0001", "TESTBIZ0001", "XXXX0001")]
    [InlineData(" testbiz-0001 ", "TESTBIZ0001", "XXXX0001")]
    [InlineData("ab-12 3c", "AB123C", "XXXX123C")]
    [InlineData("A12345678901234567890", "A12345678901234567890", "XXXX7890")] // 21 characters
    public void ANumber_IsReadTheWayPeopleTypeIt_AndShownMasked(string typed, string number, string masked)
    {
        var read = BusinessNumber.Read(typed);

        Assert.Equal((number, masked, masked), (read.Value, read.Masked, read.ToString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AB12C")]
    [InlineData("- - - - - -")]
    [InlineData("A123456789012345678901")] // 22 characters
    [InlineData("TESTBIZ_0001")]
    [InlineData("TEST.BIZ.0001")]
    [InlineData("TESTBIZ0001\n")]
    [InlineData("TESTBIZ000\uFF11")] // a digit of another alphabet
    [InlineData("TESTBÍZ0001")]
    public void WhatCannotBeANumber_IsRefused_WithoutRepeatingIt(string? typed)
    {
        var refusal = Assert.Throws<GatewayRuleException>(() => BusinessNumber.Read(typed));

        Assert.Equal(("INVALID_BUSINESS_NUMBER", "Not a valid registration number: it has 6 to 21 letters and digits."), (refusal.Code, refusal.Message));
    }

    [Fact]
    public void ABusinessInTheMerchantsOwnName_WithNothingFound_IsApprovedAtOnce()
    {
        var merchant = Open();
        var checkId = Guid.NewGuid();

        var check = merchant.SendBusiness(checkId, Number, Report("ACME BOOKS PRIVATE LIMITED"), Now);

        Assert.Same(check, merchant.Business);
        Assert.Equal(
            (checkId, BusinessCheckStatus.Approved, "XXXX0001", "a-company", "chk_1", "ACME BOOKS PRIVATE LIMITED", NameMatch.Matched, Now, Now),
            (check.CheckId, check.Status, check.Registration, check.Provider, check.Reference, check.RegisteredName, check.NameMatch, check.SentAt, check.Since));
        Assert.Empty(check.Findings);
        Assert.Equal(
            new MerchantAction(
                2, MerchantActionKind.BusinessSent, "acme", null, "XXXX0001, registered as ACME BOOKS PRIVATE LIMITED: nothing to look at, so it is verified", Now),
            merchant.History[^1]);
        Assert.Equal(MerchantStatus.Onboarding, merchant.Status); // staff still decide when it may take payments
    }

    [Theory]
    [InlineData("Acme Books and Toys", NameMatch.Similar)]
    [InlineData("Globex Tea", NameMatch.Different)]
    public void UnderAnotherName_AReviewerDecides(string registeredName, NameMatch match)
    {
        var merchant = Open();

        var check = merchant.SendBusiness(Guid.NewGuid(), Number, Report(registeredName), Now);

        Assert.Equal((BusinessCheckStatus.UnderReview, match, true), (check.Status, check.NameMatch, check.CanBeApproved));
        Assert.Equal($"XXXX0001, registered as {registeredName}: for a reviewer to decide", merchant.History[^1].Detail);
    }

    [Theory]
    [InlineData(BusinessFinding.OwnerInPublicOffice, true)]
    [InlineData(BusinessFinding.AddressNotConfirmed, true)]
    [InlineData(BusinessFinding.OnSanctionsList, false)]
    public void WhenSomethingIsFound_AReviewerDecides_AlsoUnderTheMerchantsOwnName(BusinessFinding finding, bool canBeApproved)
    {
        var check = Open().SendBusiness(Guid.NewGuid(), Number, Report("Acme Books", finding), Now);

        Assert.Equal((BusinessCheckStatus.UnderReview, NameMatch.Matched, canBeApproved), (check.Status, check.NameMatch, check.CanBeApproved));
        Assert.Equal(finding, Assert.Single(check.Findings));
    }

    [Fact]
    public void WhatWasFound_IsKeptOnce_InOneOrder()
    {
        var check = Open().SendBusiness(
            Guid.NewGuid(),
            Number,
            Report("Acme Books", BusinessFinding.OnSanctionsList, BusinessFinding.OwnerInPublicOffice, BusinessFinding.OnSanctionsList),
            Now);

        Assert.Equal([BusinessFinding.OwnerInPublicOffice, BusinessFinding.OnSanctionsList], check.Findings);
    }

    [Fact]
    public void ItIsTheNameTheMerchantHasThen_ThatIsCompared()
    {
        var merchant = Open();
        merchant.Rename("Globex Tea", "asha", Why, Now);

        Assert.Equal(BusinessCheckStatus.Approved, merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea Ltd"), Now).Status);
    }

    [Fact]
    public void AReviewerApproves_WithAReason()
    {
        var merchant = Open();
        var sent = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea", BusinessFinding.AddressNotConfirmed), Now);

        foreach (var missing in new[] { null, "", " ", new string('r', Merchant.MaxReasonLength + 1) })
        {
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.ApproveBusiness(sent.CheckId, "asha", missing, Now)));
        }

        Assert.Same(sent, merchant.Business);
        merchant.ApproveBusiness(sent.CheckId, "asha", Why, Now.AddHours(1));

        Assert.Equal(sent with { Status = BusinessCheckStatus.Approved, Since = Now.AddHours(1) }, merchant.Business);
        Assert.Equal(
            new MerchantAction(3, MerchantActionKind.BusinessApproved, "asha", Why, "XXXX0001, registered as Globex Tea", Now.AddHours(1)), merchant.History[^1]);
        Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", Refused(() => merchant.ApproveBusiness(sent.CheckId, "asha", Why, Now)));
        Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", Refused(() => merchant.RejectBusiness(sent.CheckId, "asha", Why, Now)));
        Assert.Equal(3, merchant.History.Count);
    }

    [Fact]
    public void AReviewerRejects_WithAReason_AndTheMerchantCanSendAnother()
    {
        var merchant = Open();
        var first = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now);

        Assert.Equal("REASON_REQUIRED", Refused(() => merchant.RejectBusiness(first.CheckId, "asha", " ", Now)));
        merchant.RejectBusiness(first.CheckId, "asha", "Another company's.", Now.AddHours(1));

        Assert.Equal(first with { Status = BusinessCheckStatus.Rejected, Since = Now.AddHours(1) }, merchant.Business);
        Assert.Equal(
            new MerchantAction(3, MerchantActionKind.BusinessRejected, "asha", "Another company's.", "XXXX0001, registered as Globex Tea", Now.AddHours(1)),
            merchant.History[^1]);
        Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", Refused(() => merchant.ApproveBusiness(first.CheckId, "asha", Why, Now)));

        var second = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now.AddHours(2));
        Assert.Same(second, merchant.Business);
    }

    [Fact]
    public void ADecision_IsAboutTheBusinessTheReviewerSaw_NotOneSentSince()
    {
        var merchant = Open();
        var seen = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now).CheckId;
        merchant.RejectBusiness(seen, "ravi", "Another company's.", Now);
        merchant.SendBusiness(Guid.NewGuid(), Number, Report("Initech"), Now);

        Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", Refused(() => merchant.ApproveBusiness(seen, "asha", Why, Now)));
        Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", Refused(() => merchant.RejectBusiness(seen, "asha", Why, Now)));
        Assert.Equal(("Initech", BusinessCheckStatus.UnderReview), (merchant.Business!.RegisteredName, merchant.Business.Status));

        merchant.ApproveBusiness(merchant.Business.CheckId, "asha", Why, Now);
        Assert.Equal("BUSINESS_NOT_VERIFIED", Refused(() => merchant.RevokeBusinessApproval(seen, "asha", Why, Now)));
    }

    [Fact]
    public void OnASanctionsList_ItCanOnlyBeRejected()
    {
        var merchant = Open();
        var sent = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books", BusinessFinding.OnSanctionsList), Now);

        Assert.Equal("BUSINESS_BLOCKED", Refused(() => merchant.ApproveBusiness(sent.CheckId, "asha", Why, Now)));
        Assert.Equal(BusinessCheckStatus.UnderReview, merchant.Business!.Status);
        merchant.RejectBusiness(sent.CheckId, "asha", Why, Now);

        Assert.Equal(BusinessCheckStatus.Rejected, merchant.Business.Status);
    }

    [Fact]
    public void AnotherIsNotTaken_WhileOneWaits_OrOnceOneIsVerified()
    {
        var merchant = Open();
        var waiting = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now);

        Assert.Equal("BUSINESS_UNDER_REVIEW", Refused(() => merchant.EnsureCanSendBusiness(Now)));
        Assert.Equal("BUSINESS_UNDER_REVIEW", Refused(() => merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now)));
        Assert.Equal("BUSINESS_UNDER_REVIEW", Refused(() => merchant.NoteBusinessNotFound(Number, Now)));
        merchant.ApproveBusiness(waiting.CheckId, "asha", Why, Now);
        Assert.Equal("BUSINESS_ALREADY_VERIFIED", Refused(() => merchant.EnsureCanSendBusiness(Now)));
        Assert.Equal("BUSINESS_ALREADY_VERIFIED", Refused(() => merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now)));
        Assert.Equal("BUSINESS_ALREADY_VERIFIED", Refused(() => merchant.NoteBusinessNotFound(Number, Now)));

        Assert.Equal((waiting.CheckId, 3), (merchant.Business!.CheckId, merchant.History.Count));
    }

    [Fact]
    public void ANumberNobodyKnows_IsNotedMasked_AndLeavesTheLastBusinessAsItWas()
    {
        var merchant = Open();
        merchant.NoteBusinessNotFound(Number, Now);
        Assert.Null(merchant.Business);
        Assert.Equal(new MerchantAction(2, MerchantActionKind.BusinessNotFound, "acme", null, "XXXX0001", Now), merchant.History[^1]);

        var refused = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now);
        merchant.RejectBusiness(refused.CheckId, "asha", Why, Now);
        merchant.NoteBusinessNotFound(Number, Now);

        Assert.Equal((refused.CheckId, BusinessCheckStatus.Rejected), (merchant.Business!.CheckId, merchant.Business.Status));
    }

    [Fact]
    public void AMerchantHasTenTriesInADay_OfEitherKind()
    {
        var merchant = Open();
        for (var number = 0; number < 5; number++)
        {
            merchant.NoteBusinessNotFound(Number, Now.AddHours(number));
            var sent = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now.AddHours(number));
            merchant.RejectBusiness(sent.CheckId, "asha", Why, Now.AddHours(number));
        }

        // The first two leave the last 24 hours exactly a day after they were made.
        var aDayLater = Now.AddDays(1);
        Assert.Equal("TOO_MANY_BUSINESS_CHECKS", Refused(() => merchant.EnsureCanSendBusiness(aDayLater.AddTicks(-1))));
        Assert.Equal("TOO_MANY_BUSINESS_CHECKS", Refused(() => merchant.NoteBusinessNotFound(Number, aDayLater.AddTicks(-1))));
        Assert.Equal("TOO_MANY_BUSINESS_CHECKS", Refused(() => merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), aDayLater.AddTicks(-1))));
        merchant.EnsureCanSendBusiness(aDayLater);
        merchant.NoteBusinessNotFound(Number, aDayLater);
        merchant.EnsureCanSendBusiness(aDayLater);
        merchant.NoteBusinessNotFound(Number, aDayLater);
        Assert.Equal("TOO_MANY_BUSINESS_CHECKS", Refused(() => merchant.EnsureCanSendBusiness(aDayLater)));
    }

    [Fact]
    public void AnApproval_IsTakenBackOnlyFromAMerchantThatIsNotActive_AndIsOnTheStandardLimits()
    {
        var merchant = Open();
        var check = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);
        merchant.Activate("asha", Why, Now);
        merchant.SetTier(MerchantTier.Verified, "asha", Why, Now);

        Assert.Equal("MERCHANT_STILL_ACTIVE", Refused(() => merchant.RevokeBusinessApproval(check.CheckId, "asha", Why, Now)));
        merchant.Suspend("asha", Why, Now);
        Assert.Equal("MERCHANT_ON_HIGHER_LIMITS", Refused(() => merchant.RevokeBusinessApproval(check.CheckId, "asha", Why, Now)));
        merchant.SetTier(MerchantTier.Standard, "asha", Why, Now);
        Assert.Equal("BUSINESS_NOT_VERIFIED", Refused(() => merchant.RevokeBusinessApproval(Guid.NewGuid(), "asha", Why, Now)));
        Assert.Equal("REASON_REQUIRED", Refused(() => merchant.RevokeBusinessApproval(check.CheckId, "asha", null, Now)));
        Assert.Same(check, merchant.Business);

        merchant.RevokeBusinessApproval(check.CheckId, "asha", "The owner sold it.", Now.AddDays(3));

        Assert.Equal(check with { Status = BusinessCheckStatus.Revoked, Since = Now.AddDays(3) }, merchant.Business);
        Assert.Equal(
            (MerchantActionKind.BusinessApprovalRevoked, "asha", "The owner sold it.", "XXXX0001, registered as Acme Books"),
            (merchant.History[^1].Kind, merchant.History[^1].Actor, merchant.History[^1].Reason, merchant.History[^1].Detail));
        Assert.Equal("BUSINESS_NOT_VERIFIED", Refused(() => merchant.RevokeBusinessApproval(check.CheckId, "asha", Why, Now)));
        Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", Refused(() => merchant.ApproveBusiness(check.CheckId, "asha", Why, Now)));
    }

    [Fact]
    public void AnApproval_CanBeTakenBackBeforeTheMerchantIsActive_AndThenItSendsAnother()
    {
        var merchant = Open();
        var check = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);

        merchant.RevokeBusinessApproval(check.CheckId, "asha", Why, Now);

        Assert.Equal(BusinessCheckStatus.Approved, merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now).Status);
    }

    [Fact]
    public void WithoutAVerifiedBusiness_AMerchantIsNotActivated_AndStaysOnTheStandardLimits()
    {
        var merchant = Open();
        AssertMustWait(); // it has sent none
        var different = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now);
        AssertMustWait(); // a reviewer has yet to decide
        merchant.RejectBusiness(different.CheckId, "asha", Why, Now);
        AssertMustWait();
        var clean = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);
        merchant.RevokeBusinessApproval(clean.CheckId, "asha", Why, Now);
        AssertMustWait();

        merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);
        Assert.True(merchant.SetTier(MerchantTier.Verified, "asha", Why, Now));
        merchant.Activate("asha", Why, Now);
        Assert.Equal((MerchantStatus.Active, MerchantTier.Verified), (merchant.Status, merchant.Details.Tier));

        void AssertMustWait()
        {
            var history = merchant.History.Count;
            Assert.Equal(
                "BUSINESS_NOT_VERIFIED: The merchant's business is not verified, so it cannot be activated.", Refusal(() => merchant.Activate("asha", Why, Now)));
            Assert.Equal(
                "BUSINESS_NOT_VERIFIED: The merchant's business is not verified, so it cannot have the higher limits.",
                Refusal(() => merchant.SetTier(MerchantTier.Verified, "asha", Why, Now)));
            Assert.False(merchant.SetTier(MerchantTier.Standard, "asha", Why, Now));
            Assert.Equal((MerchantStatus.Onboarding, MerchantTier.Standard, history), (merchant.Status, merchant.Details.Tier, merchant.History.Count));
        }
    }

    [Fact]
    public void ASuspendedMerchant_IsResumedOnlyWithAVerifiedBusiness()
    {
        var merchant = Open();
        var check = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);
        merchant.Activate("asha", Why, Now);
        merchant.Suspend("asha", Why, Now);
        merchant.Resume("asha", Why, Now); // it is verified still
        merchant.Suspend("asha", Why, Now);
        merchant.RevokeBusinessApproval(check.CheckId, "asha", Why, Now);

        Assert.Equal(
            "BUSINESS_NOT_VERIFIED: The merchant's business is not verified, so it cannot be resumed.", Refusal(() => merchant.Resume("asha", Why, Now)));
        Assert.Equal(MerchantStatus.Suspended, merchant.Status);

        merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);
        merchant.Resume("asha", Why, Now);
        Assert.Equal(MerchantStatus.Active, merchant.Status);
    }

    [Fact]
    public void AMerchantFromBeforeThereWasACheck_StaysAsItIs_UntilItIsChanged()
    {
        var details = Open().Details with { Status = MerchantStatus.Active, Tier = MerchantTier.Verified };
        var merchant = Merchant.Restore(details, invitation: null, signIn: null, webhook: null, business: null, [], [], version: 3);

        Assert.True(merchant.Rename("Globex Tea", "asha", Why, Now));
        Assert.False(merchant.SetTier(MerchantTier.Verified, "asha", Why, Now)); // nothing changes, so there is nothing to refuse
        Assert.Equal((MerchantStatus.Active, MerchantTier.Verified), (merchant.Status, merchant.Details.Tier));

        merchant.Suspend("asha", Why, Now);
        Assert.True(merchant.SetTier(MerchantTier.Standard, "asha", Why, Now));
        Assert.Equal("BUSINESS_NOT_VERIFIED", Refused(() => merchant.Resume("asha", Why, Now)));
        Assert.Equal("BUSINESS_NOT_VERIFIED", Refused(() => merchant.SetTier(MerchantTier.Verified, "asha", Why, Now)));
    }

    [Fact]
    public void ASuspendedMerchant_CanSendItsBusiness()
    {
        var merchant = Open();
        var check = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Acme Books"), Now);
        merchant.Activate("asha", Why, Now);
        merchant.Suspend("asha", Why, Now);
        merchant.RevokeBusinessApproval(check.CheckId, "asha", Why, Now);

        Assert.Equal(BusinessCheckStatus.UnderReview, merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now).Status);
    }

    [Fact]
    public void AReportThatCannotBeKept_IsRefused_AndNothingChanges()
    {
        var merchant = Open();
        foreach (var report in new BusinessReport[]
        {
            new(" ", "chk_1", "Acme Books", []),
            new("a-company", " ", "Acme Books", []),
            new("a-company", "chk_1", " ", []),
            new("a-company", "chk_1", "Acme\u202Eskoob", []), // turns the rest of the text around
            new("a-company", "chk_1", new string('a', 201), []),
        })
        {
            Assert.Throws<ArgumentException>(() => merchant.SendBusiness(Guid.NewGuid(), Number, report, Now));
        }

        Assert.Null(merchant.Business);
        Assert.Single(merchant.History);
        merchant.SendBusiness(Guid.NewGuid(), Number, new("a-company", "chk_1", new string('a', 200), []), Now);
    }

    [Fact]
    public void ACopy_KeepsTheBusinessItHad()
    {
        var merchant = Open();
        var sent = merchant.SendBusiness(Guid.NewGuid(), Number, Report("Globex Tea"), Now);
        var copy = merchant.Copy();

        merchant.ApproveBusiness(sent.CheckId, "asha", Why, Now);

        Assert.Same(sent, copy.Business);
    }

    private static Merchant Open() => Merchant.Open("acme", "Acme Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Now);

    private static BusinessReport Report(string registeredName, params BusinessFinding[] findings) => new("a-company", "chk_1", registeredName, findings);

    private static string Refused(Action change) => Assert.Throws<GatewayRuleException>(change).Code;

    private static string Refusal(Action change)
    {
        var refusal = Assert.Throws<GatewayRuleException>(change);
        return $"{refusal.Code}: {refusal.Message}";
    }
}
