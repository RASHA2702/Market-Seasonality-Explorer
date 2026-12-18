using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>A merchant's own payout schedule is laid over the gateway's: each part replaces only itself.</summary>
public sealed class MerchantScheduleTermsTests
{
    private static readonly SettlementSchedule Gateway = new(SettlementMode.Daily, new TimeOnly(12, 30), 2);

    [Fact]
    public void AMerchantWithNoTerms_GetsTheGatewaysScheduleUnchanged()
    {
        Assert.False(MerchantScheduleTerms.None.IsCustom);
        Assert.Same(Gateway, MerchantScheduleTerms.None.ApplyTo(Gateway));
    }

    [Fact]
    public void TheDelayAlone_ReplacesTheGatewaysDelay_AndKeepsTheRest()
    {
        var schedule = new MerchantScheduleTerms(DelayDays: 5).ApplyTo(Gateway);

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 5), schedule);
    }

    [Fact]
    public void TheCutOffAlone_ReplacesTheGatewaysCutOff_AndKeepsTheRest()
    {
        var schedule = new MerchantScheduleTerms(CutOff: new TimeOnly(6, 0)).ApplyTo(Gateway);

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(6, 0), 2), schedule);
    }

    [Fact]
    public void TheModeAlone_ReplacesTheGatewaysMode_AndKeepsTheRest()
    {
        var immediate = new MerchantScheduleTerms(Mode: SettlementMode.Immediate).ApplyTo(Gateway);
        var daily = new MerchantScheduleTerms(Mode: SettlementMode.Daily).ApplyTo(SettlementSchedule.Standard);

        Assert.Equal(new SettlementSchedule(SettlementMode.Immediate, new TimeOnly(12, 30), 2), immediate);
        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0), daily);
    }

    [Fact]
    public void ZeroIsATermToo_ItRemovesTheGatewaysDelay_AndMidnightIsACutOff()
    {
        var schedule = new MerchantScheduleTerms(CutOff: TimeOnly.MinValue, DelayDays: 0).ApplyTo(Gateway);

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0), schedule);
        Assert.True(new MerchantScheduleTerms(DelayDays: 0).IsCustom);
        Assert.True(new MerchantScheduleTerms(CutOff: TimeOnly.MinValue).IsCustom);
    }

    [Fact]
    public void EveryPartOnItsOwn_MakesTheTermsCustom()
    {
        Assert.True(new MerchantScheduleTerms(Mode: SettlementMode.Immediate).IsCustom);
        Assert.True(new MerchantScheduleTerms(CutOff: new TimeOnly(1, 0)).IsCustom);
        Assert.True(new MerchantScheduleTerms(DelayDays: 1).IsCustom);
    }

    [Fact]
    public void AllThreeParts_ReplaceTheGatewaysScheduleCompletely()
    {
        var schedule = new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(1, 15), 9).ApplyTo(SettlementSchedule.Standard);

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(1, 15), 9), schedule);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(30)]
    public void ADelayFromZeroToThirtyDays_IsFine(int days)
    {
        Assert.Empty(new MerchantScheduleTerms(DelayDays: days).Problems());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    [InlineData(int.MaxValue)]
    public void ADelayOutsideZeroToThirtyDays_IsAProblem_ThatNamesTheSettingAndTheRange(int days)
    {
        var problem = Assert.Single(new MerchantScheduleTerms(DelayDays: days).Problems());

        Assert.Contains("DelayDays", problem, StringComparison.Ordinal);
        Assert.Contains("between 0 and 30", problem, StringComparison.Ordinal);
        Assert.Contains($"not {days}", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AModeThatIsNoMode_IsAProblem()
    {
        var problem = Assert.Single(new MerchantScheduleTerms(Mode: (SettlementMode)7).Problems());

        Assert.Contains("Mode must be Immediate or Daily", problem, StringComparison.Ordinal);
        Assert.Empty(new MerchantScheduleTerms(Mode: SettlementMode.Immediate).Problems());
        Assert.Empty(new MerchantScheduleTerms(Mode: SettlementMode.Daily).Problems());
    }

    [Fact]
    public void ACutOffWithSecondsInIt_IsAProblem_ButEveryWholeMinuteIsFine()
    {
        var problem = Assert.Single(new MerchantScheduleTerms(CutOff: new TimeOnly(12, 30, 15)).Problems());

        Assert.Contains("CutOff", problem, StringComparison.Ordinal);
        Assert.Contains("12:30:15", problem, StringComparison.Ordinal);
        Assert.Empty(new MerchantScheduleTerms(CutOff: new TimeOnly(23, 59)).Problems());
        Assert.Empty(new MerchantScheduleTerms(CutOff: TimeOnly.MinValue).Problems());
        Assert.Single(new MerchantScheduleTerms(CutOff: new TimeOnly(0, 0).Add(TimeSpan.FromTicks(1))).Problems());
    }

    [Fact]
    public void EveryProblem_IsReported_NotJustTheFirst()
    {
        var problems = new MerchantScheduleTerms((SettlementMode)9, new TimeOnly(1, 2, 3), 99).Problems();

        Assert.Equal(3, problems.Count);
        Assert.Empty(MerchantScheduleTerms.None.Problems());
    }
}
