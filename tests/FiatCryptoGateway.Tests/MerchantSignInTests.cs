using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>How a merchant's account comes to have a sign-in: staff make a link, the merchant uses it once, and staff can take both away.</summary>
public sealed class MerchantSignInTests
{
    private const string Why = "Agreement signed on 20 December.";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset InAWeek = Now.AddDays(7);
    private static readonly string FirstLink = new('a', 64);
    private static readonly string SecondLink = new('b', 64);

    [Fact]
    public void AnInvitation_IsKeptAsTheHashOfItsLink_AndSaysWhoMadeItWhyAndUntilWhenItWorks()
    {
        var merchant = Open();
        var id = Guid.NewGuid();

        merchant.Invite(id, FirstLink, InAWeek, "asha", "Asked by phone.", Now);

        Assert.Equal(new MerchantInvitation(id, FirstLink, Now, "asha", InAWeek), merchant.Invitation);
        Assert.Null(merchant.SignIn);
        Assert.Equal(
            new MerchantAction(2, MerchantActionKind.Invited, "asha", "Asked by phone.", "Link that works until 29 Dec 2026, 09:30 UTC", Now),
            merchant.History[^1]);
    }

    [Fact]
    public void TheLink_SetsTheSignIn_AndIsUsedUp()
    {
        var merchant = Open();
        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        var id = Guid.NewGuid();

        merchant.SetSignIn(FirstLink, id, "hash", "encrypted", Now.AddHours(1));

        Assert.Equal(new MerchantSignIn(id, "hash", "encrypted", Now.AddHours(1)), merchant.SignIn);
        Assert.Null(merchant.Invitation);
        Assert.Equal(new MerchantAction(3, MerchantActionKind.SignInSet, "acme-books", null, null, Now.AddHours(1)), merchant.History[^1]);
        AssertRefused("INVITATION_NOT_VALID", () => merchant.SetSignIn(FirstLink, Guid.NewGuid(), "other", "other", Now.AddHours(2)));
        Assert.Equal((id, 3), (merchant.SignIn!.SignInId, merchant.History.Count));
    }

    [Fact]
    public void ANewLink_ReplacesTheOneBefore_AndTheSignInGoesOnUntilItIsUsed()
    {
        var merchant = SignedUp();
        var first = merchant.SignIn;
        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", "Lost the phone.", Now);
        merchant.Invite(Guid.NewGuid(), SecondLink, InAWeek, "ravi", "The mail did not arrive.", Now);
        Assert.Equal((first, SecondLink, "ravi"), (merchant.SignIn, merchant.Invitation!.TokenSha256, merchant.Invitation.CreatedBy));

        AssertRefused("INVITATION_NOT_VALID", () => merchant.SetSignIn(FirstLink, Guid.NewGuid(), "new", "new", Now));
        Assert.Equal(first, merchant.SignIn);

        merchant.SetSignIn(SecondLink, Guid.NewGuid(), "new", "new", Now.AddDays(1));
        Assert.Equal("new", merchant.SignIn!.PasswordHash);
        Assert.Equal("In place of the sign-in from 22 Dec 2026, 09:30 UTC", merchant.History[^1].Detail);
    }

    [Fact]
    public void ALink_WorksUntilItExpires_AndNoLonger()
    {
        var merchant = Open();
        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);

        AssertRefused("INVITATION_NOT_VALID", () => merchant.SetSignIn(FirstLink, Guid.NewGuid(), "hash", "encrypted", InAWeek));
        Assert.Null(merchant.SignIn);
        Assert.False(merchant.Invitation!.IsOpenAt(InAWeek));

