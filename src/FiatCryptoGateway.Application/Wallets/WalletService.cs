using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What the app shows first: whose wallet it is and what is in it.</summary>
/// <param name="Wallet">The wallet.</param>
/// <param name="Balances">What it holds, one for each of its currencies.</param>
/// <param name="MostItMayHold">The most it may hold in its currency.</param>
/// <param name="Holder">Whoever signed up for it.</param>
public sealed record WalletView(PersonalWallet Wallet, IReadOnlyList<WalletBalance> Balances, Money MostItMayHold, WalletHolder Holder);

/// <summary>A movement, and whether it had been made before: the same request came again.</summary>
public sealed record WalletMovementMade(WalletMovement Movement, bool MadeBefore);

/// <summary>Part of a statement, the latest first, and what to ask for next: movements before that number, or nothing more.</summary>
public sealed record WalletMovementPage(IReadOnlyList<WalletMovement> Movements, int? Next);

/// <summary>Whether people's wallets are what the books say, for staff.</summary>
/// <param name="Wallets">How many wallets there are.</param>
/// <param name="Held">What they hold together, in each currency.</param>
/// <param name="Differences">What does not add up. There should be nothing.</param>
public sealed record WalletBooksCheck(int Wallets, IReadOnlyList<Money> Held, IReadOnlyList<WalletBooksLine> Differences)
{
    public bool AddUp => Differences.Count == 0;
}

/// <summary>
/// People's wallets: showing one, and moving money in it. A wallet is opened when somebody signs up (<see cref="WalletAccessService"/>). Money
/// comes and goes by request for now, because cards and shops come later. The rules of the balance (<see cref="WalletBalance"/>), of whose
/// money may move (<see cref="WalletStanding"/>) and the books are the real ones.
/// </summary>
public sealed class WalletService(
    IWalletStore store, IWalletHolderStore holders, AssetCatalog catalog, IOptions<WalletOptions> options, TimeProvider time)
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;

    /// <summary>The licensed company that will issue the wallets and hold the money. None is connected: the gateway plays it.</summary>
    public const string SandboxIssuer = "sandbox-wallet-issuer";

    // Movements of one wallet come from one person, so more than a few at the same moment is not somebody paying.
    private const int MaxTries = 20;

    /// <summary>The currency a wallet holds.</summary>
    public Asset Currency => catalog.Get(AssetId.Fiat(options.Value.Currency));

    private Money MostItMayHold => new(options.Value.MostItMayHold, Currency);

    public async Task<WalletView> GetAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var wallet = await store.FindAsync(walletId, cancellationToken) ?? throw NotFound();
        var holder = await holders.FindAsync(walletId, cancellationToken) ?? throw NotFound();
        return new WalletView(wallet, await store.ListBalancesAsync(walletId, cancellationToken), MostItMayHold, holder);
    }

    /// <summary>What the wallet holds in <see cref="Currency"/>.</summary>
    public WalletBalance BalanceOf(WalletView wallet)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return BalanceIn(wallet.Balances);
    }

    /// <summary>
    /// The statement, the latest movement first: <paramref name="limit"/> movements (20 unless asked, 1 to 100), from the one before number
    /// <paramref name="before"/> on when that is given.
    /// </summary>
    public async Task<WalletMovementPage> ListMovementsAsync(Guid walletId, int? before, int? limit, CancellationToken cancellationToken)
    {
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            throw new GatewayRuleException("INVALID_LIMIT", $"limit must be from 1 to {MaxLimit}.");
        }

        if (before < 1)
        {
            throw new GatewayRuleException("INVALID_POSITION", "before must be the number of a movement.");
        }

        // One more than was asked for says whether there are more. Movements are numbered without gaps, but a page is not worked out from that.
        var found = await store.ListMovementsAsync(walletId, Currency.Id, before, size + 1, cancellationToken);
        return found.Count > size ? new WalletMovementPage([.. found.Take(size)], found[size - 1].Number) : new WalletMovementPage(found, Next: null);
    }

    /// <summary>Adds money to the wallet, once for each <paramref name="requestId"/>.</summary>
    public Task<WalletMovementMade> AddMoneyAsync(
        Guid walletId, decimal amount, string description, string requestId, CancellationToken cancellationToken) =>
        MoveAsync(
            walletId,
            WalletMovementKind.MoneyAdded,
            amount,
            description,
            requestId,
            (balance, money) => balance.Add(money, MostItMayHold, description, requestId, time.GetUtcNow()),
            cancellationToken);

    /// <summary>Pays a shop out of the wallet, once for each <paramref name="requestId"/>.</summary>
    public Task<WalletMovementMade> PayAsync(
        Guid walletId, decimal amount, string shop, string requestId, CancellationToken cancellationToken) =>
        MoveAsync(
            walletId,
            WalletMovementKind.Payment,
            amount,
            shop,
            requestId,
            (balance, money) => balance.Pay(money, shop, requestId, time.GetUtcNow()),
            cancellationToken);

    /// <summary>Compares every balance with the books.</summary>
    public async Task<WalletBooksCheck> CheckBooksAsync(CancellationToken cancellationToken)
    {
        var lines = await store.ReadBooksAsync(cancellationToken);
        return new WalletBooksCheck(
            lines.Where(line => line.WalletId is not null).Select(line => line.WalletId).Distinct().Count(),
            [.. lines
                .Where(line => line.WalletId is not null)
                .GroupBy(line => line.Currency)
                .OrderBy(currency => currency.Key.ToString(), StringComparer.Ordinal)
                .Select(currency => new Money(currency.Sum(line => line.Balance), catalog.Get(currency.Key)))],
            [.. lines.Where(line => !line.AddsUp)]);
    }

    private static ResourceNotFoundException NotFound() => new("The wallet was not found.");

    private WalletBalance BalanceIn(IReadOnlyList<WalletBalance> balances) =>
        balances.FirstOrDefault(held => held.Amount.Asset == Currency) ?? throw NotFound();

    private async Task<WalletMovementMade> MoveAsync(
        Guid walletId,
        WalletMovementKind kind,
        decimal amount,
        string description,
        string requestId,
        Func<WalletBalance, Money, WalletMovement> move,
        CancellationToken cancellationToken)
    {
        var money = new Money(amount, Currency);
        for (var tries = 1; ; tries++)
        {
            // The balance is read before the request is looked up. If the same request is being answered at this very moment, then either its
            // movement is found, or the balance read here is no longer the latest and nothing is saved.
            var balance = BalanceIn(await store.ListBalancesAsync(walletId, cancellationToken));
            if (await store.FindMovementAsync(walletId, requestId, cancellationToken) is { } made)
            {
                return made.IsWhatWasAsked(kind, money, description)
                    ? new WalletMovementMade(made, MadeBefore: true)
                    : throw new GatewayRuleException("IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was used with a different request.");
            }

            var standing = await holders.FindStandingAsync(walletId, cancellationToken) ?? throw NotFound();
            if (standing.WhyMoneyStands(time.GetUtcNow()) is { } refusal)
            {
                throw refusal;
            }

            var movement = move(balance, money);
            try
            {
                await store.SaveMovementAsync(balance, movement, WalletPostings.For(balance, movement), cancellationToken);
                return new WalletMovementMade(movement, MadeBefore: false);
            }
            catch (WalletConcurrencyException)
            {
                // Another movement was first, or a freeze. It may have left too little, or have been this same request: look again.
                if (tries == MaxTries)
                {
                    throw new GatewayRuleException("WALLET_BUSY", "This wallet has too many payments at the same moment. Try again.");
                }
            }
        }
    }
}
