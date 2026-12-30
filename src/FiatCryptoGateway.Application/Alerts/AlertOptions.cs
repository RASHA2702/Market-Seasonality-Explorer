using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Alerts;

/// <summary>Who is emailed about problems, how, and when. Section <c>Gateway:Alerts</c>. Off until <see cref="To"/> is set.</summary>
public sealed class AlertOptions
{
    public const string SectionName = "Gateway:Alerts";

    /// <summary>Comma-separated email addresses. Empty: no alerts are sent.</summary>
    public string To { get; set; } = string.Empty;

    public string From { get; set; } = string.Empty;

    public AlertSmtpOptions Smtp { get; set; } = new();

    public int CheckIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// What waits for a reviewer is reported once it has waited this long: a held payment (and again when the review limit passes), a
    /// merchant's new wallet, payout account or business, and a person's passport and visa if something was found about them.
    /// </summary>
    public int ReviewWarnAfterHours { get; set; } = 18;

    /// <summary>While problems stay open, they are emailed again after this long.</summary>
    public int RemindAfterHours { get; set; } = 12;

    /// <summary>Report when no backup has succeeded for this long. 0: backups are not watched (no backup container).</summary>
    public int BackupMaxAgeHours { get; set; }

    /// <summary>
    /// A payment the network approved but the gateway could not capture, or one it captured but its order has not recorded,
    /// is reported once it has been stuck this long. The gateway's own sweep keeps trying meanwhile, so this is for a sweep
    /// that cannot finish (the network is down, or the database is). A card dispute left open this long after its deadline is
    /// reported the same way: the gateway's sweep closes it within seconds, so it is not running. So is money that arrived
    /// by bank transfer and has not been matched to a payment, or pays one not yet completed, this long after the gateway
    /// recorded it; and money somebody adds to their wallet with a card, this long after their bank agreed to it or it was taken.
    /// </summary>
    public int StuckPaymentAfterMinutes { get; set; } = 30;

    /// <summary>
    /// A card dispute still waiting for the merchant's answer is reported once the merchant has this long or less to answer
    /// (the card network counts a dispute left unanswered as lost). The merchant was told when it opened; a person may ask it.
    /// The reviewer console marks the same disputes.
    /// </summary>
    public int DisputeDeadlineWarnHours { get; set; } = 48;

    /// <summary>
    /// A refund the payment network has still not confirmed this long after the merchant asked for it is reported. The gateway
    /// keeps sending it, so this is for a network that stays unreachable or keeps refusing it. So is money that arrived by
    /// bank transfer and is still waiting to be sent back this long after the gateway recorded it, and money that has been on its
    /// way from a wallet back to a card for this long. The reviewer console marks the same refunds and the same money.
    /// </summary>
    public int RefundPendingAfterMinutes { get; set; } = 60;

    /// <summary>
    /// An approval the gateway gave up on after <c>Gateway:Processor:AuthorizationLapseHours</c> may have left the customer
    /// debited, so a person checks the network's own report. It is reported for this many days after it was given up.
    /// </summary>
    public int LapsedApprovalReportDays { get; set; } = 7;

    /// <summary>
    /// A customer's crypto transfer, or the payout to the merchant, that still lacks the blocks it needs this long after it was
    /// seen or sent is reported: it may have been dropped or replaced on the network. A payment in crypto needs a person for
    /// this long before the gateway can do anything more about it.
    /// </summary>
    public int DepositUnconfirmedAfterMinutes { get; set; } = 120;

    /// <summary>
    /// A payout of rupees to a merchant that the payout network has still not confirmed this long after it was sent is reported:
    /// the network may have lost it, or the gateway can no longer follow it (the simulated network forgets payouts when the
    /// gateway restarts). UPI and IMPS take seconds, RTGS minutes, and NEFT goes in half-hourly batches.
    /// </summary>
    public int RupeePayoutUnconfirmedAfterMinutes { get; set; } = 120;

    /// <summary>
    /// A merchant that owes the gateway money and has no payment waiting to be paid out is reported once it has owed this many days
    /// (see <c>MerchantDebtAlertChecks</c>). A working assumption until the lawyer says how long the gateway may wait (A4).
    /// </summary>
    public int MerchantOwesAfterDays { get; set; } = 7;

