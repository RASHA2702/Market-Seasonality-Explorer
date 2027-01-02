using FiatCryptoGateway.Domain.Wallets;
using static FiatCryptoGateway.Tests.TestPeople;

namespace FiatCryptoGateway.Tests;

/// <summary>The PIN somebody pays with, and the phones that open their wallet with it.</summary>
public sealed class WalletPinTests
{
    [Theory]
    [InlineData("000000")]
    [InlineData("123456")]
    [InlineData("908172")]
    public void SixDigits_AreAPin(string typed) => Assert.Equal(typed, WalletPin.Read(typed));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("90817")]
    [InlineData("9081726")]
    [InlineData("90 8172")]
    [InlineData(" 908172")]
    [InlineData("90817x")]
    [InlineData("908172\n")]
    [InlineData("९०८१७२")]
    public void AnythingElse_IsNobodysPin(string? typed)
    {
        foreach (var read in new[] { WalletPin.Read, WalletPin.ReadChoice })
        {
            var refusal = Assert.Throws<Domain.GatewayRuleException>(() => read(typed));
            Assert.Equal(("INVALID_PIN", "A PIN has 6 digits."), (refusal.Code, refusal.Message));
        }
    }

    [Theory]
    [InlineData("111111")]
    [InlineData("121212")]
    [InlineData("112233")]
    [InlineData("123123")]
    [InlineData("100200")]
    [InlineData("123456")]
    [InlineData("456789")]
    [InlineData("567890")]
    [InlineData("890123")]
    [InlineData("654321")]
    [InlineData("987654")]
    [InlineData("321098")]
    public void WhatIsGuessedFirst_CannotBeChosen(string pin)
    {
        var refusal = Assert.Throws<Domain.GatewayRuleException>(() => WalletPin.ReadChoice(pin));
        Assert.Equal(
            ("PIN_TOO_EASY", "That PIN is too easy to guess. Use at least 4 different digits, and not a row like 123456 or 654321."),
            (refusal.Code, refusal.Message));
        Assert.Equal(pin, WalletPin.Read(pin)); // entered, it is a try like any other
    }

    [Theory]
    [InlineData("112234")]
    [InlineData("123457")]
    [InlineData("023456")]
    [InlineData("654320")]
    [InlineData("754321")]
    [InlineData("135790")]
    [InlineData("908172")]
    public void EveryOtherPin_CanBeChosen(string pin) => Assert.Equal(pin, WalletPin.ReadChoice(pin));

    [Fact]
    public void WhoeverSignsUp_HasNoPin_AndNoPhoneOpensTheirWallet()
    {
        var maya = Maya();

        Assert.Null(maya.Pin);
        Assert.Empty(maya.Phones);
        var refusal = maya.TryPin(_ => throw new InvalidOperationException("there is nothing to compare with"), 5, At);
        Assert.Equal(("PIN_NOT_CHOSEN", "You have no PIN yet. Choose one first."), (refusal!.Code, refusal.Message));
        AssertRefused("PIN_NOT_CHOSEN", () => maya.RememberPhone(Phone(1)));
        Assert.Empty(maya.Phones);
        Assert.Single(maya.History);
    }

    [Fact]
    public void TheRightPin_IsToldFromAnother_AndForgivesTheWrongOnesBefore()
    {
        var maya = Maya();
        Assert.Throws<ArgumentException>(() => maya.ChoosePin(" ", At));
        maya.ChoosePin("kept-1", At);
        Assert.Equal(new WalletPin("kept-1", At, 0, null), maya.Pin);
        Assert.Equal(new WalletHolderAction(2, WalletHolderActionKind.PinChosen, null, null, null, At), maya.History[^1]);

        Assert.Null(maya.TryPin(kept => kept == "kept-1", 5, At.AddMinutes(1)));
        for (var wrong = 1; wrong <= 4; wrong++)
        {
            var refusal = maya.TryPin(_ => false, 5, At.AddMinutes(1))!;
            Assert.Equal("WRONG_PIN", refusal.Code);
            Assert.Equal($"That is not your PIN. You can try {(wrong == 4 ? "once" : $"{5 - wrong} times")} more.", refusal.Message);
            Assert.Equal(new WalletPin("kept-1", At, wrong, null), maya.Pin);
        }

        Assert.Null(maya.TryPin(_ => true, 5, At.AddMinutes(2)));
        Assert.Equal(new WalletPin("kept-1", At, 0, null), maya.Pin);
        Assert.Equal(2, maya.History.Count); // a try is not worth an entry
    }

    [Fact]
    public void TooManyWrongPinsInARow_BlockIt_UntilAnotherIsChosen()
    {
        var maya = Maya();
        maya.ChoosePin("kept-1", At);
        maya.RememberPhone(Phone(1));
        Assert.Equal("WRONG_PIN", maya.TryPin(_ => false, 2, At)!.Code);
        Assert.Null(maya.Pin!.BlockedAt);

        var refusal = maya.TryPin(_ => false, 2, At.AddHours(1))!;

        const string Words = "Too many wrong PINs were entered, so your PIN no longer works. Choose another one with your password.";
        Assert.Equal(("PIN_BLOCKED", Words), (refusal.Code, refusal.Message));
        Assert.Equal(new WalletPin("kept-1", At, 2, At.AddHours(1)), maya.Pin);
        Assert.Equal(new WalletHolderAction(4, WalletHolderActionKind.PinBlocked, null, null, null, At.AddHours(1)), maya.History[^1]);

        // Now the right one helps nobody either, and is not even looked at.
        Assert.Equal("PIN_BLOCKED", maya.TryPin(_ => throw new InvalidOperationException("nobody asked"), 2, At.AddHours(2))!.Code);
        AssertRefused("PIN_BLOCKED", () => maya.RememberPhone(Phone(2)));
        Assert.Equal((new WalletPin("kept-1", At, 2, At.AddHours(1)), 4), (maya.Pin, maya.History.Count));

        maya.ChoosePin("kept-2", At.AddHours(3));
        Assert.Equal(new WalletPin("kept-2", At.AddHours(3), 0, null), maya.Pin);
        Assert.Null(maya.TryPin(kept => kept == "kept-2", 2, At.AddHours(3)));
        Assert.Equal([Phone(1)], maya.Phones); // their phone goes on with the new one
        Assert.Equal(
            [WalletHolderActionKind.PinChosen, WalletHolderActionKind.PhoneRemembered, WalletHolderActionKind.PinBlocked, WalletHolderActionKind.PinChosen],
            maya.History.Skip(1).Select(action => action.Kind));
    }

    [Fact]
    public void APhoneIsRemembered_UntilItIsForgotten()
    {
        var maya = Maya();
        maya.ChoosePin("kept", At);

        maya.RememberPhone(Phone(1));
        maya.RememberPhone(Phone(2));
        Assert.Equal([Phone(1), Phone(2)], maya.Phones);
        Assert.Equal(new WalletHolderAction(3, WalletHolderActionKind.PhoneRemembered, null, null, null, At.AddMinutes(1)), maya.History[2]);

        maya.ForgetPhone(Phone(1).PhoneId, At.AddDays(1));
        Assert.Equal([Phone(2)], maya.Phones);
        Assert.Equal(new WalletHolderAction(5, WalletHolderActionKind.PhoneForgotten, null, null, null, At.AddDays(1)), maya.History[^1]);

        maya.ForgetPhone(Phone(1).PhoneId, At.AddDays(2)); // already gone
        Assert.Equal((1, 5), (maya.Phones.Count, maya.History.Count));
    }

    [Fact]
    public void WithFivePhones_TheNextTakesThePlaceOfTheOldest()
    {
        var maya = Maya();
        maya.ChoosePin("kept", At);
        for (var n = 1; n <= 5; n++)
        {
            maya.RememberPhone(Phone(n));
        }

        maya.RememberPhone(Phone(6));

        Assert.Equal([2, 3, 4, 5, 6], maya.Phones.Select(phone => phone.RememberedAt.Minute - At.Minute));
        Assert.Equal(
            [(8, WalletHolderActionKind.PhoneForgotten, At.AddMinutes(6)), (9, WalletHolderActionKind.PhoneRemembered, At.AddMinutes(6))],
            maya.History.Skip(7).Select(action => (action.Sequence, action.Kind, action.OccurredAt)));
    }

    [Fact]
    public void AFreeze_ForgetsEveryPhone_WhoeverMakesIt_AndLeavesThePin()
    {
        foreach (var freeze in new Action<WalletHolder>[]
                 {
                     holder => holder.Freeze(At.AddHours(1)),
                     holder => holder.FreezeByStaff("asha", "Reported lost", At.AddHours(1)),
                 })
        {
            var maya = Maya();
            maya.ChoosePin("kept", At);
            maya.RememberPhone(Phone(1));
            maya.RememberPhone(Phone(2));

            freeze(maya);

            Assert.Empty(maya.Phones);
            Assert.Equal(new WalletPin("kept", At, 0, null), maya.Pin);
            Assert.Equal((5, WalletHolderActionKind.Frozen, 1), (maya.History.Count, maya.History[^1].Kind, maya.SignIn.SignOuts));

            // Frozen or not, they can open it on a phone and see that.
            maya.RememberPhone(Phone(3));
            Assert.Equal([Phone(3)], maya.Phones);
        }

        var ravi = Maya();
        ravi.Freeze(At);
        ravi.ChoosePin("kept", At);
        ravi.RememberPhone(Phone(1));
        ravi.Freeze(At.AddHours(1)); // once more, because somebody signed in since
        Assert.Empty(ravi.Phones);
    }

    [Fact]
    public void ACopyAndWhatIsReadBack_HaveThePinAndThePhones()
    {
        var maya = Maya();
        maya.ChoosePin("kept", At);
        maya.RememberPhone(Phone(1));
        maya.TryPin(_ => false, 5, At);

        var copy = maya.Copy();
        var restored = WalletHolder.Restore(
            maya.SignIn, maya.SignedUpAt, null, null, maya.Pin, maya.Phones, maya.Papers, maya.History, version: 7);
        foreach (var other in new[] { copy, restored })
        {
            Assert.Equal(new WalletPin("kept", At, 1, null), other.Pin);
            Assert.Equal([Phone(1)], other.Phones);
        }

        copy.RememberPhone(Phone(2));
        copy.ChoosePin("other", At);
        Assert.Equal((1, "kept"), (maya.Phones.Count, maya.Pin!.Kept));
    }

    private static RememberedPhone Phone(int n) =>
        new(Guid.Parse($"00000000-0000-0000-0000-{n:D12}"), new string((char)('0' + n), 64), At.AddMinutes(n));
}
