using System.Globalization;
using FiatCryptoGateway.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>The gateway's clock reads the time to the whole microsecond, as the database keeps it, and leaves the rest to the clock inside it.</summary>
public sealed class MicrosecondTimeProviderTests
{
    [Theory]
    [InlineData("2036-05-13T18:29:00.1234567Z", "2036-05-13T18:29:00.1234560Z")]
    [InlineData("2036-05-13T18:29:00.1234560Z", "2036-05-13T18:29:00.1234560Z")] // already whole: as it is
    [InlineData("2036-05-13T18:29:00.0000001Z", "2036-05-13T18:29:00.0000000Z")]
    [InlineData("2036-05-13T23:59:59.9999999Z", "2036-05-13T23:59:59.9999990Z")] // cut, never rounded up into the next day
    public void TheTime_IsCutToTheMicrosecondItFallsIn(string clockSays, string gatewaySays)
    {
        var clock = new MicrosecondTimeProvider(new ManualTimeProvider(At(clockSays)));

        Assert.Equal(At(gatewaySays), clock.GetUtcNow());
    }

    [Fact]
    public void TimestampsTimersAndTheLocalZone_AreTheInnerClocks()
    {
        var inner = new RecordingTimeProvider();
        var clock = new MicrosecondTimeProvider(inner);

        Assert.Equal((RecordingTimeProvider.Timestamp, RecordingTimeProvider.Frequency), (clock.GetTimestamp(), clock.TimestampFrequency));
        Assert.Same(inner.LocalTimeZone, clock.LocalTimeZone);

        TimerCallback callback = _ => { };
        var state = new object();
        var timer = clock.CreateTimer(callback, state, TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1));

        Assert.Same(inner.Timer, timer);
        Assert.Same(callback, inner.Callback);
        Assert.Same(state, inner.State);
        Assert.Equal((TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1)), (inner.DueTime, inner.Period));
        Assert.Throws<ArgumentNullException>(() => new MicrosecondTimeProvider(null!));
    }

    [Fact]
    public async Task AWorkersTimer_TicksOnTheGatewaysClock()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10), new MicrosecondTimeProvider(TimeProvider.System));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.True(await timer.WaitForNextTickAsync(limit.Token));
    }

    [Fact]
    public void TheGatewaysClock_IsTheSystemClockToTheWholeMicrosecond_UnlessATestRegistersItsOwnFirst()
    {
        var configuration = new ConfigurationBuilder().Build();
        using (var gateway = new ServiceCollection().AddGatewayCore(configuration).BuildServiceProvider())
        {
            var readings = Readings(gateway.GetRequiredService<TimeProvider>());

            Assert.All(readings, reading => Assert.Equal(0, reading.UtcTicks % TimeSpan.TicksPerMicrosecond));
            Assert.InRange(readings[^1], DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow); // the system's time
        }

        var own = new ManualTimeProvider(At("2036-05-13T18:29:00.1234567Z"));
        using var withItsOwn = new ServiceCollection().AddSingleton<TimeProvider>(own).AddGatewayCore(configuration).BuildServiceProvider();
        Assert.Same(own, withItsOwn.GetRequiredService<TimeProvider>());
    }

    /// <summary>Many readings: the system clock ticks in tenths of a microsecond, so some would fall between whole ones.</summary>
    private static List<DateTimeOffset> Readings(TimeProvider clock) => [.. Enumerable.Range(0, 1_000).Select(_ => clock.GetUtcNow())];

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    private sealed class RecordingTimeProvider : TimeProvider
    {
        public const long Timestamp = 123_456_789;
        public const long Frequency = 1_000;

        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("Test/Kolkata", TimeSpan.FromMinutes(330), "Test Kolkata", "Test Kolkata");

        public ITimer Timer { get; } = new IdleTimer();

        public TimerCallback? Callback { get; private set; }

        public object? State { get; private set; }

        public TimeSpan DueTime { get; private set; }

        public TimeSpan Period { get; private set; }

        public override long TimestampFrequency => Frequency;

        public override long GetTimestamp() => Timestamp;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (Callback, State, DueTime, Period) = (callback, state, dueTime, period);
            return Timer;
        }
    }

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
