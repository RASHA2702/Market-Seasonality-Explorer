using FiatCryptoGateway.Domain.Assets;

namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>
/// A person's wallet: what they have in the app. It is not a crypto wallet (a merchant's is a settlement wallet, and is never called just
/// a wallet). The money in it is held by a licensed company, never by us; the gateway keeps the balances and the books. A wallet has a
/// balance for each currency it can be spent in: rupees today.
/// </summary>
/// <param name="WalletId">The gateway's own identifier. Whose it is, is kept with <see cref="WalletHolder"/>, apart from the money.</param>
/// <param name="OpenedAt">When it was opened.</param>
public sealed record PersonalWallet(Guid WalletId, DateTimeOffset OpenedAt);

/// <summary>Why the money in a wallet changed.</summary>
public enum WalletMovementKind
{
    /// <summary>Money was added to the wallet.</summary>
    MoneyAdded,

    /// <summary>The person paid a shop out of the wallet.</summary>
    Payment,

    /// <summary>What was left went back to a card it had come from.</summary>
    SentBack,
}

/// <summary>One change of a balance. Movements are never changed or taken back: what puts one right is another one.</summary>
/// <param name="MovementId">The gateway's own identifier.</param>
/// <param name="WalletId">The wallet.</param>
/// <param name="Number">1, 2, 3 and so on, in the order the movements of this balance happened. None is ever missing.</param>
/// <param name="Kind">Why the money changed, which also says whether it went in or out.</param>
/// <param name="Amount">How much, always more than nothing.</param>
/// <param name="BalanceAfter">What the balance was right after it, never less than nothing.</param>
/// <param name="Description">Where the money came from or went, in words for the person.</param>
/// <param name="RequestId">What the app asked for it with. The same request sent twice is one movement.</param>
/// <param name="At">When it happened.</param>
public sealed record WalletMovement(
    Guid MovementId,
    Guid WalletId,
    int Number,
    WalletMovementKind Kind,
    Money Amount,
    Money BalanceAfter,
    string Description,
    string RequestId,
    DateTimeOffset At)
{
    /// <summary>Whether this kind of movement puts money into the wallet. If not, it takes money out.</summary>
    public static bool PutsMoneyIn(WalletMovementKind kind) => kind switch
    {
        WalletMovementKind.MoneyAdded => true,
        WalletMovementKind.Payment or WalletMovementKind.SentBack => false,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "This kind of movement has no direction yet."),
    };

    public bool IsIn => PutsMoneyIn(Kind);

    /// <summary>Whether this movement is what is asked for again: the same kind, amount and place.</summary>
    public bool IsWhatWasAsked(WalletMovementKind kind, Money amount, string description) =>
        Kind == kind && Amount == amount && string.Equals(Description, description, StringComparison.Ordinal);
}

/// <summary>
/// What a person has in one currency, and the rules it moves by: it starts empty, changes only by a <see cref="WalletMovement"/>, is always
/// what the movements add up to, never goes below nothing, and nothing is added above the most it may hold. Money is never lent.
/// </summary>
public sealed class WalletBalance
{
    public const int MaxDescriptionLength = 100;
    public const int MaxRequestIdLength = 255;

    private WalletBalance(Guid walletId, string issuer, Money amount, int movementCount, int version)
    {
        WalletId = walletId;
        Issuer = issuer;
        Amount = amount;
        MovementCount = movementCount;
        Version = version;
    }

    public Guid WalletId { get; }

    /// <summary>The licensed company that issues the wallet in this currency and holds the money.</summary>
    public string Issuer { get; }

    /// <summary>How much there is now.</summary>
    public Money Amount { get; private set; }

    /// <summary>How many movements there were, and so the number of the last one.</summary>
    public int MovementCount { get; private set; }

    /// <summary>Raised by the store with each change, so that two changes made at the same moment are not both made from the same balance.</summary>
    public int Version { get; set; }

