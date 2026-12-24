using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Tests;

/// <summary>How long bank transfer money may stay unfinished before a person is told, by the step it is at.</summary>
public sealed class BankCreditWaitsTests
{
    private static readonly DateTimeOffset Recorded = Fixtures.Start.AddMinutes(10);
    private static readonly AlertOptions Alerts = new() { StuckPaymentAfterMinutes = 30, RefundPendingAfterMinutes = 60 };

    [Theory]
    [InlineData(BankCreditStatus.Received, 30)]
    [InlineData(BankCreditStatus.Matched, 30)]
    [InlineData(BankCreditStatus.ToReturn, 60)]
    public void MoneyNotFinishedWith_IsOverdue_FromTheMinuteItsStepAllows_CountedFromWhenItWasRecorded(BankCreditStatus status, int minutes)
    {
        var credit = At(status);

        Assert.False(BankCreditWaits.IsOverdue(credit, Recorded.AddMinutes(minutes).AddTicks(-1), Alerts));
        Assert.True(BankCreditWaits.IsOverdue(credit, Recorded.AddMinutes(minutes), Alerts));
        Assert.True(BankCreditWaits.IsOverdue(credit, Recorded.AddDays(3), Alerts));
    }

    [Theory]
    [InlineData(BankCreditStatus.Applied)]
    [InlineData(BankCreditStatus.Returned)]
    public void MoneyFinishedWith_IsNeverOverdue(BankCreditStatus status) =>
        Assert.False(BankCreditWaits.IsOverdue(At(status), Recorded.AddDays(3), Alerts));

    [Fact]
    public void TheTimesAreTheAlertSettings()
    {
        var alerts = new AlertOptions { StuckPaymentAfterMinutes = 5, RefundPendingAfterMinutes = 10 };

        Assert.True(BankCreditWaits.IsOverdue(At(BankCreditStatus.Received), Recorded.AddMinutes(5), alerts));
        Assert.False(BankCreditWaits.IsOverdue(At(BankCreditStatus.ToReturn), Recorded.AddMinutes(9), alerts));
        Assert.True(BankCreditWaits.IsOverdue(At(BankCreditStatus.ToReturn), Recorded.AddMinutes(10), alerts));
    }

    /// <summary>A credit the bank received an hour before the gateway recorded it, taken to <paramref name="status"/> long after.</summary>
    private static BankCredit At(BankCreditStatus status)
    {
        var credit = BankCredit.Receive(
            Guid.NewGuid(), "BANK-1", "1000000000000001", new Money(10_000m, Fixtures.Inr), TransferNetwork.Imps, null, Recorded.AddHours(-1), Recorded);
        var later = Recorded.AddMinutes(1);
        switch (status)
        {
            case BankCreditStatus.Matched or BankCreditStatus.Applied:
                credit.Match(BankCreditTests.TransferAttempt(), later);
                break;
            case BankCreditStatus.ToReturn or BankCreditStatus.Returned:
                credit.Hold(BankCreditReturnReasons.UnknownReference, null, later);
                break;
        }

        if (status == BankCreditStatus.Applied)
        {
            credit.Apply(later);
        }
        else if (status == BankCreditStatus.Returned)
        {
            credit.MarkReturned("RET-1", later, later);
        }

        Assert.Equal(status, credit.Status);
        return credit;
    }
}
