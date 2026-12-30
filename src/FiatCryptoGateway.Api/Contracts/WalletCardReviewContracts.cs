using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// Money between a card and somebody's wallet, as staff see it. <c>Kind</c> is <c>TopUp</c> for a card that was given to add money, and
/// <c>SendBack</c> for what the person sent back to a card. <c>Status</c> says where it stands: <c>Started</c> and <c>AwaitingCode</c> while the
/// bank is asked, <c>Approved</c> when the bank has agreed, <c>Taken</c> when the card has paid, <c>Added</c> when it is in the wallet, and
/// <c>NotTaken</c> when it ended and the card paid nothing. Money on its way to a card is <c>Returning</c>, and then <c>Returned</c>.
/// <para>
/// <c>Amount</c>, <c>Fee</c> and <c>Tax</c> are in the wallet's currency; there is no fee for sending money back. <c>OnCard</c> is what the card pays
/// or gets. <c>Reference</c> is the payment's name at the card network, to ask there about it. <c>Reason</c> says why money did not get into the
/// wallet, in the words the person was told. <c>WaitingMinutes</c> says how long money has been on its way where it is now, and is null when none
/// is; <c>Overdue</c> says that it has waited long enough for the alert to report it.
/// </para>
/// </summary>
public sealed record ReviewCardMoneyResponse(
    Guid WalletId,
    Guid Id,
    string Kind,
    string Status,
    string Card,
    string? CardCountry,
    AmountResponse Amount,
    AmountResponse? Fee,
    AmountResponse? Tax,
    string Rate,
    AmountResponse OnCard,
    string? Reference,
    ErrorDetail? Reason,
    DateTimeOffset AskedAt,
    DateTimeOffset Since,
    int? WaitingMinutes,
    bool Overdue)
{
    public static ReviewCardMoneyResponse From(TopUp topUp, DateTimeOffset now, AlertOptions alerts)
    {
        ArgumentNullException.ThrowIfNull(topUp);
        var (cost, card) = (topUp.Cost, topUp.Card!);
        return new ReviewCardMoneyResponse(
            topUp.WalletId,
            topUp.TopUpId,
            nameof(TopUp),
            topUp.Status.ToString(),
            card.Instrument.Label,
            card.Instrument.IssuerCountry,
            AmountResponse.From(cost.Amount),
            AmountResponse.From(cost.Fee),
            AmountResponse.From(cost.Tax),
            WalletTopUpResponse.RateOf(cost.Rate),
            AmountResponse.From(cost.Charged),
            card.RailReference,
            topUp.Reason is { } reason ? new ErrorDetail(reason, WalletCardMessages.For(topUp.Status, reason)) : null,
            card.StartedAt,
            topUp.Since,
            topUp.IsOnItsWay ? Minutes(now - topUp.Since) : null,
            CardMoneyWaits.IsOverdue(topUp, now, alerts));
    }

    public static ReviewCardMoneyResponse From(SendBack sendBack, DateTimeOffset now, AlertOptions alerts)
    {
        ArgumentNullException.ThrowIfNull(sendBack);
        var cost = sendBack.Cost;
        return new ReviewCardMoneyResponse(
            sendBack.WalletId,
            sendBack.SendBackId,
            nameof(SendBack),
            sendBack.Status.ToString(),
            sendBack.Card.Label,
            sendBack.Card.IssuerCountry,
            AmountResponse.From(cost.Amount),
            Fee: null,
            Tax: null,
            WalletTopUpResponse.RateOf(cost.Rate),
            AmountResponse.From(cost.Returned),
            sendBack.RailReference,
            Reason: null,
            sendBack.OfferedAt,
            sendBack.Since,
            sendBack.Status == SendBackStatus.Returning ? Minutes(now - sendBack.Since) : null,
            CardMoneyWaits.IsOverdue(sendBack, now, alerts));
    }

    private static int Minutes(TimeSpan waited) => Math.Max(0, (int)waited.TotalMinutes);
}
