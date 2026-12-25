using System.Globalization;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>An amount of one asset, as text so that no client loses precision.</summary>
public sealed record AmountResponse(string Asset, string Amount)
{
    public static AmountResponse From(Money money)
    {
        ArgumentNullException.ThrowIfNull(money);
        return new AmountResponse(money.Asset.Id.ToString(), money.ToFixedString());
    }
}

/// <summary>
/// What the gateway holds for the merchant, waiting to be sent to it, and what the merchant owes the gateway (refunds and
/// disputes it has not paid back). Each is one amount for every asset that is not zero; an amount owed that is below zero is what
/// the gateway owes the merchant instead, see <see cref="MerchantBalance"/>. <c>NextSettlementAt</c> is the earliest
/// time at which one of the merchant's payments falls due to be paid, among those still waiting for it, on the merchant's payout
/// schedule (see <see cref="SettlementScheduleResponse"/>); null when none waits. A time that has already passed means a payment
/// is due and is being sent.
/// </summary>
public sealed record MerchantBalanceResponse(
    DateTimeOffset AsOf,
    IReadOnlyList<AmountResponse> WaitingToSettle,
    IReadOnlyList<AmountResponse> OwedToGateway,
    DateTimeOffset? NextSettlementAt = null)
{
    public static MerchantBalanceResponse From(MerchantBalanceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new MerchantBalanceResponse(
            view.AsOf, Amounts(view.Balance.WaitingToSettle), Amounts(view.Balance.OwedToGateway), view.NextSettlementAt);
    }

    internal static IReadOnlyList<AmountResponse> Amounts(IReadOnlyList<Money> amounts) => [.. amounts.Select(AmountResponse.From)];
}

/// <summary>What a merchant owes the gateway in one asset, and since when it has owed something in it without a break.</summary>
public sealed record MerchantDebtResponse(AmountResponse Owes, DateTimeOffset Since);

/// <summary>
/// A merchant that owes the gateway something, as a reviewer sees it: what it owes in each asset, since when it has owed longest
/// (<c>OwingSince</c>), and when its next payment falls due (<c>NextSettlementAt</c>; null when none waits). <c>NothingWaiting</c> is
/// true when no payment of the merchant waits to be paid out, so that nothing can take the debt out of a settlement and a person
/// has to ask the merchant for the money. A reviewer cannot record a repayment or write a debt off yet (D8).
/// </summary>
public sealed record OwingMerchantResponse(
    string Merchant,
    string ClientId,
    IReadOnlyList<MerchantDebtResponse> Debts,
    DateTimeOffset OwingSince,
    DateTimeOffset? NextSettlementAt,
    bool NothingWaiting)
{
    public static OwingMerchantResponse From(OwingMerchantView view, string merchant)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new OwingMerchantResponse(
            merchant,
            view.ClientId,
            [.. view.Debts.Select(debt => new MerchantDebtResponse(AmountResponse.From(debt.Owed), debt.Since))],
            view.OwingSince,
            view.NextSettlementAt,
            view.NothingWaiting);
    }
}

/// <summary>
/// When the merchant is paid. <c>Immediate</c>: as soon as the stablecoins are bought. <c>Daily</c>: a payment bought up to
/// <c>CutOffUtc</c> (a time of day in UTC, <c>HH:mm</c>) is paid at that cut-off plus <c>DelayDays</c> days, and one bought after
/// it a day later. <c>CutOffUtc</c> and <c>DelayDays</c> are null for <c>Immediate</c>. <c>CustomTerms</c> says whether the merchant
/// has any part of its schedule of its own, rather than the gateway's.
/// </summary>
public sealed record SettlementScheduleResponse(string Mode, string? CutOffUtc, int? DelayDays, bool CustomTerms)
{
    public static SettlementScheduleResponse From(SettlementSchedule schedule, bool customTerms)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return schedule.Mode == SettlementMode.Immediate
            ? new SettlementScheduleResponse(nameof(SettlementMode.Immediate), null, null, customTerms)
            : new SettlementScheduleResponse(nameof(SettlementMode.Daily), SettlementSchedule.FormatCutOff(schedule.CutOff), schedule.DelayDays, customTerms);
    }
}

public sealed record StatementBalanceResponse(IReadOnlyList<AmountResponse> WaitingToSettle, IReadOnlyList<AmountResponse> OwedToGateway)
{
    public static StatementBalanceResponse From(MerchantBalance balance)
    {
        ArgumentNullException.ThrowIfNull(balance);
        return new StatementBalanceResponse(
            MerchantBalanceResponse.Amounts(balance.WaitingToSettle),
            MerchantBalanceResponse.Amounts(balance.OwedToGateway));
    }
}

/// <summary>The movements of one type in one asset over the whole period, added up.</summary>
public sealed record StatementTotalResponse(string Type, string Asset, string Amount, int Count)
{
    public static StatementTotalResponse From(MerchantTotal total)
    {
        ArgumentNullException.ThrowIfNull(total);
        return new StatementTotalResponse(total.Type.ToString(), total.Amount.Asset.Id.ToString(), total.Amount.ToFixedString(), total.Count);
    }
}

/// <summary>One movement on the merchant's books: what it is, its amount, and the payment it belongs to.</summary>
public sealed record StatementMovementResponse(Guid EntryId, Guid OrderId, string Kind, DateTimeOffset At, string Type, string Asset, string Amount)
{
    public static StatementMovementResponse From(MerchantMovement movement)
    {
        ArgumentNullException.ThrowIfNull(movement);
        return new StatementMovementResponse(
            movement.EntryId,
            movement.OrderId,
            movement.Kind,
            movement.At,
            movement.Type.ToString(),
            movement.Amount.Asset.Id.ToString(),
            movement.Amount.ToFixedString());
    }
}

/// <summary>
/// The merchant's books for the days <c>from</c> to <c>to</c> (both included, in <c>timeZone</c>): the balances before and after,
/// the totals over the whole period, and a page of the movements, oldest first. Opening plus the movements is the closing.
/// </summary>
public sealed record StatementResponse(
    string TimeZone,
    string From,
    string To,
    StatementBalanceResponse Opening,
    StatementBalanceResponse Closing,
    IReadOnlyList<StatementTotalResponse> Totals,
    IReadOnlyList<StatementMovementResponse> Movements,
    int MovementCount,
    int Skip,
    int Limit,
    bool HasMore)
{
    public static StatementResponse FromView(MerchantStatementView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var statement = view.Statement;
        return new StatementResponse(
            view.TimeZone,
            view.FirstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            view.LastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StatementBalanceResponse.From(statement.Opening),
            StatementBalanceResponse.From(statement.Closing),
            [.. statement.Totals.Select(StatementTotalResponse.From)],
            [.. statement.Movements.Select(StatementMovementResponse.From)],
            statement.MovementCount,
            view.Skip,
            view.Limit,
            view.HasMore);
    }
}
