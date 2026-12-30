using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Tests;

/// <summary>The rules a person's balance moves by, and what each movement does to the books.</summary>
public sealed class WalletBalanceTests
{
    private const string Issuer = "test-issuer";
    private static readonly DateTimeOffset At = Fixtures.Start;
    private static readonly Money MostItMayHold = Inr(200_000m);
    private readonly WalletBalance _balance = WalletBalance.Open(Guid.NewGuid(), Issuer, Fixtures.Inr);

    [Fact]
    public void ABalance_StartsEmpty_AndIsWhatItsMovementsLeft()
    {
        Assert.Equal((Inr(0), 0, 0, Issuer), (_balance.Amount, _balance.MovementCount, _balance.Version, _balance.Issuer));

        var added = _balance.Add(Inr(15_000m), MostItMayHold, "Test money", "request-1", At);
        var paid = _balance.Pay(Inr(480.50m), "Asha's Tea", "request-2", At.AddMinutes(1));

        Assert.Equal(
            new WalletMovement(added.MovementId, _balance.WalletId, 1, WalletMovementKind.MoneyAdded, Inr(15_000m), Inr(15_000m), "Test money", "request-1", At), added);
        Assert.Equal(
            new WalletMovement(paid.MovementId, _balance.WalletId, 2, WalletMovementKind.Payment, Inr(480.50m), Inr(14_519.50m), "Asha's Tea", "request-2", At.AddMinutes(1)), paid);
        Assert.Equal((true, false), (added.IsIn, paid.IsIn));
        Assert.NotEqual(added.MovementId, paid.MovementId);
        Assert.NotEqual(Guid.Empty, added.MovementId);
        Assert.Equal((Inr(14_519.50m), 2), (_balance.Amount, _balance.MovementCount));
    }

    [Fact]
    public void WhatIsNotThere_CannotBeSpent()
    {
        AssertRefused("NOT_ENOUGH_MONEY", () => _balance.Pay(Inr(0.01m), "Asha's Tea", "request-1", At));
        _balance.Add(Inr(100m), MostItMayHold, "Test money", "request-2", At);
        var refusal = AssertRefused("NOT_ENOUGH_MONEY", () => _balance.Pay(Inr(100.01m), "Asha's Tea", "request-3", At));
        Assert.Equal("The wallet has 100.00 INR in it, which is less than 100.01 INR.", refusal.Message);
        Assert.Equal((Inr(100m), 1), (_balance.Amount, _balance.MovementCount));

        Assert.Equal(Inr(0), _balance.Pay(Inr(100m), "Asha's Tea", "request-4", At).BalanceAfter); // all of it can be
    }

    [Fact]
    public void WhetherThereIsEnough_CanBeAskedFirst()
    {
        _balance.Add(Inr(100m), MostItMayHold, "Test money", "request-1", At);

        Assert.Null(_balance.WhyItIsNotEnough(Inr(100m)));
        var refusal = _balance.WhyItIsNotEnough(Inr(100.01m));
        Assert.Equal(("NOT_ENOUGH_MONEY", "The wallet has 100.00 INR in it, which is less than 100.01 INR."), (refusal!.Code, refusal.Message));
        AssertRefused("INVALID_AMOUNT", () => _balance.WhyItIsNotEnough(Inr(0))!);
        Assert.Equal((Inr(100m), 1), (_balance.Amount, _balance.MovementCount)); // nothing moved
    }

    [Fact]
    public void MoneyThatGoesBackToACard_LeavesTheWallet_LikeAPayment()
    {
        _balance.Add(Inr(100m), MostItMayHold, "Visa ····0000", "request-1", At);

        AssertRefused("NOT_ENOUGH_MONEY", () => _balance.SendBack(Inr(100.01m), "Visa ····0000", "request-2", At));
        AssertRefused("INVALID_AMOUNT", () => _balance.SendBack(Inr(0), "Visa ····0000", "request-2", At));
        var sent = _balance.SendBack(Inr(60m), "Visa ····0000", "request-2", At.AddMinutes(1));

        Assert.Equal(
            new WalletMovement(sent.MovementId, _balance.WalletId, 2, WalletMovementKind.SentBack, Inr(60m), Inr(40m), "Visa ····0000", "request-2", At.AddMinutes(1)), sent);
        Assert.False(sent.IsIn);
        Assert.Equal((Inr(40m), 2), (_balance.Amount, _balance.MovementCount));
    }

