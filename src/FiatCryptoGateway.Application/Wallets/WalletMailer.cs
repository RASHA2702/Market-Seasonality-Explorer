namespace FiatCryptoGateway.Application.Wallets;

/// <summary>An e-mail to someone with a wallet, or to someone who wants one. Plain text.</summary>
public sealed record WalletMail(string To, string Subject, string Text);

/// <summary>What sends mail to people with a wallet.</summary>
public interface IWalletMailer
{
    /// <summary>Refuses an address that this mailer must not write to. Called before anything about the address is kept.</summary>
    void EnsureMayWriteTo(string address);

    /// <summary>
    /// Sends it. A mailer that sends nothing gives the mail back instead, for the app to show; a real one gives null, since what is in the
    /// mail is only for whoever reads that mailbox.
    /// </summary>
    Task<WalletMail?> SendAsync(WalletMail mail, CancellationToken cancellationToken);
}
