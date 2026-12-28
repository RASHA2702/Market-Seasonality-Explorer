using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Api.Checkout;

/// <summary>Where the customer's latest payment attempt stands, in the terms the page needs.</summary>
public enum CheckoutAttemptStep
{
    /// <summary>Nothing is waiting: the customer chooses how to pay.</summary>
    None,

    /// <summary>The bank wants a one-time password.</summary>
    EnterCode,

    /// <summary>A request was sent to the customer's UPI app.</summary>
    ApproveInUpiApp,

    /// <summary>The customer is at their own bank (netbanking), which asks them to approve the payment.</summary>
    ApproveAtBank,

    /// <summary>The customer sends the money from their own bank to the account made for this payment (bank transfer).</summary>
    SendTransfer,

    /// <summary>The bank has approved, or the money has arrived; the payment is being completed.</summary>
    Finishing,

    /// <summary>The last attempt did not succeed: the customer chooses again, and is told why.</summary>
    Ended,
}

/// <summary>The customer's latest attempt. <c>Label</c> is the brand and last four digits, the UPI address, or the name of the bank.</summary>
public sealed record CheckoutAttemptModel(
    CheckoutAttemptStep Step, Guid AttemptId, string Label, int TriesLeft, string? DeclineCode, string Status)
{
    public PaymentMethod? Method { get; init; }

    /// <summary>Where to send the money, while a bank transfer waits for it.</summary>
    public CheckoutTransfer? Transfer { get; init; }
}

/// <summary>
/// Where the money of a bank transfer goes, ready to show: <c>Amount</c> as the customer reads it, <c>AmountToCopy</c> as their
/// bank's form takes it, and <c>By</c> the time it must reach us.
/// </summary>
public sealed record CheckoutTransfer(
    string Beneficiary, string AccountNumber, string Ifsc, string BankName, string Amount, string AmountToCopy, string By, IReadOnlyList<string> Networks);

/// <summary>
/// What the page tells the customer about money that reached us and pays nothing. <c>Mark</c> changes when there is something new to
/// say, so the page that watches it reloads; a mark starting "held" means the money has not gone back yet.
/// </summary>
public sealed record CheckoutMoneyBack(string Message, string Mark);

/// <summary>What the checkout page shows. Every text here is HTML-encoded when rendered.</summary>
public sealed record CheckoutPageModel(
    string MerchantName,
    string Reference,
    string Amount,
    CustomerPaymentStatus Status,
    string Deadline,
    long SecondsRemaining,
    string Token,
    Uri? ReturnUrl,
    bool Sandbox,
    IReadOnlyList<PaymentMethod> Methods,
    IReadOnlyList<NetbankingBank> Banks,
    CheckoutAttemptModel? Attempt = null,
    string? Problem = null)
{
    /// <summary>Money that reached us for this order and pays nothing, if any did.</summary>
    public CheckoutMoneyBack? MoneyBack { get; init; }

    /// <summary>Whether the merchant takes payments now. When it does not, the customer can finish a payment already started, and start nothing new.</summary>
    public bool TakesPayments { get; init; } = true;
}

/// <summary>
/// Renders the hosted checkout page as one self-contained document: no third-party scripts, fonts or images, so the
/// payment link never leaks to another site and a strict content security policy holds. The page works without
/// JavaScript; the small script only counts down the deadline and refreshes when the payment status changes.
/// </summary>
public static partial class CheckoutPage
{
    /// <summary>What refuses a payment to a merchant that is stopped, or still being set up.</summary>
    private const string MerchantNotActive = "MERCHANT_NOT_ACTIVE";

    private const string CannotPayNow = "This payment cannot be made right now";

    // Escapes markup characters (< > & " ') but leaves other text as it is, so ₹ and names in Indian scripts stay readable.
    private static readonly HtmlEncoder Html = HtmlEncoder.Create(UnicodeRanges.All);

