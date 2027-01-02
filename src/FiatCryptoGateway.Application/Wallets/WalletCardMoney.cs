using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>Money between somebody's wallet and their cards that they have to be told about, because it is not where they sent it.</summary>
/// <param name="TopUps">Payments by card whose money is not in the wallet, the last one first.</param>
/// <param name="SendBacks">What has left the wallet and is not on its card yet, the last one first.</param>
public sealed record CardMoneyToTell(IReadOnlyList<TopUp> TopUps, IReadOnlyList<SendBack> SendBacks);

/// <summary>
/// What somebody is told about their cards whenever they look at their wallet. Usually they saw at once how it ended, but they may have closed
/// the app before that, or lost the connection. So whatever has not ended is told until it has; and a card that came to nothing is told for
/// another day, unless they have used one since.
/// </summary>
public sealed class WalletCardMoney(ITopUpStore topUps, ISendBackStore sendBacks, TimeProvider time)
{
    /// <summary>For how long somebody is told that a card came to nothing.</summary>
    private static readonly TimeSpan ToldFor = TimeSpan.FromDays(1);

    /// <summary>Far more than anybody does with cards while something is on its way.</summary>
    private const int MostLookedAt = 50;

    public async Task<CardMoneyToTell> ReadAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var paid = await topUps.ListLatestAsync(walletId, MostLookedAt, cancellationToken);
        var sentBack = await sendBacks.ListLatestAsync(walletId, MostLookedAt, cancellationToken);
        var now = time.GetUtcNow();
        return new CardMoneyToTell(
            [.. paid.Where((topUp, place) => HasNotEnded(topUp) || (place == 0 && CameToNothing(topUp) && now - topUp.Since < ToldFor))],
            [.. sentBack.Where(sendBack => sendBack.Status == SendBackStatus.Returning)]);
    }

    private static bool HasNotEnded(TopUp topUp) => topUp.IsUnderWay || topUp.IsOnItsWay;

    /// <summary>Whoever took another card instead knows what became of the one before it.</summary>
    private static bool CameToNothing(TopUp topUp) =>
        topUp.Status is TopUpStatus.NotTaken or TopUpStatus.Returned && topUp.Reason != DeclineCodes.Superseded;
}
