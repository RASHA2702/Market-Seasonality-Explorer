using System.Globalization;

namespace FiatCryptoGateway.Domain.Settlement;

/// <summary>How soon a merchant is paid once the gateway has bought the stablecoins its payment is worth.</summary>
public enum SettlementMode
{
    /// <summary>As soon as the stablecoins are bought, which is how the gateway has always paid.</summary>
    Immediate,

    /// <summary>
    /// On a daily cycle with a cut-off time. A payment whose stablecoins were bought up to the day's cut-off is paid at that
    /// cut-off plus the delay in days; one bought after the cut-off is paid a day later.
    /// </summary>
    Daily,
}

/// <summary>
/// When a merchant is paid. Times are UTC and days are calendar days: there is no bank-holiday calendar. India time is UTC+5:30, so
/// a cut-off of 12:30 UTC is 18:00 in India. <see cref="CutOff"/> and <see cref="DelayDays"/> matter only in
/// <see cref="SettlementMode.Daily"/> mode.
/// </summary>
public sealed record SettlementSchedule(SettlementMode Mode, TimeOnly CutOff, int DelayDays)
{
    /// <summary>The longest a merchant can be made to wait after the cut-off.</summary>
    public const int MaximumDelayDays = 30;

    private const string CutOffFormat = "HH':'mm";

    /// <summary>The way the gateway has always paid: at once.</summary>
    public static SettlementSchedule Standard { get; } = new(SettlementMode.Immediate, TimeOnly.MinValue, 0);

    /// <summary>
    /// When a payment whose stablecoins were bought at <paramref name="boughtAt"/> falls due. At once for
    /// <see cref="SettlementMode.Immediate"/>. Otherwise the first cut-off at or after <paramref name="boughtAt"/>, plus
    /// <see cref="DelayDays"/> days.
    /// </summary>
    public DateTimeOffset DueAt(DateTimeOffset boughtAt)
    {
        if (Mode == SettlementMode.Immediate)
        {
            return boughtAt;
        }

        var bought = boughtAt.ToUniversalTime();
        var cutOffThatDay = new DateTimeOffset(DateOnly.FromDateTime(bought.UtcDateTime).ToDateTime(CutOff, DateTimeKind.Utc), TimeSpan.Zero);
        var firstCutOff = bought <= cutOffThatDay ? cutOffThatDay : cutOffThatDay.AddDays(1);
        return firstCutOff.AddDays(DelayDays);
    }

    /// <summary>
    /// Reads a cut-off written as <c>HH:mm</c>, two digits each, like <c>00:00</c> or <c>12:30</c>. Nothing looser is taken, so a
    /// setting like <c>9:30</c> or <c>12:30:15</c> is refused rather than guessed at.
    /// </summary>
    public static bool TryParseCutOff(string? text, out TimeOnly cutOff) =>
        TimeOnly.TryParseExact(text, CutOffFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out cutOff);

    /// <summary>A cut-off the way it is written in settings and shown to a merchant: <c>HH:mm</c>.</summary>
    public static string FormatCutOff(TimeOnly cutOff) => cutOff.ToString(CutOffFormat, CultureInfo.InvariantCulture);
}