        merchant.SetSignIn(FirstLink, Guid.NewGuid(), "hash", "encrypted", InAWeek.AddTicks(-1));
        Assert.NotNull(merchant.SignIn);
    }

    [Fact]
    public void StaffTakeAwayTheSignInAndTheLink_AndTheHistorySaysWhichThereWas()
    {
        var both = SignedUp();
        both.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        both.RemoveSignIn("ravi", "Left the company.", Now.AddDays(1));
        Assert.Equal((null, null), (both.SignIn, both.Invitation));
        Assert.Equal(
            new MerchantAction(5, MerchantActionKind.SignInRemoved, "ravi", "Left the company.", "The sign-in, and a link that was not used yet", Now.AddDays(1)),
            both.History[^1]);
        AssertRefused("INVITATION_NOT_VALID", () => both.SetSignIn(FirstLink, Guid.NewGuid(), "hash", "encrypted", Now.AddDays(1)));

        var signInOnly = SignedUp();
        signInOnly.RemoveSignIn("asha", Why, Now);
        Assert.Equal("The sign-in", signInOnly.History[^1].Detail);

        var linkOnly = Open();
        linkOnly.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        linkOnly.RemoveSignIn("asha", Why, Now);
        Assert.Equal("The link that was not used yet", linkOnly.History[^1].Detail);

        var expired = SignedUp();
        expired.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        expired.RemoveSignIn("asha", Why, InAWeek);
        Assert.Equal("The sign-in", expired.History[^1].Detail);
        Assert.Null(expired.Invitation);
    }

    [Fact]
    public void WithNothingToTakeAway_StaffAreTold()
    {
        var never = Open();
        AssertRefused("NO_MERCHANT_SIGN_IN", () => never.RemoveSignIn("asha", Why, Now));

        var expired = Open();
        expired.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        AssertRefused("NO_MERCHANT_SIGN_IN", () => expired.RemoveSignIn("asha", Why, InAWeek));
        Assert.Equal((1, 2), (never.History.Count, expired.History.Count));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void WithoutAReason_NothingChanges(string? reason)
    {
        var merchant = SignedUp();
        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        var before = (merchant.Invitation, merchant.SignIn, merchant.History.Count);

        AssertRefused("REASON_REQUIRED", () => merchant.Invite(Guid.NewGuid(), SecondLink, InAWeek, "asha", reason, Now));
        AssertRefused("REASON_REQUIRED", () => merchant.RemoveSignIn("asha", reason, Now));

        Assert.Equal(before, (merchant.Invitation, merchant.SignIn, merchant.History.Count));
    }

    [Fact]
    public void ASuspendedMerchant_CanBeInvited_AndCanSetItsSignIn()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        merchant.Activate("asha", Why, Now);
        merchant.Suspend("asha", "Complaints.", Now);

        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", "It must be able to answer.", Now);
        merchant.SetSignIn(FirstLink, Guid.NewGuid(), "hash", "encrypted", Now);

        Assert.Equal((MerchantStatus.Suspended, true), (merchant.Status, merchant.SignIn is not null));
    }

    [Fact]
    public void WhatCouldNotWork_IsNotKept()
    {
        var merchant = Open();
        foreach (var hash in new[] { "", new string('a', 63), new string('A', 64), new string('g', 64) })
        {
            Assert.Throws<ArgumentException>(() => merchant.Invite(Guid.NewGuid(), hash, InAWeek, "asha", Why, Now));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => merchant.Invite(Guid.NewGuid(), FirstLink, Now, "asha", Why, Now));
        Assert.Null(merchant.Invitation);

        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        Assert.Throws<ArgumentException>(() => merchant.SetSignIn(FirstLink, Guid.NewGuid(), " ", "encrypted", Now));
        Assert.Throws<ArgumentException>(() => merchant.SetSignIn(FirstLink, Guid.NewGuid(), "hash", " ", Now));
        Assert.Equal((null, 2), (merchant.SignIn, merchant.History.Count));
    }

    [Fact]
    public void ACopy_HasTheSignInAndTheLink_AndDoesNotChangeWithTheOriginal()
    {
        var merchant = SignedUp();
        merchant.Invite(Guid.NewGuid(), FirstLink, InAWeek, "asha", Why, Now);
        var (signIn, invitation) = (merchant.SignIn, merchant.Invitation);

        var copy = merchant.Copy();
        merchant.RemoveSignIn("asha", Why, Now);

        Assert.Equal((signIn, invitation), (copy.SignIn, copy.Invitation));
    }

    private static Merchant Open() =>
        Merchant.Open("acme-books", "Acme Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Now);

    private static Merchant SignedUp()
    {
        var merchant = Open();
        merchant.Invite(Guid.NewGuid(), new string('c', 64), InAWeek, "asha", Why, Now);
        merchant.SetSignIn(new string('c', 64), Guid.NewGuid(), "hash", "encrypted", Now);
        return merchant;
    }

    private static void AssertRefused(string code, Action change) => Assert.Equal(code, Assert.Throws<GatewayRuleException>(change).Code);
}
