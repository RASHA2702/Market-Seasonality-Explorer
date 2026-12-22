using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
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

    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task WithNothingSet_EveryMerchantIsPaidAtOnce()
    {
        var schedules = Schedules(new SettlementOptions());

        Assert.Equal(SettlementSchedule.Standard, schedules.Default);
        Assert.Equal(SettlementSchedule.Standard, await schedules.ForAsync(Plain, None));
        Assert.Equal(SettlementSchedule.Standard, await schedules.ForAsync("a-merchant-nobody-has-heard-of", None));
    }

    [Fact]
    public async Task TheGatewaysDefault_AppliesToAMerchantWithNoScheduleOfItsOwn()
    {
        var schedules = Schedules(Options("Daily", "12:30", 1));

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 1), await schedules.ForAsync(Plain, None));
    }

    [Fact]
    public void ADefaultThatNamesOnlyTheMode_KeepsTheStandardCutOffAndDelay()
    {
        var schedules = Schedules(Options("Daily", null, null));

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0), schedules.Default);
    }

    [Fact]
    public async Task AMerchantsOwnParts_ReplaceOnlyThemselves_AndAnotherMerchantStaysOnTheDefault()
    {
        var own = new Dictionary<string, MerchantScheduleTerms> { [Own] = new(DelayDays: 4) };
        var schedules = Schedules(Options("Daily", "12:30", 1), own);

        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 4), await schedules.ForAsync(Own, None));
        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 1), await schedules.ForAsync(Plain, None));
    }

    [Fact]
    public async Task AMerchantCanBePaidAtOnce_WhileTheGatewayPaysDaily_AndTheOtherWayRound()
    {
        var own = new Dictionary<string, MerchantScheduleTerms> { [Own] = new(Mode: SettlementMode.Immediate) };

        Assert.Equal(SettlementMode.Immediate, (await Schedules(Options("Daily", "12:30", 1), own).ForAsync(Own, None)).Mode);
        Assert.Equal(SettlementMode.Daily, (await Schedules(Options("Daily", "12:30", 1), own).ForAsync(Plain, None)).Mode);

        var dailyOwn = new Dictionary<string, MerchantScheduleTerms> { [Own] = new(Mode: SettlementMode.Daily) };
        Assert.Equal(new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0), await Schedules(new SettlementOptions(), dailyOwn).ForAsync(Own, None));
        Assert.Equal(SettlementMode.Immediate, (await Schedules(new SettlementOptions(), dailyOwn).ForAsync(Plain, None)).Mode);
    }

    [Fact]
    public async Task ABlankMerchant_IsRefused()
    {
        var schedules = Schedules(new SettlementOptions());

        await Assert.ThrowsAsync<ArgumentException>(() => schedules.ForAsync(" ", None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => schedules.ForAsync(null!, None));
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
        new(
            Microsoft.Extensions.Options.Options.Create(options),
            new MerchantDirectory(
                new ScheduleTerms((own ?? new Dictionary<string, MerchantScheduleTerms>()).ToDictionary(entry => entry.Key, entry => entry.Value)),
                new InMemoryMerchantStore()));
}
