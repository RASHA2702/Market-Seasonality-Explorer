using System.Globalization;
using System.Security.Cryptography;
using FiatCryptoGateway.Application.CryptoPayments;

namespace FiatCryptoGateway.Api.Checkout;

/// <summary>
/// What the page for a payment made in crypto shows. Every text here is HTML-encoded when rendered. <c>Price</c> is what the
/// merchant asked for (in rupees, say); <c>Amount</c> is the exact amount of <c>Asset</c> the customer is asked to send.
/// </summary>
public sealed record CryptoCheckoutPageModel(
    string MerchantName,
    string Reference,
    string Price,
    CryptoCustomerStatus Status,
    string Asset,
    string Network,
    string Amount,
    string Address,
    string Deadline,
    long SecondsRemaining,
    string Token,
    Uri? ReturnUrl,
    bool Sandbox,
    int Confirmations,
    int RequiredConfirmations,
    CryptoRefundReason RefundReason = CryptoRefundReason.None,
    string? Returned = null,
    string? FeeKept = null)
{
    /// <summary>Whether the merchant takes payments now. When it does not, the customer is not shown where to send crypto.</summary>
    public bool TakesPayments { get; init; } = true;
}

/// <summary>
/// The page for a payment made in crypto. It is built like the card and UPI page (<see cref="Render"/>): one document, nothing
/// loaded from another site, the same strict headers, and it works without script. The script only counts down the deadline,
/// refreshes when the payment moves on, and copies the address or amount when a button is pressed.
/// </summary>
public static partial class CheckoutPage
{
    public static IResult RenderCrypto(HttpContext http, CryptoCheckoutPageModel model)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(model);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        ApplySecurityHeaders(http.Response, nonce);
        return Results.Content(Document($"Pay {model.MerchantName}", CryptoBody(model), nonce), "text/html; charset=utf-8");
    }

    private static string CryptoBody(CryptoCheckoutPageModel model)
    {
        var merchant = Html.Encode(model.MerchantName);
        var token = Html.Encode(model.Token);
        var sandboxBanner = model.Sandbox ? """<p class="sandbox" role="note">Sandbox: no real money moves.</p>""" : string.Empty;
        var payable = model.Status == CryptoCustomerStatus.AwaitingPayment && model.TakesPayments;
        var content = model.Status switch
        {
            CryptoCustomerStatus.AwaitingPayment when !model.TakesPayments => StatusBox(
                "neutral",
                ClockIcon,
                CannotPayNow,
                $"{merchant} cannot take payments at the moment, so do not send crypto for this one. If you already sent it, this page shows when it arrives. Please contact {merchant}."),
            CryptoCustomerStatus.AwaitingPayment => SendSection(model, token),
            CryptoCustomerStatus.Confirming => Confirming(model, token),
            CryptoCustomerStatus.PaymentReceived => StatusBox("ok", CheckIcon, "Payment received", $"Thank you. {merchant} has been told about your payment."),
            CryptoCustomerStatus.Expired => StatusBox(
                "neutral",
                ClockIcon,
                "This payment has expired",
                $"Do not send crypto to this address any more. If you already did, the payment is completed if the network saw it in time, or your crypto is returned to the wallet it came from, less the network fee. Ask {merchant} for a new payment link."),
            CryptoCustomerStatus.RefundStarted => StatusBox("neutral", ClockIcon, "Refund started", Html.Encode(RefundStartedText(model))),
            CryptoCustomerStatus.Refunded => StatusBox("ok", CheckIcon, "Payment refunded", Html.Encode(RefundedText(model))),
            _ => throw new ArgumentOutOfRangeException(nameof(model), model.Status, "Unknown customer status."),
        };
        var returnLink = model.ReturnUrl is { } url
            ? $"""<a class="return" href="{Html.Encode(url.ToString())}">{(payable ? "Cancel and return to " : "Back to ")}{merchant}</a>"""
            : string.Empty;
        var live = model.Status is CryptoCustomerStatus.AwaitingPayment or CryptoCustomerStatus.Confirming or CryptoCustomerStatus.RefundStarted
            ? """<p class="note" aria-live="polite">This page updates by itself.</p>"""
            : string.Empty;
        var progress = model.Status == CryptoCustomerStatus.Confirming ? Progress(model.Confirmations, model.RequiredConfirmations) : string.Empty;
        return $"""
            <main data-status="{model.Status}" data-attempt="{progress}" data-status-url="{token}/status" data-seconds-left="{model.SecondsRemaining.ToString(CultureInfo.InvariantCulture)}">
              {sandboxBanner}
              <p class="eyebrow">Payment to</p>
              <h1>{merchant}</h1>
              <p class="amount">{Html.Encode(model.Price)}</p>
              <p class="meta">Reference {Html.Encode(model.Reference)}</p>
              {content}
              {returnLink}
              {live}
            </main>
            """;
    }

    /// <summary>How far the customer's transfer has got, as the status page reports it, so the page reloads as it grows.</summary>
    internal static string Progress(int confirmations, int required) =>
        $"{confirmations.ToString(CultureInfo.InvariantCulture)}/{required.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>What to send, and where. The amount and the address can each be copied with a button.</summary>
    private static string SendSection(CryptoCheckoutPageModel model, string token)
    {
        var asset = Html.Encode(model.Asset);
        var network = Html.Encode(model.Network);
        var amount = Html.Encode(model.Amount);
        var address = Html.Encode(model.Address);
        var deadline = $"""<p class="deadline">Pay within <strong id="countdown">{Countdown(model.SecondsRemaining)}</strong>, by {Html.Encode(model.Deadline)}</p>""";
        return $"""
            {deadline}
            <section class="option">
              <h2>Pay with {asset} on {network}</h2>
              <p class="how">Send exactly this amount:</p>
              <p class="send">{amount} {asset}</p>
              <button type="button" class="secondary copy" data-copy="{amount}">Copy amount</button>
              <p class="how">to this address on {network}:</p>
              <code class="address">{address}</code>
              <button type="button" class="secondary copy" data-copy="{address}">Copy address</button>
              <ul class="warnings">
                <li>Send only {asset} on {network}. Anything else sent to this address may be lost.</li>
                <li>Send the exact amount in one transfer. A different amount, or a transfer that reaches the network after the time is up, cannot complete this payment: it is returned to the wallet it came from, less the network fee.</li>
              </ul>
            </section>
            {SandboxTransfer(model, token)}
            """;
    }

    private static string Confirming(CryptoCheckoutPageModel model, string token)
    {
        var required = model.RequiredConfirmations.ToString(CultureInfo.InvariantCulture);
        var text = $"We can see your transfer. It needs {required} confirmations from the network before it counts: {model.Confirmations.ToString(CultureInfo.InvariantCulture)} of {required} so far.";
        var standIn = model.Sandbox
            ? $"""
              <form method="post" action="{token}/sandbox-confirm" class="after-status"><button type="submit" class="secondary">Add confirmations (sandbox)</button></form>
              <p class="note">There is no real network in the sandbox, so this button stands in for the blocks that would confirm your transfer.</p>
              """
            : string.Empty;
        return StatusBox("neutral", ClockIcon, "Waiting for the network", Html.Encode(text)) + standIn;
    }

    /// <summary>Sandbox only: a test customer who pays from a made-up wallet on the simulated network, in a way of the tester's choosing.</summary>
    private static string SandboxTransfer(CryptoCheckoutPageModel model, string token) => !model.Sandbox
        ? string.Empty
        : $"""
            <details class="sandbox-help" open>
              <summary>Sandbox: pay from a test wallet</summary>
              <p class="note">There is no real wallet in the sandbox. This sends from a made-up test wallet on a simulated network, and nothing real moves.</p>
              <form method="post" action="{token}/sandbox-pay">
                <label class="field" for="scenario">What the test customer does</label>
                <select id="scenario" name="scenario">
                  <option value="exact">Exact amount, confirmed at once</option>
                  <option value="unconfirmed">Exact amount, still unconfirmed</option>
                  <option value="short">Too little, so refunded</option>
                </select>
                <button type="submit">Send from the test wallet</button>
              </form>
            </details>
            """;

    /// <summary>Why the crypto is going back, when the customer's own transfer is the reason. Nothing else is ever given as a reason.</summary>
    private static string RefundReasonText(CryptoRefundReason reason) => reason switch
    {
        CryptoRefundReason.WrongAmount => "You sent a different amount from the one this payment asked for, so it could not be completed.",
        CryptoRefundReason.TooLate => "Your transfer reached the network after the time to pay ran out, so it could not be completed.",
        _ => string.Empty,
    };

    private static string RefundStartedText(CryptoCheckoutPageModel model) => model.RefundReason == CryptoRefundReason.None
        ? "Your payment is being returned to the wallet it came from."
        : $"{RefundReasonText(model.RefundReason)} Your crypto is being returned to the wallet it came from, less the network fee.";

    private static string RefundedText(CryptoCheckoutPageModel model)
    {
        var sent = model.Returned is { } returned ? $"We sent back {returned}." : "It has been sent back.";
        var kept = model.FeeKept is { } fee ? $" The network fee of {fee} was kept." : string.Empty;
        return $"{RefundReasonText(model.RefundReason)} Your crypto has been returned to the wallet it came from. {sent}{kept}".TrimStart();
    }
}
