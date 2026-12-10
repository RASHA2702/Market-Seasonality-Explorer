namespace FiatCryptoGateway.Application;

/// <summary>
/// The gateway's clock: it reads the time to the whole microsecond, as PostgreSQL keeps it. The system clock ticks in
/// tenths of a microsecond, which the database drops, so without this a time handed out when a record is written (in the
/// response, in its webhook, or in the response replayed for a repeated request) could differ from the same time read
/// back later. A time is cut to the microsecond it falls in, never rounded up. Timestamps for measuring, timers and the
/// local time zone are the inner clock's, untouched.
/// </summary>
public sealed class MicrosecondTimeProvider(TimeProvider inner) : TimeProvider
{
    private readonly TimeProvider _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public override DateTimeOffset GetUtcNow()
    {
        var now = _inner.GetUtcNow();
        return now.AddTicks(-(now.UtcTicks % TimeSpan.TicksPerMicrosecond));
    }

    public override long GetTimestamp() => _inner.GetTimestamp();

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        _inner.CreateTimer(callback, state, dueTime, period);
}