    /// <summary>A new, empty balance.</summary>
    public static WalletBalance Open(Guid walletId, string issuer, Asset currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        return new WalletBalance(walletId, issuer, Money.Zero(currency), movementCount: 0, version: 0);
    }

    /// <summary>A balance as a store kept it.</summary>
    public static WalletBalance Restore(Guid walletId, string issuer, Money amount, int movementCount, int version) =>
        new(walletId, issuer, amount, movementCount, version);

    public WalletBalance Copy() => new(WalletId, Issuer, Amount, MovementCount, Version);

    /// <summary>Why this much more cannot be put in; null when it can.</summary>
    public GatewayRuleException? WhyItDoesNotFit(Money amount, Money mostItMayHold)
    {
        ArgumentNullException.ThrowIfNull(mostItMayHold);
        RequirePositive(amount);
        var room = mostItMayHold.Subtract(Amount);
        return room.IsNegative || amount.Subtract(room).IsPositive
            ? new GatewayRuleException("WALLET_FULL", $"The wallet has {Amount} in it and may hold no more than {mostItMayHold}.")
            : null;
    }

    /// <summary>Why this much cannot be taken out; null when it can.</summary>
    public GatewayRuleException? WhyItIsNotEnough(Money amount)
    {
        RequirePositive(amount);
        return Amount.Subtract(amount).IsNegative
            ? new GatewayRuleException("NOT_ENOUGH_MONEY", $"The wallet has {Amount} in it, which is less than {amount}.")
            : null;
    }

    /// <summary>Adds money.</summary>
    /// <param name="amount">How much.</param>
    /// <param name="mostItMayHold">The most this balance may hold afterwards.</param>
    /// <param name="description">Where it came from.</param>
    /// <param name="requestId">What it was asked for with.</param>
    /// <param name="at">When.</param>
    public WalletMovement Add(Money amount, Money mostItMayHold, string description, string requestId, DateTimeOffset at)
    {
        if (WhyItDoesNotFit(amount, mostItMayHold) is { } refusal)
        {
            throw refusal;
        }

        return Move(WalletMovementKind.MoneyAdded, amount, Amount.Add(amount), description, requestId, at);
    }

    /// <summary>Pays a shop. What is not in the wallet cannot be spent.</summary>
    /// <param name="amount">How much.</param>
    /// <param name="shop">Who is paid.</param>
    /// <param name="requestId">What it was asked for with.</param>
    /// <param name="at">When.</param>
    public WalletMovement Pay(Money amount, string shop, string requestId, DateTimeOffset at) =>
        TakeOut(WalletMovementKind.Payment, amount, shop, requestId, at);

    /// <summary>Sends money back to a card it came from.</summary>
    /// <param name="amount">How much.</param>
    /// <param name="card">The card.</param>
    /// <param name="requestId">What it was asked for with.</param>
    /// <param name="at">When.</param>
    public WalletMovement SendBack(Money amount, string card, string requestId, DateTimeOffset at) =>
        TakeOut(WalletMovementKind.SentBack, amount, card, requestId, at);

    internal static void RequirePositive(Money amount)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (!amount.IsPositive)
        {
            throw new GatewayRuleException("INVALID_AMOUNT", "The amount must be more than nothing.");
        }
    }

    private WalletMovement TakeOut(WalletMovementKind kind, Money amount, string description, string requestId, DateTimeOffset at)
    {
        if (WhyItIsNotEnough(amount) is { } refusal)
        {
            throw refusal;
        }

        return Move(kind, amount, Amount.Subtract(amount), description, requestId, at);
    }

    private WalletMovement Move(
        WalletMovementKind kind, Money amount, Money after, string description, string requestId, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(description.Length, MaxDescriptionLength, nameof(description));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestId.Length, MaxRequestIdLength, nameof(requestId));
        var movement = new WalletMovement(Guid.NewGuid(), WalletId, MovementCount + 1, kind, amount, after, description, requestId, at);
        Amount = after;
        MovementCount = movement.Number;
        return movement;
    }
}
