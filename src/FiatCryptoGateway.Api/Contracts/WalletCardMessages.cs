using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>
/// What somebody is told when the money on their card did not get into their wallet: why, and what became of the money. One place for the wording,
/// so that it is easy to review.
/// <para>
/// A bank that agrees sets the money aside, and the gateway takes it only after that. So when nothing was taken, the bank may still show it as
/// pending for some days. Everybody is told that, except when the bank itself said no, or they used another card.
/// </para>
/// </summary>
internal static class WalletCardMessages
{
    private static readonly Dictionary<string, string> SaidByTheBank = new(StringComparer.Ordinal)
    {
        [DeclineCodes.DoNotHonor] = "Your bank said no.",
        [DeclineCodes.InsufficientFunds] = "There is not enough money on this card.",
        [DeclineCodes.ExpiredCard] = "This card has expired.",
        [DeclineCodes.IncorrectSecurityCode] = "The security code was not the one on the card.",
        [DeclineCodes.AuthenticationFailed] = "The code from your bank was wrong too often.",
        [DeclineCodes.Superseded] = "You used another card instead.",
    };

    private static readonly Dictionary<string, string> Others = new(StringComparer.Ordinal)
    {
        [DeclineCodes.TimedOut] = "Your bank did not agree in time.",
        [DeclineCodes.RailUnavailable] = "Your bank could not be reached.",
        ["WALLET_FROZEN"] = "Your wallet was frozen in the meantime.",
        ["PAPERS_NOT_APPROVED"] = "Your passport and visa are not approved any more.",
        ["VISA_OVER"] = "Your visa ended in the meantime.",
        ["WALLET_FULL"] = "There was no more room for it in your wallet.",
        ["MONTHLY_LIMIT"] = "It was more than you could still add this month.",
    };

    /// <summary>The codes that have a message of their own. Anything else is told without a reason, and never claims one.</summary>
    public static IReadOnlyCollection<string> Codes => [.. SaidByTheBank.Keys, .. Others.Keys];

    public static string For(TopUpStatus status, string reason)
    {
        var bank = SaidByTheBank.GetValueOrDefault(reason);
        var why = bank ?? Others.GetValueOrDefault(reason, "This did not work.");
        var money = status switch
        {
            TopUpStatus.Returning => "All of the money is going back to your card.",
            TopUpStatus.Returned => "All of the money went back to your card. Your bank may take some days to show it.",
            _ when bank is not null => "Nothing was taken from your card.",
            _ => "Nothing was taken from your card. If your bank shows it as pending, that goes away by itself after some days.",
        };
        return $"{why} {money}";
    }
}