    [Fact]
    public void NothingIsAdded_AboveTheMostItMayHold()
    {
        _balance.Add(Inr(199_999.99m), MostItMayHold, "Test money", "request-1", At);
        var refusal = AssertRefused("WALLET_FULL", () => _balance.Add(Inr(0.02m), MostItMayHold, "Test money", "request-2", At));
        Assert.Equal("The wallet has 199999.99 INR in it and may hold no more than 200000.00 INR.", refusal.Message);
        Assert.Equal((Inr(199_999.99m), 1), (_balance.Amount, _balance.MovementCount));

        Assert.Equal(MostItMayHold, _balance.Add(Inr(0.01m), MostItMayHold, "Test money", "request-3", At).BalanceAfter); // it can be full

        // An amount that is too large to add up is refused like any other, also when the most a wallet may hold was lowered since.
        AssertRefused("WALLET_FULL", () => _balance.Add(Inr(decimal.MaxValue), MostItMayHold, "Test money", "request-4", At));
        AssertRefused("WALLET_FULL", () => _balance.Add(Inr(decimal.MaxValue), Inr(100m), "Test money", "request-5", At));
        AssertRefused("WALLET_FULL", () => _balance.Add(Inr(0.01m), Inr(100m), "Test money", "request-6", At));
    }

