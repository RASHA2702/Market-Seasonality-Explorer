using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// Money that arrived at the gateway's bank by bank transfer and that the gateway has not finished with, or sent back lately, as a
/// reviewer sees it. <c>BankReference</c> is the bank's own name for the money and <c>AccountNumber</c> the account it was sent to;
/// <c>Merchant</c> and <c>OrderId</c> are null for money sent to an account that is none of ours. <c>SenderLabel</c> is the sender as
/// the bank describes them, never a full account number. <c>WaitingMinutes</c> counts from when the gateway recorded the money, up to
/// now or to when it was sent back, and <c>Overdue</c> says it has waited long enough for the alert to report it. Reviewers only
/// watch: the gateway pays the order or sends the money back by itself.
/// </summary>
public sealed record ReviewBankCreditResponse(
    Guid CreditId,
    string BankReference,
    string Status,
    string? ReturnReason,
    string Amount,
    string Currency,
    string Network,
    string? SenderLabel,
    string AccountNumber,
    string? Merchant,
    string? MerchantName,
    Guid? OrderId,
    DateTimeOffset ReceivedAt,
    int WaitingMinutes,
    bool Overdue,
    string? ReturnReference,
    DateTimeOffset? ReturnedAt)
{
    public static ReviewBankCreditResponse From(BankCredit credit, string? merchantName, bool overdue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(credit);
        return new ReviewBankCreditResponse(
            credit.CreditId,
            credit.BankCreditId,
            credit.Status.ToString(),
            credit.ReturnReason,
            credit.Amount.ToFixedString(),
            credit.Amount.Asset.Id.ToString(),
            credit.Network.ToString(),
            credit.SenderLabel,
            credit.AccountNumber,
            credit.ClientId,
            merchantName,
            credit.OrderId,
            credit.ReceivedAt,
            Math.Max(0, (int)((credit.ReturnedAt ?? now) - credit.CreatedAt).TotalMinutes),
            overdue,
            credit.ReturnReference,
            credit.ReturnedAt);
    }
}
