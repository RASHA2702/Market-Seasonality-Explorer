using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>When a payment falls due on a payout schedule: the first cut-off at or after the purchase, plus the delay in days.</summary>
public sealed class SettlementScheduleTests
{
    private static readonly SettlementSchedule NoDelay = new(SettlementMode.Daily, new TimeOnly(12, 30), 0);

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute, int second = 0) =>
        new(year, month, day, hour, minute, second, TimeSpan.Zero);

    [Fact]
    public void TheStandardSchedule_PaysAtOnce()
    {
        var boughtAt = Utc(2026, 12, 18, 9, 41, 7);

        Assert.Equal(SettlementMode.Immediate, SettlementSchedule.Standard.Mode);
        Assert.Equal(boughtAt, SettlementSchedule.Standard.DueAt(boughtAt));
    }

    [Fact]
    public void Immediate_IgnoresTheCutOffAndTheDelay()
    {
        var schedule = new SettlementSchedule(SettlementMode.Immediate, new TimeOnly(23, 59), SettlementSchedule.MaximumDelayDays);
        var boughtAt = Utc(2026, 12, 18, 9, 41, 7);

        Assert.Equal(boughtAt, schedule.DueAt(boughtAt));
    }

    [Theory]
    [InlineData(0, 0, 0, 18)]       // after midnight, before the cut-off: that day's cut-off
    [InlineData(9, 0, 0, 18)]
    [InlineData(12, 29, 59, 18)]
    [InlineData(12, 30, 0, 18)]     // at the cut-off to the second: that cut-off, which is the moment it was bought
    [InlineData(12, 30, 1, 19)]     // one second later: the next day's cut-off
    [InlineData(18, 0, 0, 19)]
    [InlineData(23, 59, 59, 19)]
    public void Daily_WithNoDelay_FallsDueAtTheFirstCutOffAtOrAfterThePurchase(int hour, int minute, int second, int dueDay)
    {
        Assert.Equal(Utc(2026, 12, dueDay, 12, 30), NoDelay.DueAt(Utc(2026, 12, 18, hour, minute, second)));
    }

    [Fact]
    public void Daily_OneTickPastTheCutOff_IsTheNextDay()
    {
        var cutOff = Utc(2026, 12, 18, 12, 30);

        Assert.Equal(cutOff, NoDelay.DueAt(cutOff));
        Assert.Equal(cutOff.AddDays(1), NoDelay.DueAt(cutOff.AddTicks(1)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(30)]
    public void Daily_AddsTheDelayInWholeDays_AfterTheFirstCutOff(int delayDays)
    {
        var schedule = new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), delayDays);

        Assert.Equal(Utc(2026, 12, 18, 12, 30).AddDays(delayDays), schedule.DueAt(Utc(2026, 12, 18, 9, 0)));
        Assert.Equal(Utc(2026, 12, 19, 12, 30).AddDays(delayDays), schedule.DueAt(Utc(2026, 12, 18, 13, 0)));
    }

    [Fact]
    public void Daily_CountsCalendarDays_AcrossAMonthAYearAndALeapDay()
    {
        var schedule = new SettlementSchedule(SettlementMode.Daily, new TimeOnly(12, 30), 1);

        Assert.Equal(Utc(2027, 1, 2, 12, 30), schedule.DueAt(Utc(2026, 12, 31, 20, 0)));       // after the cut-off on New Year's Eve
        Assert.Equal(Utc(2026, 12, 1, 12, 30), schedule.DueAt(Utc(2026, 11, 29, 20, 0)));      // November has 30 days
        Assert.Equal(Utc(2028, 2, 29, 12, 30), schedule.DueAt(Utc(2028, 2, 27, 20, 0)));       // 2028 is a leap year
        Assert.Equal(Utc(2028, 3, 1, 12, 30), schedule.DueAt(Utc(2028, 2, 28, 20, 0)));       // the 29th's cut-off, plus a day
    }

    [Fact]
    public void Daily_ReadsAPurchaseTimeInAnyOffset_AsTheInstantItIs()
    {
        var india = TimeSpan.FromMinutes(330);
        var beforeCutOff = new DateTimeOffset(2026, 12, 18, 17, 59, 0, india);   // 12:29 UTC
        var afterCutOff = new DateTimeOffset(2026, 12, 18, 18, 1, 0, india);     // 12:31 UTC
        var pastMidnightInIndia = new DateTimeOffset(2026, 12, 19, 1, 0, 0, india);  // 19:30 UTC the day before

        Assert.Equal(Utc(2026, 12, 18, 12, 30), NoDelay.DueAt(beforeCutOff));
        Assert.Equal(Utc(2026, 12, 19, 12, 30), NoDelay.DueAt(afterCutOff));
        Assert.Equal(Utc(2026, 12, 19, 12, 30), NoDelay.DueAt(pastMidnightInIndia));
        Assert.Equal(TimeSpan.Zero, NoDelay.DueAt(afterCutOff).Offset);
    }

    [Fact]
    public void Daily_CountsTheCutOffOfTheDayInUtc_NotOfTheDayWhereThePurchaseWasMade()
    {
        // 01:00 on the 19th at UTC+14 is 11:00 UTC on the 18th: before that day's 12:30 cut-off, though already the next day on the
        // clock where it was made.
        var aheadOfUtc = new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.FromHours(14));
        // 20:00 on the 18th at UTC-5 is 01:00 UTC on the 19th: before that day's cut-off, though still the 18th on its clock.
        var behindUtc = new DateTimeOffset(2026, 12, 18, 20, 0, 0, TimeSpan.FromHours(-5));

        Assert.Equal(Utc(2026, 12, 18, 12, 30), NoDelay.DueAt(aheadOfUtc));
        Assert.Equal(Utc(2026, 12, 19, 12, 30), NoDelay.DueAt(behindUtc));
    }

    [Fact]
    public void AMidnightCutOff_PaysAtTheNextMidnight_ExceptForAPurchaseAtMidnightItself()
    {
        var midnight = new SettlementSchedule(SettlementMode.Daily, TimeOnly.MinValue, 0);

        Assert.Equal(Utc(2026, 12, 19, 0, 0), midnight.DueAt(Utc(2026, 12, 18, 0, 0, 1)));
        Assert.Equal(Utc(2026, 12, 19, 0, 0), midnight.DueAt(Utc(2026, 12, 18, 23, 59, 59)));
        Assert.Equal(Utc(2026, 12, 18, 0, 0), midnight.DueAt(Utc(2026, 12, 18, 0, 0)));
    }

    [Fact]
    public void AFinalMinuteCutOff_IsTheLastMinuteOfTheDay()
    {
        var lastMinute = new SettlementSchedule(SettlementMode.Daily, new TimeOnly(23, 59), 0);

        Assert.Equal(Utc(2026, 12, 18, 23, 59), lastMinute.DueAt(Utc(2026, 12, 18, 23, 58)));
        Assert.Equal(Utc(2026, 12, 19, 23, 59), lastMinute.DueAt(Utc(2026, 12, 18, 23, 59, 1)));
    }

    [Fact]
    public void EveryPurchase_FallsDueAtTheCutOff_NeverEarlier_NeverMoreThanADayAndTheDelayLater_AndNeverOutOfOrder()
    {
        var start = Utc(2026, 12, 30, 0, 0);
        foreach (var cutOff in new[] { TimeOnly.MinValue, new TimeOnly(0, 1), new TimeOnly(12, 30), new TimeOnly(23, 59) })
        {
            foreach (var delay in new[] { 0, 1, 7, 30 })
            {
                var schedule = new SettlementSchedule(SettlementMode.Daily, cutOff, delay);
                var previousDue = DateTimeOffset.MinValue;
                for (var minutes = 0; minutes < 3 * 24 * 60; minutes += 7)
                {
                    var boughtAt = start.AddMinutes(minutes).AddSeconds(minutes % 59);
                    var due = schedule.DueAt(boughtAt);
                    var firstCutOff = due.AddDays(-delay);

                    Assert.Equal(TimeSpan.Zero, due.Offset);
                    Assert.Equal(cutOff, TimeOnly.FromDateTime(due.UtcDateTime));
                    Assert.True(firstCutOff >= boughtAt, $"{boughtAt:o} cut-off {cutOff} delay {delay}: paid before the cut-off");
                    Assert.True(firstCutOff.AddDays(-1) < boughtAt, $"{boughtAt:o} cut-off {cutOff} delay {delay}: a cut-off was skipped");
                    Assert.True(due >= previousDue, $"{boughtAt:o} cut-off {cutOff} delay {delay}: a later purchase fell due earlier");
                    previousDue = due;
                }
            }
        }
    }

    [Theory]
    [InlineData("00:00", 0, 0)]
    [InlineData("12:30", 12, 30)]
    [InlineData("23:59", 23, 59)]
    [InlineData("07:05", 7, 5)]
    public void ACutOffWrittenHHmm_IsRead(string text, int hour, int minute)
    {
        Assert.True(SettlementSchedule.TryParseCutOff(text, out var cutOff));
        Assert.Equal(new TimeOnly(hour, minute), cutOff);
    }

    [Theory]
    [InlineData("24:00")]
    [InlineData("12:60")]
    [InlineData("9:30")]        // one digit for the hour
    [InlineData("12:3")]        // one digit for the minute
    [InlineData("12:30:15")]    // seconds
    [InlineData("12.30")]
    [InlineData("1230")]
    [InlineData(" 12:30")]
    [InlineData("12:30 ")]
    [InlineData("12:30 PM")]
    [InlineData("noon")]
    [InlineData("")]
    [InlineData(null)]
    public void ACutOffWrittenAnyOtherWay_IsNotRead(string? text)
    {
        Assert.False(SettlementSchedule.TryParseCutOff(text, out _));
    }

    [Fact]
    public void EveryMinuteOfTheDay_IsWrittenAndReadBackTheSame()
    {
        for (var minute = 0; minute < 24 * 60; minute++)
        {
            var cutOff = TimeOnly.MinValue.AddMinutes(minute);
            var text = SettlementSchedule.FormatCutOff(cutOff);

            Assert.Equal(5, text.Length);
            Assert.True(SettlementSchedule.TryParseCutOff(text, out var read));
            Assert.Equal(cutOff, read);
        }
    }

    [Fact]
    public void ACutOffIsWrittenTheSameWhateverTheMachinesLanguage()
    {
        var before = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");

            Assert.Equal("07:05", SettlementSchedule.FormatCutOff(new TimeOnly(7, 5)));
            Assert.True(SettlementSchedule.TryParseCutOff("23:59", out var cutOff));
            Assert.Equal(new TimeOnly(23, 59), cutOff);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }
}