    [Fact]
    public void WhetherMoneyFits_CanBeAskedFirst()
    {
        _balance.Add(Inr(199_000m), MostItMayHold, "Test money", "request-1", At);

        Assert.Null(_balance.WhyItDoesNotFit(Inr(1_000m), MostItMayHold));
        Assert.Equal("WALLET_FULL", _balance.WhyItDoesNotFit(Inr(1_000.01m), MostItMayHold)!.Code);
        AssertRefused("INVALID_AMOUNT", () => _balance.WhyItDoesNotFit(Inr(0), MostItMayHold)!);
        Assert.Equal((Inr(199_000m), 1), (_balance.Amount, _balance.MovementCount)); // nothing moved
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AnAmount_IsMoreThanNothing(int amount)
    {
        _balance.Add(Inr(100m), MostItMayHold, "Test money", "request-1", At);
        AssertRefused("INVALID_AMOUNT", () => _balance.Add(Inr(amount), MostItMayHold, "Test money", "request-2", At));
        AssertRefused("INVALID_AMOUNT", () => _balance.Pay(Inr(amount), "Asha's Tea", "request-3", At));
        Assert.Equal((Inr(100m), 1), (_balance.Amount, _balance.MovementCount));
    }

    [Fact]
    public void AMovement_SaysWhereTheMoneyCameFromOrWent_AndWhatAskedForIt()
    {
        foreach (var missing in new[] { "", " " })
        {
            Assert.Throws<ArgumentException>(() => _balance.Add(Inr(1), MostItMayHold, missing, "request-1", At));
            Assert.Throws<ArgumentException>(() => _balance.Add(Inr(1), MostItMayHold, "Test money", missing, At));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => _balance.Add(Inr(1), MostItMayHold, new string('x', 101), "request-1", At));
        Assert.Throws<ArgumentOutOfRangeException>(() => _balance.Add(Inr(1), MostItMayHold, "Test money", new string('x', 256), At));
        Assert.Equal((Inr(0), 0), (_balance.Amount, _balance.MovementCount)); // a movement that is refused changes nothing

        _balance.Add(Inr(1), MostItMayHold, new string('x', 100), new string('x', 255), At);
    }

    [Fact]
    public void ACopy_LivesItsOwnLife()
    {
        _balance.Add(Inr(100m), MostItMayHold, "Test money", "request-1", At);
        _balance.Version = 7;

        var copy = _balance.Copy();
        copy.Pay(Inr(40m), "Asha's Tea", "request-2", At);

        Assert.Equal((_balance.WalletId, Issuer, Inr(60m), 2, 7), (copy.WalletId, copy.Issuer, copy.Amount, copy.MovementCount, copy.Version));
        Assert.Equal((Inr(100m), 1), (_balance.Amount, _balance.MovementCount));
    }

    [Fact]
    public void WhatWasAsked_IsTheSameKindAmountAndPlace()
    {
        var added = _balance.Add(Inr(100m), MostItMayHold, "Test money", "request-1", At);

        Assert.True(added.IsWhatWasAsked(WalletMovementKind.MoneyAdded, Inr(100m), "Test money"));
        Assert.False(added.IsWhatWasAsked(WalletMovementKind.Payment, Inr(100m), "Test money"));
        Assert.False(added.IsWhatWasAsked(WalletMovementKind.MoneyAdded, Inr(100.01m), "Test money"));
        Assert.False(added.IsWhatWasAsked(WalletMovementKind.MoneyAdded, Inr(100m), "test money"));
    }

    [Fact]
    public void WhatIsAdded_IsHeldByTheIssuerAndOwedToThePerson_AndAPaymentTakesItFromBoth()
    {
        var added = _balance.Add(Inr(100m), MostItMayHold, "Test money", "request-1", At);
        var entry = WalletPostings.For(_balance, added);

        Assert.Equal(("WALLET_MONEY_ADDED", added.MovementId, At), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, $"sbx_wm_{added.MovementId:N}", Inr(100m), At), entry.External);
        Assert.Equal(
            [("assets:wallet_funds:test-issuer", EntrySide.Debit, Inr(100m)), ("liabilities:wallet_balances", EntrySide.Credit, Inr(100m))],
            entry.Lines.Select(line => (line.Account.Code, line.Side, line.Amount)));

        var paid = _balance.Pay(Inr(40m), "Asha's Tea", "request-2", At.AddMinutes(1));
        entry = WalletPostings.For(_balance, paid);

        Assert.Equal(("WALLET_PAYMENT", paid.MovementId, At.AddMinutes(1)), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(new ExternalReference(Issuer, $"sbx_wm_{paid.MovementId:N}", Inr(40m), At.AddMinutes(1)), entry.External);
        Assert.Equal(
            [("liabilities:wallet_balances", EntrySide.Debit, Inr(40m)), ("assets:wallet_funds:test-issuer", EntrySide.Credit, Inr(40m))],
            entry.Lines.Select(line => (line.Account.Code, line.Side, line.Amount)));
    }

    [Fact]
    public void WhateverHappens_TheBalanceIsWhatWentInLessWhatWentOut_AndSoAreTheBooks()
    {
        var random = new Random(20261228);
        var movements = new List<WalletMovement>();
        var entries = new List<JournalEntry>();
        for (var request = 1; request <= 500; request++)
        {
            var amount = Inr(random.Next(1, 5_000_000) / 100m);
            try
            {
                var movement = random.Next(2) == 0
                    ? _balance.Add(amount, MostItMayHold, "Test money", $"request-{request}", At)
                    : _balance.Pay(amount, "Asha's Tea", $"request-{request}", At);
                movements.Add(movement);
                entries.Add(WalletPostings.For(_balance, movement));
            }
            catch (GatewayRuleException refusal) when (refusal.Code is "WALLET_FULL" or "NOT_ENOUGH_MONEY")
            {
                // The wallet is as it was.
            }

            Assert.InRange(_balance.Amount.Amount, 0m, MostItMayHold.Amount);
            Assert.Equal(movements.Sum(movement => movement.IsIn ? movement.Amount.Amount : -movement.Amount.Amount), _balance.Amount.Amount);
        }

        Assert.InRange(movements.Count, 250, 499); // some were refused, and most were not
        Assert.Equal(Enumerable.Range(1, movements.Count), movements.Select(movement => movement.Number));
        Assert.Equal(
            [("assets:wallet_funds:test-issuer", _balance.Amount.Amount), ("liabilities:wallet_balances", -_balance.Amount.Amount)],
            LedgerBalances.Compute(entries).Select(account => (account.Account, account.DebitMinusCredit)));
    }

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static GatewayRuleException AssertRefused(string code, Func<object> attempt)
    {
        var refusal = Assert.Throws<GatewayRuleException>(attempt);
        Assert.Equal(code, refusal.Code);
        return refusal;
    }
}
