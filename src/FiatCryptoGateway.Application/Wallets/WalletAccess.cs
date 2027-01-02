using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>A code is on its way.</summary>
/// <param name="Ticket">What to send back with the code. It is shown here once.</param>
/// <param name="SentTo">The address, as the gateway writes it.</param>
/// <param name="ExpiresAt">From when on the code no longer works.</param>
/// <param name="TestMail">The mail itself, where no mail is sent. Otherwise null.</param>
public sealed record WalletCodeSent(string Ticket, string SentTo, DateTimeOffset ExpiresAt, WalletMail? TestMail);

/// <summary>Which wallet a request is about, and the session that says so.</summary>
public sealed record WalletIdentity(Guid WalletId, Guid SessionId);

/// <summary>A phone is remembered from now on.</summary>
/// <param name="PhoneId">What the gateway calls it.</param>
/// <param name="Secret">What the phone has to keep. With it, the PIN alone opens the wallet. It is shown here once.</param>
public sealed record WalletPhoneRemembered(Guid PhoneId, string Secret);

/// <summary>
/// How people sign up for a wallet and sign in to it: with their e-mail address, a password, and then a code that is mailed to them. Not with
/// a phone number: a visitor's Indian number ends some time after the trip, and their own may not work in India. The sessions are the same as
/// everybody's (<see cref="AccessService"/>).
/// <para>
/// Anyone on the internet can come here, so nothing tells a stranger which addresses have a wallet. Signing up with one that has gets the
/// same answer, and only the mail says so. Signing in fails in the same words, and after as long, whether it is the address or the password
/// that is wrong. Wrong passwords are counted and never pause a person's sign-in, or strangers could keep them out of it. Wrong codes do:
/// they take someone who knows the password.
/// </para>
/// <para>
/// Freezing the wallet signs everybody out, and takes only the address and the password when it has to be done from somewhere else.
/// </para>
/// <para>
/// On a phone that somebody signed in on, the gateway can be asked to remember it. The phone then keeps a secret that stands for the password and
/// the mailed code, and opens the wallet with the PIN alone, until the wallet is frozen or the phone is forgotten.
/// </para>
/// </summary>
public sealed class WalletAccessService(
    IWalletAccessStore access,
    IWalletHolderStore holders,
    IWalletCodeStore codes,
    IWalletMailer mailer,
    WalletService wallets,
    WalletPeople people,
    WalletPins pins,
    IOptions<WalletAccessOptions> options,
    TimeProvider time,
    ILogger<WalletAccessService> logger)
    : AccessService("Wallet holder", TokenPrefix, access, time, logger)
{
    public const string TokenPrefix = "whs_";

    /// <summary>What the secret that a phone keeps starts with.</summary>
    public const string PhonePrefix = "whp_";

    private const int SecretBytes = 32;

    protected override AccessOptions Rules => options.Value;

    public static bool IsSessionToken(string? token) => HasPrefix(token, TokenPrefix);

    /// <summary>
    /// Starts signing up: mails a code to the address. There is no wallet until the code comes back, so nobody gets one with an address that is
    /// not theirs, or that they mistyped.
    /// </summary>
    public async Task<WalletCodeSent> SignUpAsync(string? address, string? password, CancellationToken cancellationToken)
    {
        var to = MailAddresses.Parse(address);
        mailer.EnsureMayWriteTo(to);
        if (!PasswordHashing.IsAllowedPassword(password))
        {
            throw new GatewayRuleException(
                "PASSWORD_NOT_ALLOWED",
                $"Choose a password of {PasswordHashing.MinimumPasswordLength} to {PasswordHashing.MaximumPasswordLength} characters.");
        }

        var passwordHash = PasswordHashing.Hash(password!);
        return await holders.FindSignInAsync(to, cancellationToken) is null
            ? await SendAsync(WalletCodePurpose.SignUp, to, walletId: null, passwordHash, WalletMails.SignUp, cancellationToken)
            : await SendAsync(WalletCodePurpose.SignUp, to, walletId: null, passwordHash, mail: null, cancellationToken);
    }

    /// <summary>Starts signing in: mails a code when the address and the password belong together. Null when they do not.</summary>
    public async Task<WalletCodeSent?> StartSignInAsync(string? address, string? password, CancellationToken cancellationToken)
    {
        if (await FindByPasswordAsync(address, password, cancellationToken) is not { } signIn)
        {
            return null;
        }

        var account = AccountOf(signIn.WalletId);
        if (await IsBlockedAsync(account, await Store.GetGuardAsync(account, cancellationToken), Time.GetUtcNow(), cancellationToken))
        {
            throw Paused();
        }

        return await SendAsync(WalletCodePurpose.SignIn, signIn.Address, signIn.WalletId, passwordHash: null, WalletMails.SignIn, cancellationToken);
    }

    /// <summary>
    /// Freezes the wallet of somebody who cannot sign in just now: their phone is gone, and their mail with it. So this asks for no code, and
    /// works while signing in is paused, which may be the work of whoever has the phone. False when the address and the password do not belong
    /// together. Lifting the freeze takes signing in.
    /// </summary>
    public async Task<bool> FreezeAsync(string? address, string? password, CancellationToken cancellationToken)
    {
        if (await FindByPasswordAsync(address, password, cancellationToken) is not { } signIn)
        {
            return false;
        }

        await people.FreezeAsync(signIn.WalletId, cancellationToken);
        return true;
    }

    /// <summary>
    /// Finishes signing up or signing in with the code that was mailed, and opens a session. Somebody who signs up gets their wallet here,
    /// with nothing in it.
    /// </summary>
    public async Task<AccessSignIn> EnterCodeAsync(string? ticket, string? code, CancellationToken cancellationToken)
    {
        if (!IsSecret(ticket, WalletCodes.TicketPrefix))
        {
            throw NoLongerWorks();
        }

        var typed = code?.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (typed is not { Length: WalletCodes.CodeLength } || !typed.All(char.IsAsciiDigit))
        {
            throw NotTheCode();
        }

        var now = Time.GetUtcNow();
        var tried = await codes.TryAsync(
                WalletCodes.HashSecret(ticket), WalletCodes.Hash(ticket, typed), Rules.MaxFailedAttempts, now, cancellationToken)
            ?? throw NoLongerWorks();
        if (!tried.WasRight)
        {
            if (tried.Sent.WalletId is { } walletId)
            {
                await FailAsync(AccountOf(walletId), now, cancellationToken);
            }

            throw tried.TriesLeft > 0 ? NotTheCode() : NoLongerWorks();
        }

        var signIn = tried.Sent.WalletId is { } known
            ? await holders.FindSignInAsync(known, cancellationToken) ?? throw NoLongerWorks()
            : await OpenWalletAsync(tried.Sent, now, cancellationToken);
        return await OpenSessionAsync(ToAccount(signIn), totpStep: null, now, cancellationToken) ?? throw Paused();
    }

    /// <summary>
    /// They choose a PIN, the first one or another. That takes the password again: whoever finds the app open on somebody's phone cannot make the PIN
    /// their own and pay with it.
    /// </summary>
    public async Task<WalletHolder> ChoosePinAsync(Guid walletId, string? password, string? pin, CancellationToken cancellationToken)
    {
        var chosen = WalletPin.ReadChoice(pin);
        var signIn = await holders.FindSignInAsync(walletId, cancellationToken);
        if (!IsPassword(password, signIn?.PasswordHash))
        {
            await CountWrongPasswordAsync(AccountOf(walletId), cancellationToken);
            throw new GatewayRuleException("WRONG_PASSWORD", "That is not your password.");
        }

        return await pins.ChooseAsync(walletId, chosen, cancellationToken);
    }

    /// <summary>Remembers the phone that asks, which is signed in. It has to have a PIN to open the wallet with.</summary>
    public async Task<WalletPhoneRemembered> RememberPhoneAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var (phoneId, secret) = (Guid.NewGuid(), NewSecret(PhonePrefix));
        await people.ChangeAsync(
            walletId, (holder, now) => holder.RememberPhone(new RememberedPhone(phoneId, WalletCodes.HashSecret(secret), now)), cancellationToken);
        return new WalletPhoneRemembered(phoneId, secret);
    }

    /// <summary>Forgets a phone of theirs. Whoever is signed in on it stays so until the session ends.</summary>
    public Task ForgetPhoneAsync(Guid walletId, Guid phoneId, CancellationToken cancellationToken) =>
        people.ChangeAsync(walletId, (holder, now) => holder.ForgetPhone(phoneId, now), cancellationToken);

    /// <summary>
    /// Opens a session on a phone that is remembered, with the PIN. Null when the phone is not, or not any more: then it takes the password and a
    /// mailed code again. Only a phone that is remembered gets to try a PIN.
    /// </summary>
    public async Task<AccessSignIn?> OpenOnPhoneAsync(string? secret, string? pin, CancellationToken cancellationToken)
    {
        if (!IsSecret(secret, PhonePrefix) ||
            await holders.FindSignInByPhoneAsync(WalletCodes.HashSecret(secret), cancellationToken) is not { } signIn)
        {
            return null;
        }

        await pins.CheckAsync(signIn.WalletId, pin);
        return await OpenSessionAsync(ToAccount(signIn), totpStep: null, Time.GetUtcNow(), cancellationToken) ?? throw Paused();
    }

    /// <summary>Which wallet a session token opens; null when the session has ended for any reason.</summary>
    public async Task<WalletIdentity?> FindWalletAsync(string? token, CancellationToken cancellationToken) =>
        await AuthenticateAsync(token, cancellationToken) is { } person ? new WalletIdentity(Guid.Parse(person.Account), person.SessionId) : null;

    /// <summary>Ends the session. The wallet and its money stay.</summary>
    public Task SignOutAsync(WalletIdentity wallet, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var account = AccountOf(wallet.WalletId);
        return SignOutAsync(new AccessIdentity(account, account, wallet.SessionId, ExpiresAt: default), cancellationToken);
    }

    protected override async Task<AccessAccount?> FindAccountAsync(string name, CancellationToken cancellationToken) =>
        await holders.FindSignInAsync(Guid.Parse(name), cancellationToken) is { } signIn ? ToAccount(signIn) : null;

    private static string NewSecret(string prefix) => prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SecretBytes));

    /// <summary>Whether this can be one that <see cref="NewSecret"/> made.</summary>
    private static bool IsSecret([NotNullWhen(true)] string? text, string prefix) =>
        HasPrefix(text, prefix) && text!.Length == prefix.Length + Base64Url.GetEncodedLength(SecretBytes);

    /// <summary>What the sign-in state and the log call somebody: their wallet's identifier. Their address is nobody's business there.</summary>
    private static string AccountOf(Guid walletId) => walletId.ToString();

    /// <summary>Everybody's session ends when the password changes, and when everybody was signed out.</summary>
    private static AccessAccount ToAccount(WalletSignIn signIn) => new(
        AccountOf(signIn.WalletId), signIn.Address, string.Create(CultureInfo.InvariantCulture, $"{signIn.PasswordHash}\n{signIn.SignOuts}"));

    private static GatewayRuleException NotTheCode() =>
        new("CODE_NOT_VALID", "That is not the code we sent. Look for the latest mail from us, and enter the 6 digits in it.");

    private static GatewayRuleException NoLongerWorks() => new("CODE_NO_LONGER_WORKS", "This code no longer works. Ask for a new one.");

    private GatewayRuleException Paused() =>
        new("SIGN_IN_PAUSED", string.Create(
            CultureInfo.InvariantCulture,
            $"Too many wrong codes were entered, so signing in is paused for up to {Rules.LockoutMinutes} minutes. Try again then."));

    /// <summary>
    /// Who signs in with this address and this password; null when they do not belong together. A wrong password is counted, and an address that
    /// nobody has takes as long.
    /// </summary>
    private async Task<WalletSignIn?> FindByPasswordAsync(string? address, string? password, CancellationToken cancellationToken)
    {
        var signIn = MailAddresses.TryParse(address) is { } name ? await holders.FindSignInAsync(name, cancellationToken) : null;
        if (IsPassword(password, signIn?.PasswordHash))
        {
            return signIn;
        }

        if (signIn is null)
        {
            LogUnknown();
        }
        else
        {
            await CountWrongPasswordAsync(AccountOf(signIn.WalletId), cancellationToken);
        }

        return null;
    }

    /// <summary>Opens the wallet of somebody whose address is now known to be theirs.</summary>
    private async Task<WalletSignIn> OpenWalletAsync(WalletCode sent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var walletId = Guid.NewGuid();
        var holder = WalletHolder.SignUp(walletId, sent.Address, sent.PasswordHash!, now);
        var balance = WalletBalance.Open(walletId, WalletService.SandboxIssuer, wallets.Currency);
        return await holders.AddAsync(holder, new PersonalWallet(walletId, now), [balance], cancellationToken)
            ? holder.SignIn
            : throw new GatewayRuleException("WALLET_EXISTS", "This address has a wallet by now. Sign in to it instead.");
    }

    /// <summary>
    /// Makes a ticket and a code, and mails the code. With no <paramref name="mail"/> to put it in, the address has a wallet already: the mail
    /// says that instead, and what is kept is a code that nobody was told and no digits come to.
    /// </summary>
    private async Task<WalletCodeSent> SendAsync(
        WalletCodePurpose purpose,
        string address,
        Guid? walletId,
        string? passwordHash,
        Func<string, string, int, WalletMail>? mail,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = Time.GetUtcNow();
        var ticket = NewSecret(WalletCodes.TicketPrefix);
        var code = WalletCodes.NewCode();
        var kept = new WalletCode(
            WalletCodes.HashSecret(ticket),
            purpose,
            address,
            walletId,
            passwordHash,
            mail is null ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes)) : WalletCodes.Hash(ticket, code),
            now,
            now.AddMinutes(settings.CodeMinutes));
        if (!await codes.KeepAsync(kept, settings.CodesPerHour, cancellationToken))
        {
            throw new GatewayRuleException("TOO_MANY_CODES", "Too many codes were sent to this address. Wait an hour, or use the latest one.");
        }

        var shown = await mailer.SendAsync(
            mail is null ? WalletMails.WalletExists(address) : mail(address, code, settings.CodeMinutes), cancellationToken);
        return new WalletCodeSent(ticket, address, kept.ExpiresAt, shown);
    }
}

/// <summary>What the mails say.</summary>
internal static class WalletMails
{
    public static WalletMail SignUp(string address, string code, int minutes) => new(
        address,
        "Your code to open a wallet",
        string.Create(
            CultureInfo.InvariantCulture,
            $"Your code is {code}. It works for {minutes} minutes.\n\n" +
            $"Somebody, probably you, is opening a wallet with this address. If it is not you, do nothing: without the code there is no wallet.\n\n" +
            $"Give this code to nobody. We never ask for it."));

    public static WalletMail SignIn(string address, string code, int minutes) => new(
        address,
        "Your code to sign in to your wallet",
        string.Create(
            CultureInfo.InvariantCulture,
            $"Your code is {code}. It works for {minutes} minutes.\n\n" +
            $"If you are not signing in just now, somebody else knows your password.\n\n" +
            $"Give this code to nobody. We never ask for it."));

    public static WalletMail WalletExists(string address) => new(
        address,
        "You already have a wallet",
        "Somebody, probably you, tried to open a wallet with this address. It has one already, so nothing was changed. Sign in instead.\n\n" +
        "If it was not you, you need do nothing.");
}
