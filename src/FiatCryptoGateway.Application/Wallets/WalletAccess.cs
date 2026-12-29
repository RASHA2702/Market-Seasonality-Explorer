using System.Buffers.Text;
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
/// </summary>
public sealed class WalletAccessService(
    IWalletAccessStore access,
    IWalletHolderStore holders,
    IWalletCodeStore codes,
    IWalletMailer mailer,
    WalletService wallets,
    IOptions<WalletAccessOptions> options,
    TimeProvider time,
    ILogger<WalletAccessService> logger)
    : AccessService("Wallet holder", TokenPrefix, access, time, logger)
{
    public const string TokenPrefix = "whs_";

    private const int TicketBytes = 32;
    private static readonly int TicketLength = WalletCodes.TicketPrefix.Length + Base64Url.GetEncodedLength(TicketBytes);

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
        return await holders.FindByAddressAsync(to, cancellationToken) is null
            ? await SendAsync(WalletCodePurpose.SignUp, to, walletId: null, passwordHash, WalletMails.SignUp, cancellationToken)
            : await SendAsync(WalletCodePurpose.SignUp, to, walletId: null, passwordHash, mail: null, cancellationToken);
    }

    /// <summary>Starts signing in: mails a code when the address and the password belong together. Null when they do not.</summary>
    public async Task<WalletCodeSent?> StartSignInAsync(string? address, string? password, CancellationToken cancellationToken)
    {
        var holder = MailAddresses.TryParse(address) is { } name ? await holders.FindByAddressAsync(name, cancellationToken) : null;
        if (!IsPassword(password, holder?.PasswordHash))
        {
            if (holder is null)
            {
                LogUnknown();
            }
            else
            {
                await CountWrongPasswordAsync(AccountOf(holder.WalletId), cancellationToken);
            }

            return null;
        }

        var account = AccountOf(holder!.WalletId);
        if (await IsBlockedAsync(account, await Store.GetGuardAsync(account, cancellationToken), Time.GetUtcNow(), cancellationToken))
        {
            throw Paused();
        }

        return await SendAsync(WalletCodePurpose.SignIn, holder.Address, holder.WalletId, passwordHash: null, WalletMails.SignIn, cancellationToken);
    }

    /// <summary>
    /// Finishes signing up or signing in with the code that was mailed, and opens a session. Somebody who signs up gets their wallet here,
    /// with nothing in it.
    /// </summary>
    public async Task<AccessSignIn> EnterCodeAsync(string? ticket, string? code, CancellationToken cancellationToken)
    {
        if (!HasPrefix(ticket, WalletCodes.TicketPrefix) || ticket!.Length != TicketLength)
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
                WalletCodes.HashTicket(ticket), WalletCodes.Hash(ticket, typed), Rules.MaxFailedAttempts, now, cancellationToken)
            ?? throw NoLongerWorks();
        if (!tried.WasRight)
        {
            if (tried.Sent.WalletId is { } walletId)
            {
                await FailAsync(AccountOf(walletId), now, cancellationToken);
            }

            throw tried.TriesLeft > 0 ? NotTheCode() : NoLongerWorks();
        }

        var holder = tried.Sent.WalletId is { } known
            ? await holders.FindAsync(known, cancellationToken) ?? throw NoLongerWorks()
            : await OpenWalletAsync(tried.Sent, now, cancellationToken);
        return await OpenSessionAsync(ToAccount(holder), totpStep: null, now, cancellationToken) ?? throw Paused();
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
        await holders.FindAsync(Guid.Parse(name), cancellationToken) is { } holder ? ToAccount(holder) : null;

    /// <summary>What the sign-in state and the log call somebody: their wallet's identifier. Their address is nobody's business there.</summary>
    private static string AccountOf(Guid walletId) => walletId.ToString();

    private static AccessAccount ToAccount(WalletHolder holder) => new(AccountOf(holder.WalletId), holder.Address, holder.PasswordHash);

    private static GatewayRuleException NotTheCode() =>
        new("CODE_NOT_VALID", "That is not the code we sent. Look for the latest mail from us, and enter the 6 digits in it.");

    private static GatewayRuleException NoLongerWorks() => new("CODE_NO_LONGER_WORKS", "This code no longer works. Ask for a new one.");

    private GatewayRuleException Paused() =>
        new("SIGN_IN_PAUSED", string.Create(
            CultureInfo.InvariantCulture,
            $"Too many wrong codes were entered, so signing in is paused for up to {Rules.LockoutMinutes} minutes. Try again then."));

    /// <summary>Opens the wallet of somebody whose address is now known to be theirs.</summary>
    private async Task<WalletHolder> OpenWalletAsync(WalletCode sent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var walletId = Guid.NewGuid();
        var holder = new WalletHolder(walletId, sent.Address, sent.PasswordHash!, now);
        var balance = WalletBalance.Open(walletId, WalletService.SandboxIssuer, wallets.Currency);
        return await holders.AddAsync(holder, new PersonalWallet(walletId, HolderName: null, now), [balance], cancellationToken)
            ? holder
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
        var ticket = WalletCodes.TicketPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TicketBytes));
        var code = WalletCodes.NewCode();
        var kept = new WalletCode(
            WalletCodes.HashTicket(ticket),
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
