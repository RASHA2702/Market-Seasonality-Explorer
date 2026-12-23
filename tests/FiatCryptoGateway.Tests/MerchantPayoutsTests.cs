using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Tests;

/// <summary>The rules for where a merchant is paid in rupees: checks, cooling-off, review, and one destination in use per kind.</summary>
public sealed class MerchantPayoutsTests
{
    private const string Merchant = "Acme Foods Private Limited";
    private static readonly DateTimeOffset T0 = Fixtures.Start;
    private static readonly TimeSpan CoolingOff = TimeSpan.FromHours(24);

    public static TheoryData<string, DestinationRisk, NameMatch> NeedsReview => new()
    {
        { "Acme Foods Enterprises", DestinationRisk.Low, NameMatch.Similar },
        { "Unrelated Traders", DestinationRisk.Low, NameMatch.Different },
        { Merchant, DestinationRisk.High, NameMatch.Matched },
        { Merchant, DestinationRisk.Blocked, NameMatch.Matched },
        { "Unrelated Traders", DestinationRisk.Blocked, NameMatch.Different },
    };

    [Fact]
    public void ADestinationInTheMerchantsName_IsUsableOnlyAfterTheCoolingOffPeriod()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);

        var destination = Register(payouts, Check("bnf_1"), T0);

        Assert.Equal((PayoutDestinationStatus.Approved, NameMatch.Matched), (destination.Status, destination.NameMatch));
        Assert.Null(payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(24).AddTicks(-1)));
        Assert.Same(destination, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(24)));
        Assert.Equal(("CoolingOff", "Active"), (View(destination, T0), View(destination, T0.AddHours(24))));
    }

    [Theory]
    [MemberData(nameof(NeedsReview))]
    public void AnyOtherHolderOrRisk_WaitsForAReviewer(string holder, DestinationRisk risk, NameMatch match)
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);

        var destination = Register(payouts, Check("bnf_1", holder: holder, risk: risk), T0);

        Assert.Equal((PayoutDestinationStatus.UnderReview, match, risk), (destination.Status, destination.NameMatch, destination.Risk));
        Assert.Null(payouts.Current(PayoutDestinationKind.BankAccount, T0.AddDays(30)));
        Assert.Equal("UnderReview", View(destination, T0.AddDays(30)));
    }

    [Fact]
    public void ARegisteredDestination_KeepsWhatTheMerchantMaySee_AndWhatOnlyReviewersSee()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);

        var destination = Register(payouts, Check("bnf_1", holder: "Acme Foods Enterprises"), T0, label: "Main account");

        Assert.Equal(("Main account", "Test Bank XXXX0001", PayoutDestinationKind.BankAccount, "test-partner", "bnf_1"),
            (destination.Label, destination.Display, destination.Kind, destination.Provider, destination.Reference));
        Assert.Equal("Acme Foods Enterprises", destination.HolderName);
        Assert.Equal((T0, T0 + CoolingOff, Fixtures.ClientId), (destination.RegisteredAt, destination.UsableFrom, destination.ClientId));
        Assert.Null(destination.RetiredAt);
    }

    [Fact]
    public void AnApprovedDestination_StillWaitsOutItsCoolingOffPeriod_AndKeepsWhoDecidedAndWhy()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var destination = Register(payouts, Check("bnf_1", holder: "Unrelated Traders"), T0);

        payouts.Approve(destination.DestinationId, "officer", "The proprietor's own account, confirmed by phone.", T0.AddHours(1));

        Assert.Null(payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(2)));
        Assert.Same(destination, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(24)));
        Assert.Equal(
            [
                (PayoutDestinationActionKind.Registered, Fixtures.ClientId, (string?)null),
                (PayoutDestinationActionKind.Approved, "officer", "The proprietor's own account, confirmed by phone."),
            ],
            destination.History.Select(action => (action.Kind, action.Actor, action.Reason)));
        Assert.Equal([1, 2], destination.History.Select(action => action.Sequence));
    }

    [Fact]
    public void ABlockedDestination_CanNeverBeApproved_ButCanBeRejected()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var destination = Register(payouts, Check("bnf_1", risk: DestinationRisk.Blocked), T0);

        var refusal = Assert.Throws<GatewayRuleException>(() => payouts.Approve(destination.DestinationId, "officer", "Looks fine.", T0));

        Assert.Equal("PAYOUT_DESTINATION_BLOCKED", refusal.Code);
        payouts.Reject(destination.DestinationId, "officer", "On a sanctions list.", T0);
        Assert.Equal("NotAccepted", View(destination, T0));
    }

    [Fact]
    public void ReviewDecisions_NeedAReason_AndApplyOnlyToDestinationsUnderReview()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var risky = Register(payouts, Check("bnf_1", holder: "Unrelated Traders"), T0);
        var clean = Register(payouts, Check("bnf_2", kind: PayoutDestinationKind.UpiAddress, display: "t***@testbank"), T0);

        Assert.Equal("REASON_REQUIRED", Assert.Throws<GatewayRuleException>(() => payouts.Approve(risky.DestinationId, "officer", " ", T0)).Code);
        Assert.Equal("REASON_REQUIRED", Assert.Throws<GatewayRuleException>(() => payouts.Reject(risky.DestinationId, "officer", "", T0)).Code);
        Assert.Equal("REASON_REQUIRED", Assert.Throws<GatewayRuleException>(() => payouts.Approve(risky.DestinationId, "officer", new string('x', 2_001), T0)).Code);
        Assert.Equal("PAYOUT_DESTINATION_NOT_UNDER_REVIEW", Assert.Throws<GatewayRuleException>(() => payouts.Approve(clean.DestinationId, "officer", "Fine.", T0)).Code);
        Assert.Equal("PAYOUT_DESTINATION_NOT_UNDER_REVIEW", Assert.Throws<GatewayRuleException>(() => payouts.Reject(clean.DestinationId, "officer", "No.", T0)).Code);
        Assert.Equal("PAYOUT_DESTINATION_NOT_FOUND", Assert.Throws<GatewayRuleException>(() => payouts.Approve(Guid.NewGuid(), "officer", "Fine.", T0)).Code);
        Assert.Equal(PayoutDestinationStatus.UnderReview, risky.Status);
        Assert.Single(risky.History);
        payouts.Approve(risky.DestinationId, "officer", new string('x', 2_000), T0);       // the longest reason that is allowed
        Assert.Equal(PayoutDestinationStatus.Approved, risky.Status);
        Assert.Equal("PAYOUT_DESTINATION_NOT_UNDER_REVIEW", Assert.Throws<GatewayRuleException>(() => payouts.Reject(risky.DestinationId, "officer", "Changed my mind.", T0)).Code);
    }

    [Fact]
    public void EachKind_HasItsOwnDestinationInUse()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var bank = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var upi = Register(payouts, Check("bnf_2", kind: PayoutDestinationKind.UpiAddress, display: "t***@testbank"), T0, coolingOff: TimeSpan.Zero);

        Assert.Same(bank, payouts.Current(PayoutDestinationKind.BankAccount, T0));
        Assert.Same(upi, payouts.Current(PayoutDestinationKind.UpiAddress, T0));
    }

    [Fact]
    public void AReplacement_TakesOverTheMomentItBecomesUsable_AndNotBefore()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var second = Register(payouts, Check("bnf_2", display: "Test Bank XXXX0007"), T0.AddHours(1));

        Assert.Equal(second.UsableFrom, first.RetiredAt);
        Assert.Same(first, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(24)));
        Assert.Same(second, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(25)));
        Assert.Equal(("Active", "Replaced"), (View(second, T0.AddHours(25)), View(first, T0.AddHours(25))));
        Assert.True(first.IsUsableAt(T0.AddHours(25).AddTicks(-1)));
        Assert.False(first.IsUsableAt(T0.AddHours(25)));
    }

    [Fact]
    public void AReplacementApprovedEarly_TakesOverOnlyWhenItsCoolingOffPeriodEnds()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var second = Register(payouts, Check("bnf_2", holder: "Unrelated Traders"), T0.AddHours(1));

        payouts.Approve(second.DestinationId, "officer", "Verified.", T0.AddHours(2));

        Assert.Equal(second.UsableFrom, first.RetiredAt);                       // T0 + 25 hours, not the moment of approval
        Assert.Same(first, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(24)));
        Assert.Same(second, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(25)));
    }

    [Fact]
    public void AReplacementUnderReview_TakesOverOnlyWhenApproved()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var second = Register(payouts, Check("bnf_2", holder: "Unrelated Traders"), T0.AddHours(1));

        Assert.Null(first.RetiredAt);
        Assert.Same(first, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddDays(10)));
        payouts.Approve(second.DestinationId, "officer", "Verified.", T0.AddDays(10));

        Assert.Equal(T0.AddDays(10), first.RetiredAt);              // the cooling-off period of the new one has long passed
        Assert.Same(second, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddDays(10)));
    }

    [Fact]
    public void OnlyOneChangeOfAKind_CanBeWaiting_ButOtherKindsAreNotHeldUp()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        Register(payouts, Check("bnf_1"), T0);

        var refusal = Assert.Throws<GatewayRuleException>(() => Register(payouts, Check("bnf_2"), T0.AddHours(1)));

        Assert.Equal("PAYOUT_DESTINATION_CHANGE_PENDING", refusal.Code);
        Register(payouts, Check("bnf_3", kind: PayoutDestinationKind.UpiAddress, display: "t***@testbank"), T0.AddHours(1));
        Assert.Equal("PAYOUT_DESTINATION_CHANGE_PENDING", Assert.Throws<GatewayRuleException>(() => Register(payouts, Check("bnf_2"), T0.AddHours(24).AddTicks(-1))).Code);
        Register(payouts, Check("bnf_2"), T0.AddHours(24));                  // the first has just finished cooling off
    }

    [Fact]
    public void ADestinationUnderReview_IsAChangeInWaiting_UntilItIsDecided()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var risky = Register(payouts, Check("bnf_1", holder: "Unrelated Traders"), T0);

        var refusal = Assert.Throws<GatewayRuleException>(() => Register(payouts, Check("bnf_2"), T0.AddDays(10)));
        var again = payouts.Register(Guid.NewGuid(), Check("bnf_1", holder: "Unrelated Traders"), Merchant, null, Fixtures.ClientId, T0.AddDays(10), CoolingOff, out var created);

        Assert.Equal("PAYOUT_DESTINATION_CHANGE_PENDING", refusal.Code);            // however long it has waited
        Assert.False(created);
        Assert.Same(risky, again);
        payouts.Reject(risky.DestinationId, "officer", "Not the merchant's.", T0.AddDays(10));

        var retried = Register(payouts, Check("bnf_1", holder: "Unrelated Traders"), T0.AddDays(10));       // a rejected one holds nothing up
        Assert.NotSame(risky, retried);
        Assert.Equal(PayoutDestinationStatus.UnderReview, retried.Status);
    }

    [Fact]
    public void AnotherProvidersDestinationWithTheSameReference_IsADifferentDestination()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);

        var other = payouts.Register(Guid.NewGuid(), Check("bnf_1") with { Provider = "other-partner" }, Merchant, null, Fixtures.ClientId, T0.AddDays(1), CoolingOff, out var created);

        Assert.True(created);
        Assert.NotSame(first, other);
    }

    [Fact]
    public void WithdrawingAWaitingReplacement_LeavesTheOtherKindsPlansAlone()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var bank = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var upi = Register(payouts, Check("bnf_2", kind: PayoutDestinationKind.UpiAddress, display: "t***@testbank"), T0, coolingOff: TimeSpan.Zero);
        var newBank = Register(payouts, Check("bnf_3", display: "Test Bank XXXX0003"), T0.AddHours(1));
        var newUpi = Register(payouts, Check("bnf_4", kind: PayoutDestinationKind.UpiAddress, display: "n***@testbank"), T0.AddHours(1));

        payouts.Disable(newBank.DestinationId, Fixtures.ClientId, null, T0.AddHours(2));

        Assert.Null(bank.RetiredAt);                                            // the bank account stays in use
        Assert.Equal(newUpi.UsableFrom, upi.RetiredAt);                        // the UPI address is still due to be replaced
    }

    [Fact]
    public void WithdrawingAWaitingReplacement_DoesNotBringBackADestinationThatWasReplacedEarlier()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var second = Register(payouts, Check("bnf_2"), T0.AddHours(1), coolingOff: TimeSpan.Zero);
        var retiredAt = first.RetiredAt;
        var third = Register(payouts, Check("bnf_3", display: "Test Bank XXXX0003"), T0.AddHours(2));

        payouts.Disable(third.DestinationId, Fixtures.ClientId, null, T0.AddHours(3));

        Assert.NotNull(retiredAt);
        Assert.Equal(retiredAt, first.RetiredAt);
        Assert.Null(second.RetiredAt);
        Assert.Same(second, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(4)));
    }

    [Fact]
    public void RegisteringTheSameAccountAgain_ReturnsItWhileItIsInUseOrWaiting_AndANewOneOnceItIsClosed()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, label: "First label");

        var again = payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, "Another label", Fixtures.ClientId, T0.AddHours(1), CoolingOff, out var created);

        Assert.False(created);
        Assert.Same(first, again);
        Assert.Equal("First label", again.Label);
        Assert.Single(payouts.Destinations);
        Assert.Same(first, payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, Fixtures.ClientId, T0.AddDays(2), CoolingOff, out created));
        Assert.False(created);                                                // now in use

        payouts.Disable(first.DestinationId, Fixtures.ClientId, null, T0.AddDays(3));
        var fresh = payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, Fixtures.ClientId, T0.AddDays(4), CoolingOff, out created);
        Assert.True(created);
        Assert.NotSame(first, fresh);
    }

    [Fact]
    public void WithdrawingAWaitingReplacement_KeepsTheOldDestinationInUse()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var second = Register(payouts, Check("bnf_2"), T0.AddHours(1));
        Assert.NotNull(first.RetiredAt);

        payouts.Disable(second.DestinationId, Fixtures.ClientId, null, T0.AddHours(2));

        Assert.Null(first.RetiredAt);
        Assert.Same(first, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddDays(5)));
        Assert.Equal("Disabled", View(second, T0.AddHours(2)));
    }

    [Fact]
    public void WithdrawingTheDestinationInUse_LeavesNoneUntilANewOneIsUsable()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);

        payouts.Disable(first.DestinationId, "officer", "Reported as compromised.", T0.AddHours(2));

        Assert.Null(payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(3)));
        Assert.Equal(("officer", "Reported as compromised."), (first.History[^1].Actor, first.History[^1].Reason));
    }

    [Fact]
    public void ADestinationThatWasReplaced_CanStillBeWithdrawn_AndLeavesTheOneThatReplacedIt()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var second = Register(payouts, Check("bnf_2"), T0.AddHours(1), coolingOff: TimeSpan.Zero);

        payouts.Disable(first.DestinationId, Fixtures.ClientId, null, T0.AddHours(2));

        Assert.Same(second, payouts.Current(PayoutDestinationKind.BankAccount, T0.AddHours(3)));
    }

    [Fact]
    public void ADestinationThatIsClosedOrUnknown_CannotBeWithdrawn_AndAReasonHasALimit()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var risky = Register(payouts, Check("bnf_1", holder: "Unrelated Traders"), T0);
        var other = Register(payouts, Check("bnf_2", kind: PayoutDestinationKind.UpiAddress, display: "t***@testbank"), T0);
        payouts.Reject(risky.DestinationId, "officer", "No.", T0);
        payouts.Disable(other.DestinationId, Fixtures.ClientId, null, T0);

        Assert.Equal("PAYOUT_DESTINATION_ALREADY_CLOSED", Assert.Throws<GatewayRuleException>(() => payouts.Disable(risky.DestinationId, Fixtures.ClientId, null, T0)).Code);
        Assert.Equal("PAYOUT_DESTINATION_ALREADY_CLOSED", Assert.Throws<GatewayRuleException>(() => payouts.Disable(other.DestinationId, Fixtures.ClientId, null, T0)).Code);
        Assert.Equal("PAYOUT_DESTINATION_NOT_FOUND", Assert.Throws<GatewayRuleException>(() => payouts.Disable(Guid.NewGuid(), Fixtures.ClientId, null, T0)).Code);
        var live = Register(payouts, Check("bnf_3", kind: PayoutDestinationKind.UpiAddress, display: "t***@testbank"), T0);
        Assert.Equal("REASON_REQUIRED", Assert.Throws<GatewayRuleException>(() => payouts.Disable(live.DestinationId, "officer", new string('x', 2_001), T0)).Code);
        payouts.Disable(live.DestinationId, "officer", new string('x', 2_000), T0);                 // the longest reason that is allowed
        Assert.Equal(PayoutDestinationStatus.Disabled, live.Status);
        Assert.Throws<ArgumentException>(() => payouts.Disable(live.DestinationId, " ", null, T0));
    }

    [Fact]
    public void WhatCannotBeKept_IsRefusedAtRegistration()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);

        foreach (var display in new[] { "Test Bank 123456789012", "Test Bank 12345", "12345", "", " ", new string('x', 101) })
        {
            var refusal = Assert.Throws<GatewayRuleException>(() => Register(payouts, Check("bnf_1", display: display), T0));
            Assert.Equal("INVALID_BENEFICIARY", refusal.Code);
        }

        Assert.Empty(payouts.Destinations);
        Register(payouts, Check("bnf_1", display: "Test Bank XXXX1234 and 4321"), T0);              // runs of four digits are fine
        Register(payouts, Check("bnf_8", kind: PayoutDestinationKind.UpiAddress, display: new string('x', 100)), T0, coolingOff: TimeSpan.Zero);   // the longest display that is allowed
        Assert.Equal("INVALID_REQUEST", Assert.Throws<GatewayRuleException>(() => Register(payouts, Check("bnf_9", kind: PayoutDestinationKind.UpiAddress, display: "t***@x"), T0, label: new string('x', 101))).Code);
        Register(payouts, Check("bnf_9", kind: PayoutDestinationKind.UpiAddress, display: "t***@x"), T0, label: new string('x', 100));
    }

    [Fact]
    public void ADestinationNeedsItsPartnerItsReferenceAndItsHolder_AndAClientAnActorAndAMerchantName()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);

        Assert.Throws<ArgumentException>(() => Register(payouts, Check("bnf_1") with { Provider = " " }, T0));
        Assert.Throws<ArgumentException>(() => Register(payouts, Check("bnf_1") with { Reference = " " }, T0));
        Assert.Throws<ArgumentException>(() => Register(payouts, Check("bnf_1") with { HolderName = " " }, T0));
        Assert.Throws<ArgumentNullException>(() => payouts.Register(Guid.NewGuid(), null!, Merchant, null, "actor", T0, CoolingOff, out _));
        Assert.Throws<ArgumentException>(() => payouts.Register(Guid.NewGuid(), Check("bnf_1"), " ", null, "actor", T0, CoolingOff, out _));
        Assert.Throws<ArgumentException>(() => payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, " ", T0, CoolingOff, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, "actor", T0, TimeSpan.FromTicks(-1), out _));
        Assert.Throws<ArgumentException>(() => MerchantPayouts.Empty(" "));
        Assert.Empty(payouts.Destinations);
    }

    [Fact]
    public void ACopy_IsIndependentOfTheOriginal()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var original = Register(payouts, Check("bnf_1", holder: "Unrelated Traders"), T0);

        var copy = payouts.Copy();
        copy.Approve(original.DestinationId, "officer", "Verified.", T0);

        Assert.Equal(PayoutDestinationStatus.UnderReview, original.Status);
        Assert.Single(original.History);
        Assert.Equal(PayoutDestinationStatus.Approved, copy.Find(original.DestinationId)!.Status);
        Assert.Equal(payouts.Version, copy.Version);
    }

    [Fact]
    public void ThePartnersReference_FindsADestinationInAnyState_AnApprovedOneFirst_ThenTheLatest()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var first = Register(payouts, Check("bnf_1"), T0, coolingOff: TimeSpan.Zero);
        var replacement = Register(payouts, Check("bnf_2"), T0.AddHours(1), coolingOff: TimeSpan.Zero);
        var again = Register(payouts, Check("bnf_1"), T0.AddHours(2));                  // the first account, registered once more

        Assert.Same(again, payouts.FindByReference("bnf_1"));
        payouts.Disable(again.DestinationId, Fixtures.ClientId, null, T0.AddHours(3));
        Assert.Same(first, payouts.FindByReference("bnf_1"));                          // replaced, but still approved
        payouts.Disable(first.DestinationId, Fixtures.ClientId, null, T0.AddHours(4));
        Assert.Same(again, payouts.FindByReference("bnf_1"));
        Assert.Same(replacement, payouts.FindByReference("bnf_2"));
        Assert.Null(payouts.FindByReference("bnf_3"));
    }

    private static string View(PayoutDestination destination, DateTimeOffset now) =>
        FiatCryptoGateway.Application.Payouts.PayoutDestinationView.Status(destination, now);

    private static BeneficiaryCheck Check(
        string reference,
        PayoutDestinationKind kind = PayoutDestinationKind.BankAccount,
        string holder = Merchant,
        DestinationRisk risk = DestinationRisk.Low,
        string display = "Test Bank XXXX0001") =>
        new("test-partner", reference, kind, display, holder, risk);

    private static PayoutDestination Register(
        MerchantPayouts payouts, BeneficiaryCheck check, DateTimeOffset now, string? label = null, TimeSpan? coolingOff = null) =>
        payouts.Register(Guid.NewGuid(), check, Merchant, label, Fixtures.ClientId, now, coolingOff ?? CoolingOff, out _);
}
