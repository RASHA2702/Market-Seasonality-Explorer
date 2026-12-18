using System.Globalization;

namespace FiatCryptoGateway.Domain.Settlement;

/// <summary>
/// One merchant's own payout schedule. Each part is optional, and what is left out stays the gateway's rule, so a merchant can
/// change the delay alone, or the cut-off alone.
/// </summary>
public sealed record MerchantScheduleTerms(SettlementMode? Mode = null, TimeOnly? CutOff = null, int? DelayDays = null)
{
    /// <summary>A merchant with no schedule of its own.</summary>
    public static MerchantScheduleTerms None { get; } = new();

    /// <summary>Whether the merchant has any part of a schedule of its own.</summary>
    public bool IsCustom => Mode is not null || CutOff is not null || DelayDays is not null;

    /// <summary>What is wrong with these terms, in words a person setting them up can act on; empty when they are fine.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Mode is { } mode && !Enum.IsDefined(mode))
        {
            problems.Add($"Mode must be {nameof(SettlementMode.Immediate)} or {nameof(SettlementMode.Daily)}, not {(int)mode}.");
        }

        if (CutOff is { } cutOff && cutOff.Ticks % TimeSpan.TicksPerMinute != 0)
        {
            problems.Add($"CutOff must be a time of day in UTC to the minute, written HH:mm, not {cutOff.ToString("HH':'mm':'ss", CultureInfo.InvariantCulture)}.");
        }

        if (DelayDays is { } days and (< 0 or > SettlementSchedule.MaximumDelayDays))
        {
            problems.Add($"DelayDays must be between 0 and {SettlementSchedule.MaximumDelayDays}, not {days}.");
        }

        return problems;
    }

    /// <summary>The gateway's schedule with this merchant's own parts laid over it.</summary>
    public SettlementSchedule ApplyTo(SettlementSchedule gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        return IsCustom ? new SettlementSchedule(Mode ?? gateway.Mode, CutOff ?? gateway.CutOff, DelayDays ?? gateway.DelayDays) : gateway;
    }
}