    public static IResult Render(HttpContext http, CheckoutPageModel model)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(model);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        ApplySecurityHeaders(http.Response, nonce);
        return Results.Content(Document($"Pay {model.MerchantName}", Body(model), nonce), "text/html; charset=utf-8");
    }

    /// <summary>The same page for an unknown and an altered link, so neither can be told apart.</summary>
    public static IResult NotFound(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        ApplySecurityHeaders(http.Response, nonce);
        var body = $"""
            <main data-status="NotFound">
              {StatusBox("neutral", ClockIcon, "Payment link not found", "Check the link, or ask the merchant for a new one.")}
            </main>
            """;
        return Results.Content(Document("Payment link not found", body, nonce), "text/html; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
    }

    /// <summary>Headers for every checkout response: nothing cached, framed, sniffed, indexed or sent on as a referrer.</summary>
    public static void ApplySecurityHeaders(HttpResponse response, string? nonce = null, string formAction = "'self'")
    {
        ArgumentNullException.ThrowIfNull(response);
        var headers = response.Headers;
        headers.ContentSecurityPolicy =
            "default-src 'none'; " +
            (nonce is null ? string.Empty : $"style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; ") +
            $"img-src 'self' data:; connect-src 'self'; form-action {formAction}; frame-ancestors 'none'; base-uri 'none'";
        headers.XFrameOptions = "DENY";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
    }

    private static string Body(CheckoutPageModel model)
    {
        var merchant = Html.Encode(model.MerchantName);
        var token = Html.Encode(model.Token);
        var sandboxBanner = model.Sandbox ? """<p class="sandbox" role="note">Sandbox: no real money moves.</p>""" : string.Empty;
        var content = model.Status switch
        {
            CustomerPaymentStatus.AwaitingPayment => PaymentSection(model, token),
            CustomerPaymentStatus.PaymentReceived => StatusBox("ok", CheckIcon, "Payment received", $"Thank you. {merchant} has been told about your payment."),
            CustomerPaymentStatus.Expired => StatusBox(
                "neutral", ClockIcon, "This payment link has expired", $"If you already paid, your money will be returned. Ask {merchant} for a new payment link."),
            CustomerPaymentStatus.RefundStarted => StatusBox("neutral", ClockIcon, "Refund started", "Your payment is being returned to the account you paid from."),
            CustomerPaymentStatus.Refunded => StatusBox("ok", CheckIcon, "Payment refunded", "Your payment has been returned to the account you paid from."),
            _ => throw new ArgumentOutOfRangeException(nameof(model), model.Status, "Unknown customer status."),
        };
        var payable = model.Status == CustomerPaymentStatus.AwaitingPayment && CanGoOn(model);
        var returnLink = model.ReturnUrl is { } url
            ? $"""<a class="return" href="{Html.Encode(url.ToString())}">{(payable ? "Cancel and return to " : "Back to ")}{merchant}</a>"""
            : string.Empty;
        var live = payable || model.Status == CustomerPaymentStatus.RefundStarted
            ? """<p class="note" aria-live="polite">This page updates by itself.</p>"""
            : string.Empty;
        var moneyBack = model.MoneyBack is { } back ? $"""<p class="notice" role="status">{Html.Encode(back.Message)}</p>""" : string.Empty;
        return $"""
            <main data-status="{model.Status}" data-attempt="{Html.Encode(model.Attempt?.Status ?? string.Empty)}" data-money-back="{Html.Encode(model.MoneyBack?.Mark ?? string.Empty)}" data-status-url="{token}/status" data-seconds-left="{model.SecondsRemaining.ToString(CultureInfo.InvariantCulture)}">
              {sandboxBanner}
              <p class="eyebrow">Payment to</p>
              <h1>{merchant}</h1>
              <p class="amount">{Html.Encode(model.Amount)}</p>
              <p class="meta">Reference {Html.Encode(model.Reference)}</p>
              {moneyBack}
              {content}
              {returnLink}
              {live}
            </main>
            """;
    }

    /// <summary>Whether the customer can still do something: start to pay, or finish the payment under way.</summary>
    private static bool CanGoOn(CheckoutPageModel model) =>
        model.TakesPayments || model.Attempt is { Step: not (CheckoutAttemptStep.None or CheckoutAttemptStep.Ended) };

    private static string PaymentSection(CheckoutPageModel model, string token)
    {
        if (!CanGoOn(model))
        {
            // The box says what the refusal of a try would, so that is not said twice.
            var merchant = Html.Encode(model.MerchantName);
            return (model.Problem == MerchantNotActive ? string.Empty : Notice(model))
                + StatusBox("neutral", ClockIcon, CannotPayNow, $"{merchant} cannot take payments at the moment. Please contact {merchant}.");
        }

        var attempt = model.Attempt;
        var deadline = $"""<p class="deadline">Pay within <strong id="countdown">{Countdown(model.SecondsRemaining)}</strong>, by {Html.Encode(model.Deadline)}</p>""";
        var ways = WaysToPay(model, token);
        var body = attempt?.Step switch
        {
            CheckoutAttemptStep.EnterCode => CodeForm(model, token, attempt) + AnotherWay(ways),
            CheckoutAttemptStep.ApproveInUpiApp => UpiRequest(model, token, attempt) + AnotherWay(ways),
            CheckoutAttemptStep.ApproveAtBank => BankApproval(model, token, attempt) + AnotherWay(ways),
            // Choosing bank transfer again would make a new account and turn away money sent to this one, so it is not offered here.
            CheckoutAttemptStep.SendTransfer when attempt.Transfer is { } transfer => TransferDetails(model, token, attempt, transfer)
                + AnotherWay(WaysToPay(model, token, offerTransfer: false), "If you have already sent the money, do not pay again: this page updates by itself when it arrives."),
            CheckoutAttemptStep.Finishing => StatusBox(
                "neutral",
                ClockIcon,
                "Finishing your payment",
                attempt is { Method: PaymentMethod.BankTransfer, Status: "Arrived" or "Authorized" }
                    ? "Your money has reached us. This takes a moment."
                    : "Your bank has approved it. This takes a moment."),
            _ => ways,
        };
        return deadline + Notice(model) + body + SandboxHelp(model, token);
    }

    /// <summary>Why the last try did not work, in the words of <see cref="CustomerMessages"/>. Nothing typed is ever shown back.</summary>
    private static string Notice(CheckoutPageModel model)
    {
        var text = model.Problem is { } problem
            ? CustomerMessages.ForRefusal(problem)
            : model.Attempt is { Step: CheckoutAttemptStep.Ended } ended
                ? ended.Method == PaymentMethod.BankTransfer ? CustomerMessages.ForTransferDecline(ended.DeclineCode) : CustomerMessages.ForDecline(ended.DeclineCode)
                : null;
        return text is null ? string.Empty : $"""<p class="notice" role="alert">{Html.Encode(text)}</p>""";
    }

    /// <summary>A form for each way to pay; nothing when the merchant takes no new payment.</summary>
    private static string WaysToPay(CheckoutPageModel model, string token, bool offerTransfer = true)
    {
        if (!model.TakesPayments)
        {
            return string.Empty;
        }

        var upi = model.Methods.Contains(PaymentMethod.Upi) ? UpiForm(model, token) : string.Empty;
        var card = model.Methods.Contains(PaymentMethod.Card) ? CardForm(model, token) : string.Empty;
        var netbanking = model.Methods.Contains(PaymentMethod.Netbanking) && model.Banks.Count > 0 ? NetbankingForm(model, token) : string.Empty;
        var transfer = offerTransfer && model.Methods.Contains(PaymentMethod.BankTransfer) ? TransferForm(model, token) : string.Empty;
        return upi + card + netbanking + transfer;
    }

    private static string AnotherWay(string ways, string? warning = null)
    {
        if (ways.Length == 0)
        {
            return string.Empty;
        }

        var note = warning is null ? string.Empty : $"""<p class="note">{Html.Encode(warning)}</p>""";
        return $"""<details class="other"><summary>Pay another way</summary>{note}{ways}</details>""";
    }

    // Nothing to type: the account to send the money to is made for this payment when the customer asks for it.
    private static string TransferForm(CheckoutPageModel model, string token) => $"""
        <section class="option">
          <h2>Pay by bank transfer</h2>
          <form method="post" action="{token}/pay">
            <input type="hidden" name="method" value="bank_transfer">
            <p class="note">Send {Html.Encode(model.Amount)} from your bank's app or net banking to an account made for this payment.</p>
            <button type="submit">Get account details</button>
          </form>
        </section>
        """;

    private static string TransferDetails(CheckoutPageModel model, string token, CheckoutAttemptModel attempt, CheckoutTransfer to)
    {
        var amount = Html.Encode(to.Amount);
        var networks = to.Networks.Count < 2
            ? string.Concat(to.Networks)
            : $"{string.Join(", ", to.Networks.SkipLast(1))} or {to.Networks[^1]}";
        var batches = to.Networks.Contains("NEFT") ? " NEFT is paid in half-hourly batches, so it can arrive too late." : string.Empty;
        var standIn = model.Sandbox
            ? $"""
              <form method="post" action="{token}/sandbox-transfer" class="buttons">
                <input type="hidden" name="attempt" value="{attempt.AttemptId}">
                <button type="submit" name="send" value="exact">Send {amount} (sandbox)</button>
                <button type="submit" name="send" value="wrong" class="secondary">Send a wrong amount (sandbox)</button>
              </form>
              <p class="note">There is no real bank in the sandbox, so these buttons stand in for your bank's app. Never send real money to this account.</p>
              """
            : string.Empty;
        return $"""
            <section class="option">
              <h2>Send {amount} by bank transfer</h2>
              <dl class="details">
                <dt>Beneficiary name</dt><dd>{Html.Encode(to.Beneficiary)}</dd>
                <dt>Account number</dt><dd><code>{Html.Encode(to.AccountNumber)}</code>{CopyButton(to.AccountNumber, "account number")}</dd>
                <dt>IFSC</dt><dd><code>{Html.Encode(to.Ifsc)}</code>{CopyButton(to.Ifsc, "IFSC")}</dd>
                <dt>Bank</dt><dd>{Html.Encode(to.BankName)}</dd>
                <dt>Amount</dt><dd>{amount}{CopyButton(to.AmountToCopy, "amount")}</dd>
              </dl>
              <ul class="warnings">
                <li>This account is for this payment only.</li>
                <li>Send exactly {amount}. A different amount is sent back to you.</li>
                <li>It must reach us by {Html.Encode(to.By)}. Money that arrives later is sent back to you.</li>
                <li>Send it by {Html.Encode(networks)}.{batches}</li>
              </ul>
              <p class="note">This page updates by itself once your money arrives.</p>
            </section>
            {standIn}
            """;
    }

    private static string CopyButton(string value, string what) =>
        $"""<button type="button" class="secondary copy" data-copy="{Html.Encode(value)}" aria-label="Copy {what}">Copy</button>""";

    // No field ever carries a value: what was typed is never put back into a page.
    private static string UpiForm(CheckoutPageModel model, string token) => $"""
        <section class="option">
          <h2>Pay with UPI</h2>
          <form method="post" action="{token}/pay">
            <input type="hidden" name="method" value="upi">
            <label class="field" for="upi-address">UPI address</label>
            <input id="upi-address" name="upi_address" type="text" inputmode="email" autocomplete="off" autocapitalize="off" spellcheck="false" placeholder="name@bank" maxlength="80" required>
            <button type="submit">Pay {Html.Encode(model.Amount)}</button>
          </form>
        </section>
        """;

    private static string CardForm(CheckoutPageModel model, string token) => $"""
        <section class="option">
          <h2>Pay with a card</h2>
          <form method="post" action="{token}/pay">
            <input type="hidden" name="method" value="card">
            <label class="field" for="card-number">Card number</label>
            <input id="card-number" name="card_number" type="text" inputmode="numeric" autocomplete="cc-number" autocapitalize="off" spellcheck="false" placeholder="1234 1234 1234 1234" maxlength="23" required>
            <div class="row">
              <div>
                <label class="field" for="card-expiry">Expiry</label>
                <input id="card-expiry" name="card_expiry" type="text" inputmode="numeric" autocomplete="cc-exp" placeholder="MM/YY" maxlength="7" required>
              </div>
              <div>
                <label class="field" for="card-code">Security code</label>
                <input id="card-code" name="card_code" type="password" inputmode="numeric" autocomplete="cc-csc" placeholder="123" maxlength="4" required>
              </div>
            </div>
            <label class="field" for="card-name">Name on card (optional)</label>
            <input id="card-name" name="card_name" type="text" autocomplete="cc-name" maxlength="60">
            <button type="submit">Pay {Html.Encode(model.Amount)}</button>
          </form>
        </section>
        """;

    // The customer picks a bank and signs in there: no bank login is ever typed into this page.
    private static string NetbankingForm(CheckoutPageModel model, string token)
    {
        var banks = string.Concat(model.Banks.Select(bank => $"""<option value="{Html.Encode(bank.Code)}">{Html.Encode(bank.Name)}</option>"""));
        return $"""
            <section class="option">
              <h2>Pay with netbanking</h2>
              <form method="post" action="{token}/pay">
                <input type="hidden" name="method" value="netbanking">
                <label class="field" for="bank">Your bank</label>
                <select id="bank" name="bank" required>
                  <option value="" selected disabled>Choose your bank</option>
                  {banks}
                </select>
                <p class="note">You approve the payment at your bank. We never see your bank login.</p>
                <button type="submit">Pay {Html.Encode(model.Amount)}</button>
              </form>
            </section>
            """;
    }

    private static string CodeForm(CheckoutPageModel model, string token, CheckoutAttemptModel attempt)
    {
        var tries = attempt.TriesLeft.ToString(CultureInfo.InvariantCulture);
        var text = $"Your bank sent a one-time password to confirm {attempt.Label}. You have {tries} {(attempt.TriesLeft == 1 ? "try" : "tries")} left.";
        var hint = model.Sandbox ? $"""<p class="note">In the sandbox the code is <code>{SandboxTestInstruments.Otp}</code>.</p>""" : string.Empty;
        return $"""
            {StatusBox("neutral", ClockIcon, "Enter the code from your bank", Html.Encode(text))}
            <form method="post" action="{token}/authenticate">
              <input type="hidden" name="attempt" value="{attempt.AttemptId}">
              <label class="field" for="otp">One-time password</label>
              <input id="otp" name="code" type="text" inputmode="numeric" autocomplete="one-time-code" autocapitalize="off" spellcheck="false" maxlength="10" required>
              <button type="submit">Confirm payment</button>
            </form>
            {hint}
            """;
    }

    private static string UpiRequest(CheckoutPageModel model, string token, CheckoutAttemptModel attempt)
    {
        var text = $"We sent a request for {model.Amount} to {attempt.Label}. Open your UPI app and approve it. This page updates by itself.";
        var standIn = model.Sandbox
            ? $"""
              <form method="post" action="{token}/authenticate" class="buttons">
                <input type="hidden" name="attempt" value="{attempt.AttemptId}">
                <button type="submit" name="approve" value="yes">Approve (sandbox)</button>
                <button type="submit" name="approve" value="no" class="secondary">Decline (sandbox)</button>
              </form>
              <p class="note">There is no phone in the sandbox, so these buttons stand in for your UPI app.</p>
              """
            : string.Empty;
        return $"""
            {StatusBox("neutral", ClockIcon, "Approve the request in your UPI app", Html.Encode(text))}
            {standIn}
            """;
    }

    private static string BankApproval(CheckoutPageModel model, string token, CheckoutAttemptModel attempt)
    {
        var text = $"Approve the payment of {model.Amount} at {attempt.Label}. This page updates by itself once you have.";
        var standIn = model.Sandbox
            ? $"""
              <form method="post" action="{token}/authenticate" class="buttons">
                <input type="hidden" name="attempt" value="{attempt.AttemptId}">
                <button type="submit" name="approve" value="yes">Approve at the bank (sandbox)</button>
                <button type="submit" name="approve" value="no" class="secondary">Decline at the bank (sandbox)</button>
              </form>
              <p class="note">There is no real bank in the sandbox, so these buttons stand in for your bank's own page. There is nothing to type: never enter real bank details here.</p>
              """
            : string.Empty;
        return $"""
            {StatusBox("neutral", ClockIcon, "Approve the payment at your bank", Html.Encode(text))}
            {standIn}
            """;
    }

    /// <summary>The sandbox's published test instruments, and a shortcut for those who just want to see a payment succeed.</summary>
    private static string SandboxHelp(CheckoutPageModel model, string token)
    {
        if (!model.Sandbox)
        {
            return string.Empty;
        }

        var cards = string.Concat(SandboxTestInstruments.Cards.Select(card =>
            $"<tr><td><code>{Html.Encode(card.Display)}</code><small>{Html.Encode(card.Brand)}</small></td><td>{Html.Encode(card.Meaning)}</td></tr>"));
        var addresses = string.Concat(SandboxTestInstruments.UpiAddresses.Select(address =>
            $"<tr><td><code>{Html.Encode(address.Address)}</code></td><td>{Html.Encode(address.Meaning)}</td></tr>"));
        var banks = model.Methods.Contains(PaymentMethod.Netbanking)
            ? string.Concat(SandboxTestInstruments.Banks.Select(bank =>
                $"<tr><td><code class=\"wrap\">{Html.Encode(bank.Name)}</code></td><td>{Html.Encode(bank.Meaning)}</td></tr>"))
            : string.Empty;
        var shortcut = model.TakesPayments
            ? $"""<form method="post" action="{token}/sandbox-pay"><button type="submit" class="secondary">Skip the form: pay with the test UPI address</button></form>"""
            : string.Empty;
        return $"""
            <details class="sandbox-help">
              <summary>Sandbox: test cards, UPI addresses and banks</summary>
              <p class="note">Use any expiry date in the future, any 3-digit security code (4 digits for American Express) and the one-time password <code>{SandboxTestInstruments.Otp}</code>. Real cards are refused, and nothing you type is kept.</p>
              <div class="scroll"><table><thead><tr><th>Card, address or bank</th><th>What happens</th></tr></thead><tbody>{cards}{addresses}{banks}</tbody></table></div>
              {shortcut}
            </details>
            """;
    }

    private static string StatusBox(string tone, string icon, string title, string text) => $"""
        <section class="status {tone}" role="status"><span aria-hidden="true">{icon}</span><div><h2>{title}</h2><p>{text}</p></div></section>
        """;

    private static string Countdown(long seconds) =>
        $"{(seconds / 60).ToString(CultureInfo.InvariantCulture)}:{(seconds % 60).ToString("00", CultureInfo.InvariantCulture)}";

    private const string CheckIcon =
        """<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="m8 12 3 3 5-6"/></svg>""";

    private const string ClockIcon =
        """<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M12 7v5l3 2"/></svg>""";

    private static string Document(string title, string body, string nonce) => $$"""
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow">
        <title>{{Html.Encode(title)}}</title>
        <style nonce="{{nonce}}">
        :root { color-scheme: light dark; --bg: #f3f4f6; --card: #ffffff; --text: #14161b; --muted: #596070; --line: #dfe2e8; --accent: #1d4ed8; --on-accent: #ffffff; --ok: #0f7a45; --warn: #8a4b00; }
        @media (prefers-color-scheme: dark) { :root { --bg: #0e1014; --card: #171a20; --text: #eef0f4; --muted: #a3a9b5; --line: #2b303a; --accent: #6d94ff; --on-accent: #0a0c10; --ok: #45c98b; --warn: #f2b25c; } }
        * { box-sizing: border-box; }
        body { margin: 0; min-height: 100vh; display: flex; justify-content: center; align-items: flex-start; padding: 24px 16px; background: var(--bg); color: var(--text); font: 16px/1.5 system-ui, -apple-system, "Segoe UI", Roboto, "Noto Sans", sans-serif; overflow-wrap: anywhere; }
        main { width: 100%; max-width: 420px; background: var(--card); border: 1px solid var(--line); border-radius: 16px; padding: 24px; }
        .sandbox { margin: 0 0 20px; padding: 8px 12px; border-radius: 8px; background: color-mix(in srgb, var(--warn) 14%, transparent); color: var(--warn); font-size: 13px; font-weight: 600; }
        .eyebrow { margin: 0; color: var(--muted); font-size: 14px; }
        h1 { margin: 2px 0 12px; font-size: 22px; line-height: 1.3; }
        .amount { margin: 0; font-size: 36px; font-weight: 700; letter-spacing: -0.02em; font-variant-numeric: tabular-nums; }
        .meta { margin: 2px 0 20px; color: var(--muted); font-size: 14px; }
        .deadline { margin: 0 0 16px; font-size: 15px; }
        .deadline strong { font-variant-numeric: tabular-nums; }
        .option { margin: 0 0 16px; padding: 16px; border: 1px solid var(--line); border-radius: 12px; }
        .option h2 { margin: 0 0 12px; font-size: 16px; }
        label.field { display: block; margin: 0 0 4px; font-size: 14px; font-weight: 600; }
        input[type=text], input[type=password] { display: block; width: 100%; padding: 12px 14px; margin: 0 0 12px; border: 1px solid var(--line); border-radius: 10px; background: var(--card); color: var(--text); font: inherit; }
        .row { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
        .notice { margin: 0 0 16px; padding: 12px 14px; border-radius: 10px; background: color-mix(in srgb, var(--warn) 14%, transparent); color: var(--warn); font-size: 14px; font-weight: 600; }
        details.other { margin: 16px 0 0; }
        details > summary { cursor: pointer; font-weight: 600; }
        details.other > summary { margin-bottom: 12px; }
        details.sandbox-help { margin: 16px 0 0; font-size: 14px; }
        .scroll { overflow-x: auto; margin: 0 0 12px; }
        table { border-collapse: collapse; width: 100%; font-size: 13px; overflow-wrap: normal; }
        th, td { text-align: left; padding: 6px 8px; border-bottom: 1px solid var(--line); vertical-align: top; }
        td small { display: block; color: var(--muted); }
        code { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 13px; white-space: nowrap; }
        code.wrap { white-space: normal; }
        .buttons { display: flex; flex-wrap: wrap; gap: 8px; margin: 12px 0 0; }
        .after-status { margin: 12px 0 0; }
        button.secondary { background: transparent; color: var(--text); border: 1px solid var(--line); }
        button { width: 100%; padding: 14px 16px; border: 0; border-radius: 12px; background: var(--accent); color: var(--on-accent); font: inherit; font-weight: 700; cursor: pointer; overflow-wrap: normal; }
        .buttons button { flex: 1 1 140px; width: auto; }
        button:disabled { opacity: 0.6; cursor: progress; }
        :focus-visible { outline: 3px solid var(--accent); outline-offset: 2px; }
        .note { margin: 12px 0 0; color: var(--muted); font-size: 13px; }
        .option .note + button { margin-top: 12px; }
        select { display: block; width: 100%; padding: 12px 14px; margin: 0 0 12px; border: 1px solid var(--line); border-radius: 10px; background: var(--card); color: var(--text); font: inherit; }
        .how { margin: 0 0 4px; font-size: 14px; color: var(--muted); }
        .send { margin: 0 0 8px; font-size: 22px; font-weight: 700; font-variant-numeric: tabular-nums; }
        .address { display: block; margin: 0 0 8px; padding: 12px 14px; border: 1px solid var(--line); border-radius: 10px; background: color-mix(in srgb, var(--muted) 8%, transparent); font-size: 14px; white-space: normal; word-break: break-all; user-select: all; }
        button.copy { width: auto; margin: 0 0 12px; padding: 8px 12px; font-size: 14px; font-weight: 600; }
        .warnings { margin: 4px 0 0; padding: 0 0 0 20px; color: var(--muted); font-size: 14px; }
        .warnings li { margin: 0 0 6px; }
        dl.details { margin: 0 0 8px; }
        dl.details dt { color: var(--muted); font-size: 13px; }
        dl.details dd { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 8px; margin: 0 0 10px; font-weight: 600; }
        dl.details button.copy { margin: 0; padding: 4px 10px; }
        .status { display: flex; gap: 12px; align-items: flex-start; padding: 16px; border-radius: 12px; }
        .status.ok { background: color-mix(in srgb, var(--ok) 12%, transparent); color: var(--ok); }
        .status.neutral { background: color-mix(in srgb, var(--muted) 14%, transparent); color: var(--muted); }
        .status h2 { margin: 0; font-size: 17px; color: var(--text); }
        .status p { margin: 2px 0 0; color: var(--muted); font-size: 14px; }
        a.return { display: block; margin-top: 16px; padding: 12px; border: 1px solid var(--line); border-radius: 12px; color: var(--text); text-align: center; text-decoration: none; font-weight: 600; }
        </style>
        </head>
        <body>
        {{body}}
        <script nonce="{{nonce}}">
        (() => {
          const main = document.querySelector('main');
          const status = main.dataset.status;
          const attempt = main.dataset.attempt || '';
          const moneyBack = main.dataset.moneyBack || '';
          let left = Number(main.dataset.secondsLeft || 0);
          const countdown = document.getElementById('countdown');
          if (countdown) {
            const show = () => { countdown.textContent = Math.floor(left / 60) + ':' + String(left % 60).padStart(2, '0'); };
            const timer = setInterval(() => { left = Math.max(0, left - 1); show(); if (left === 0) { clearInterval(timer); location.reload(); } }, 1000);
          }
          if (status === 'AwaitingPayment' || status === 'Confirming' || status === 'RefundStarted' || moneyBack.startsWith('held')) {
            setInterval(async () => {
              try {
                const response = await fetch(main.dataset.statusUrl, { cache: 'no-store', headers: { Accept: 'application/json' } });
                if (response.ok) {
                  const now = await response.json();
                  if (now.status !== status || (now.attempt || '') !== attempt || (now.moneyBack || '') !== moneyBack) { location.reload(); }
                }
              } catch { /* try again on the next tick */ }
            }, 5000);
          }
          // A button that copies what it carries (an address, an amount). Without script, the text can still be selected.
          document.querySelectorAll('button[data-copy]').forEach((button) => {
            button.addEventListener('click', async () => {
              const label = button.textContent;
              try { await navigator.clipboard.writeText(button.dataset.copy); button.textContent = 'Copied'; }
              catch { button.textContent = 'Select and copy'; }
              setTimeout(() => { button.textContent = label; }, 2000);
            });
          });
          // The button is turned off after the browser has read the form, so a button's own name and value are still sent.
          document.querySelectorAll('form').forEach((form) => {
            form.addEventListener('submit', () => {
              const button = form.querySelector('button[type=submit]');
              if (button) { setTimeout(() => { button.disabled = true; button.textContent = 'Processing…'; }, 0); }
            });
          });
        })();
        </script>
        </body>
        </html>
        """;
}
