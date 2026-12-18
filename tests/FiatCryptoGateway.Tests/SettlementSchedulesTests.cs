using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The payout schedule as it is written in settings (the gateway's default and each merchant's own), and the schedule each
/// merchant ends up on.
/// </summary>
public sealed class SettlementSchedulesTests
{
    private const string Own = "client-own";
    private const string Plain = "client-plain";

    [Fact]
    public void WithNothingSet_EveryMerchantIsPaidAtOnce()
    {
        var schedules = Schedules(new SettlementOptions());

        Assert.Equal(SettlementSchedule.Standard, schedules.Default);
        Assert.Equal(SettlementSchedule.Standard, schedules.For(Plain));
        Assert.Equal(SettlementSchedule.Standard, schedules.For("a-merchant-nobody-has-heard-of"));
    }

    [Fact]
    public void TheGatewaysDefault_AppliesToAMerchantWithNoScheduleOfItsOwn()
    {
        var schedules = Schedules(Options("Daily", "12:30", 1));

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 1), schedules.For(Plain));
    }

    [Fact]
    public void ADefaultThatNamesOnlyTheMode_KeepsTheStandardCutOffAndDelay()
    {
        var schedules = Schedules(Options("Daily", null, null));

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0), schedules.Default);
    }

    [Fact]
    public void AMerchantsOwnParts_ReplaceOnlyThemselves_AndAnotherMerchantStaysOnTheDefault()
    {
        var own = new Dictionary<string, MerchantScheduleTerms> { [Own] = new(DelayDays: 4) };
        var schedules = Schedules(Options("Daily", "12:30", 1), own);

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 4), schedules.For(Own));
        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 1), schedules.For(Plain));
    }

    [Fact]
    public void AMerchantCanBePaidAtOnce_WhileTheGatewayPaysDaily_AndTheOtherWayRound()
    {
        var own = new Dictionary<string, MerchantScheduleTerms> { [Own] = new(Mode: SettlementMode.Immediate) };

        Assert.Equal(SettlementMode.Immediate, Schedules(Options("Daily", "12:30", 1), own).For(Own).Mode);
        Assert.Equal(SettlementMode.Daily, Schedules(Options("Daily", "12:30", 1), own).For(Plain).Mode);

        var dailyOwn = new Dictionary<string, MerchantScheduleTerms> { [Own] = new(Mode: SettlementMode.Daily) };
        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0), Schedules(new SettlementOptions(), dailyOwn).For(Own));
        Assert.Equal(SettlementMode.Immediate, Schedules(new SettlementOptions(), dailyOwn).For(Plain).Mode);
    }

    [Fact]
    public void ABlankMerchant_IsRefused()
    {
        var schedules = Schedules(new SettlementOptions());

        Assert.Throws<ArgumentException>(() => schedules.For(" "));
        Assert.Throws<ArgumentNullException>(() => schedules.For(null!));
    }

    [Fact]
    public void SettingsLeftOut_AreNoTermsAtAll()
    {
        var settings = new SettlementScheduleSettings();

        Assert.Empty(settings.Problems());
        Assert.Equal(MerchantScheduleTerms.None, settings.ToTerms());
        Assert.False(settings.ToTerms().IsCustom);
    }

    [Fact]
    public void SettingsThatAreFine_BecomeTheTermsTheySay()
    {
        var settings = new SettlementScheduleSettings { Mode = SettlementMode.Daily, CutOff = "06:45", DelayDays = 3 };

        Assert.Empty(settings.Problems());
        Assert.Equal(new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(6, 45), 3), settings.ToTerms());
    }

    [Theory]
    [InlineData("24:00")]
    [InlineData("9:30")]
    [InlineData("12:30:15")]
    [InlineData("12.30")]
    [InlineData("noon")]
    [InlineData("")]
    public void ACutOffNotWrittenHHmm_IsAProblem_ThatShowsWhatWasWritten(string text)
    {
        var settings = new SettlementScheduleSettings { CutOff = text };

        var problem = Assert.Single(settings.Problems());

        Assert.Contains("CutOff", problem, StringComparison.Ordinal);
        Assert.Contains("HH:mm", problem, StringComparison.Ordinal);
        Assert.Contains($"'{text}'", problem, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(settings.ToTerms);
    }

    [Fact]
    public void SeveralThingsWrong_AreAllReported()
    {
        var settings = new SettlementScheduleSettings { Mode = (SettlementMode)5, CutOff = "25:00", DelayDays = 31 };

        Assert.Equal(3, settings.Problems().Count);
    }

    [Fact]
    public void TheGatewaysOptions_AreRefusedWhenTheirScheduleIsWrong_AndTheRefusalSaysWhereItIs()
    {
        var validator = new SettlementOptionsValidator(Fixtures.Catalog);

        Assert.True(validator.Validate(null, new SettlementOptions()).Succeeded);
        Assert.True(validator.Validate(null, Options("Daily", "12:30", 30)).Succeeded);

        var result = validator.Validate(null, Options("Daily", "12:30", 31));

        Assert.True(result.Failed);
        Assert.Contains("Settlement Schedule: DelayDays must be between 0 and 30", result.FailureMessage, StringComparison.Ordinal);
    }

    private static SettlementOptions Options(string mode, string? cutOff, int? delayDays) => new()
    {
        Schedule = new SettlementScheduleSettings { Mode = Enum.Parse<SettlementMode>(mode), CutOff = cutOff, DelayDays = delayDays },
    };

    private static SettlementSchedules Schedules(SettlementOptions options, IReadOnlyDictionary<string, MerchantScheduleTerms>? own = null) =>
        new(Microsoft.Extensions.Options.Options.Create(options), new FakeTerms(own ?? new Dictionary<string, MerchantScheduleTerms>()));

    private sealed class FakeTerms(IReadOnlyDictionary<string, MerchantScheduleTerms> schedules) : IMerchantTerms
    {
        public MerchantTerms Find(string clientId) =>
            schedules.TryGetValue(clientId, out var schedule) ? new MerchantTerms(Domain.Pricing.MerchantFeeTerms.None, schedule) : MerchantTerms.Standard;
    }
}
