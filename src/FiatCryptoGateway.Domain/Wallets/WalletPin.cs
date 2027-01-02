namespace FiatCryptoGateway.Domain.Wallets;

/// <summary>
/// The PIN somebody pays with. Being signed in says whose wallet it is; the PIN says, with every payment, that it is them who holds the phone. On a
/// phone that is remembered (<see cref="RememberedPhone"/>) it opens the wallet too.
/// </summary>
/// <param name="Kept">What the gateway keeps of it, which is never the PIN itself.</param>
/// <param name="ChosenAt">When they chose it.</param>
/// <param name="WrongTries">How many wrong ones were entered since the last right one.</param>
/// <param name="BlockedAt">When that was once too often; otherwise null. From then on no PIN is right, until they choose another.</param>
public sealed record WalletPin(string Kept, DateTimeOffset ChosenAt, int WrongTries, DateTimeOffset? BlockedAt)
{
    public const int Length = 6;

    /// <summary>Enough to rule out 111111, 121212, 112233 and 123123, which are what people who guess try first.</summary>
    public const int FewestDifferentDigits = 4;

    /// <summary>A PIN as somebody entered it. Anything but six digits can be nobody's, so it is refused here and is not a try.</summary>
    public static string Read(string? typed) =>
        typed is { Length: Length } && typed.All(char.IsAsciiDigit)
            ? typed
            : throw new GatewayRuleException("INVALID_PIN", $"A PIN has {Length} digits.");

    /// <summary>A PIN that somebody would like to have. The ones that are guessed first are refused.</summary>
    public static string ReadChoice(string? typed)
    {
        var pin = Read(typed);
        return pin.Distinct().Count() < FewestDifferentDigits || IsRun(pin, 1) || IsRun(pin, 9)
            ? throw new GatewayRuleException(
                "PIN_TOO_EASY",
                $"That PIN is too easy to guess. Use at least {FewestDifferentDigits} different digits, and not a row like 123456 or 654321.")
            : pin;
    }

    /// <summary>Whether each digit is <paramref name="step"/> more than the one before, where 0 comes after 9. A step of 9 counts down.</summary>
    private static bool IsRun(string pin, int step) => pin.Zip(pin.Skip(1)).All(pair => (pair.First - '0' + step) % 10 == pair.Second - '0');
}

/// <summary>
/// A phone that opens the wallet with the PIN alone. It was signed in with the password and a mailed code once, and has kept a secret since, which
/// stands for both.
/// </summary>
/// <param name="PhoneId">What the gateway calls it.</param>
/// <param name="SecretSha256">The SHA-256 of its secret, in lowercase hex. Only the phone has the secret.</param>
/// <param name="RememberedAt">Since when.</param>
public sealed record RememberedPhone(Guid PhoneId, string SecretSha256, DateTimeOffset RememberedAt);