    /// <summary>The reviewer console's address, linked from every email.</summary>
    public Uri? ConsoleUrl { get; set; }

    public IReadOnlyList<string> Recipients => To.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool IsOn => Recipients.Count > 0;
}

/// <summary>The mail server alerts are sent through. Keep <see cref="Password"/> in an environment variable or secret store.</summary>
public sealed class AlertSmtpOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary><c>StartTls</c> (default, port 587), <c>SslOnConnect</c> (port 465), or <c>None</c> for a mail server on this machine only.</summary>
    public string Security { get; set; } = "StartTls";
}

public sealed class AlertOptionsValidator : IValidateOptions<AlertOptions>
{
    private static readonly string[] SecurityModes = ["StartTls", "SslOnConnect", "None"];

    public ValidateOptionsResult Validate(string? name, AlertOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.CheckIntervalMinutes is < 1 or > 60 || options.RemindAfterHours is < 1 or > 168 ||
            options.ReviewWarnAfterHours is < 0 or > 168 || options.BackupMaxAgeHours is < 0 or > 168)
        {
            failures.Add("Alerts CheckIntervalMinutes must be 1 to 60; RemindAfterHours 1 to 168; ReviewWarnAfterHours and BackupMaxAgeHours 0 to 168.");
        }

        if (options.StuckPaymentAfterMinutes is < 5 or > 1_440 || options.LapsedApprovalReportDays is < 1 or > 90)
        {
            failures.Add("Alerts StuckPaymentAfterMinutes must be 5 to 1440 and LapsedApprovalReportDays 1 to 90.");
        }

        if (options.DisputeDeadlineWarnHours is < 1 or > 168 || options.RefundPendingAfterMinutes is < 10 or > 1_440)
        {
            failures.Add("Alerts DisputeDeadlineWarnHours must be 1 to 168 and RefundPendingAfterMinutes 10 to 1440.");
        }

        if (options.DepositUnconfirmedAfterMinutes is < 10 or > 1_440)
        {
            failures.Add("Alerts DepositUnconfirmedAfterMinutes must be 10 to 1440.");
        }

        if (options.RupeePayoutUnconfirmedAfterMinutes is < 10 or > 1_440)
        {
            failures.Add("Alerts RupeePayoutUnconfirmedAfterMinutes must be 10 to 1440.");
        }

        if (options.MerchantOwesAfterDays is < 1 or > 365)
        {
            failures.Add("Alerts MerchantOwesAfterDays must be 1 to 365.");
        }

        if (options.ConsoleUrl is { } console && (!console.IsAbsoluteUri || console.Scheme is not ("https" or "http")))
        {
            failures.Add("Alerts ConsoleUrl must be an absolute web address, such as https://pay.example.com/review.");
        }

        if (!options.IsOn)
        {
            return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
        }

        // Messages name the setting, never the password.
        if (options.Recipients.Any(address => !MailAddress.TryCreate(address, out _)))
        {
            failures.Add("Alerts To must be email addresses separated by commas.");
        }

        if (!MailAddress.TryCreate(options.From, out _))
        {
            failures.Add("Alerts From must be the email address alerts are sent from.");
        }

        var smtp = options.Smtp;
        if (string.IsNullOrWhiteSpace(smtp.Host) || smtp.Port is < 1 or > 65535)
        {
            failures.Add("Alerts Smtp:Host and Smtp:Port must name the mail server alerts are sent through.");
        }

        if (!SecurityModes.Contains(smtp.Security, StringComparer.Ordinal))
        {
            failures.Add("Alerts Smtp:Security must be StartTls, SslOnConnect or None.");
        }
        else if (smtp.Security == "None" && smtp.Host is not ("localhost" or "127.0.0.1" or "::1"))
        {
            failures.Add("Alerts Smtp:Security None sends the email and password unencrypted; use it only for a mail server on this machine.");
        }

        if (string.IsNullOrEmpty(smtp.Username) != string.IsNullOrEmpty(smtp.Password))
        {
            failures.Add("Alerts Smtp:Username and Smtp:Password go together: set both, or neither.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
