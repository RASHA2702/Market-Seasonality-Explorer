using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Settlement;

/// <summary>
/// A payout schedule as it is written in settings, for the gateway's default (<c>Gateway:Settlement:Schedule</c>) and for one
/// merchant (<c>Gateway:ApiKeys:Clients:N:SettlementSchedule</c>). Every part is optional: what is left out stays as it was, so a
/// merchant can change the delay alone. <c>CutOff</c> is a UTC time of day written <c>HH:mm</c>, like <c>12:30</c>.
/// </summary>
public sealed class SettlementScheduleSettings
{
    /// <summary><c>Immediate</c> (the default: paid as soon as the stablecoins are bought) or <c>Daily</c>.</summary>
    public SettlementMode? Mode { get; set; }

    /// <summary>With <c>Daily</c>: the time of day in UTC (<c>HH:mm</c>) payments are counted up to. Default <c>00:00</c>.</summary>
    public string? CutOff { get; set; }

    /// <summary>With <c>Daily</c>: whole days after the cut-off a payment is paid, 0 to 30. Default 0.</summary>
    public int? DelayDays { get; set; }

    /// <summary>What is wrong with these settings, in words a person setting them up can act on; empty when they are fine.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        TimeOnly? cutOff = null;
        if (CutOff is not null)
        {
            if (SettlementSchedule.TryParseCutOff(CutOff, out var parsed))
            {
                cutOff = parsed;
            }
            else
            {
                problems.Add($"CutOff must be a time of day in UTC written HH:mm, like 12:30, not '{CutOff}'.");
            }
        }

        problems.AddRange(new MerchantScheduleTerms(Mode, cutOff, DelayDays).Problems());
        return problems;
    }

    /// <summary>The terms these settings say. Only for settings with no <see cref="Problems"/>.</summary>
    public MerchantScheduleTerms ToTerms()
    {
        TimeOnly? cutOff = null;
        if (CutOff is not null)
        {
            cutOff = SettlementSchedule.TryParseCutOff(CutOff, out var parsed)
                ? parsed
                : throw new InvalidOperationException($"The settlement cut-off '{CutOff}' is not a time written HH:mm.");
        }

        return new MerchantScheduleTerms(Mode, cutOff, DelayDays);
    }
}

/// <summary>
/// The payout schedule each merchant is on: the gateway's default with the merchant's own terms laid over it. Settings are
/// checked when the gateway starts, and a merchant's own terms before they are kept, so a schedule read here is always a valid one.
/// </summary>
public sealed class SettlementSchedules(IOptions<SettlementOptions> options, MerchantDirectory merchants)
{
    /// <summary>The schedule of a merchant with none of its own: <c>Gateway:Settlement:Schedule</c> over paying at once.</summary>
    public SettlementSchedule Default => options.Value.Schedule.ToTerms().ApplyTo(SettlementSchedule.Standard);

    /// <summary>The schedule this merchant is paid on.</summary>
    public async Task<SettlementSchedule> ForAsync(string clientId, CancellationToken cancellationToken) =>
        (await merchants.TermsAsync(clientId, cancellationToken)).Schedule.ApplyTo(Default);
}
