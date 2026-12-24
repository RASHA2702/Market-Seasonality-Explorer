using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Checkout;

/// <summary>
/// The page a customer opens to pay in crypto. Like the card and UPI page, the signed link is the only credential: no merchant
/// key, no login and no cookie. The page only reads; the one thing that moves a payment on is the customer's transfer, which
/// the network (here, the simulated one) reports to the gateway. The sandbox forms stand in for the customer's wallet.
/// </summary>
public static class CryptoCheckoutEndpoints
{
    public static IEndpointRouteBuilder MapCryptoCheckout(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/pay/{token}", ShowPage);
        app.MapGet("/pay/{token}/status", GetStatus);
        app.MapPost("/pay/{token}/sandbox-pay", PayInSandbox);
        app.MapPost("/pay/{token}/sandbox-confirm", ConfirmInSandbox);
        return app;
    }

    private static async Task<IResult> ShowPage(
        string token,
        HttpContext http,
        CryptoCheckoutService checkout,
        ICustodyProvider custody,
        MerchantDirectory merchants,
        IOptions<CheckoutOptions> options,
        IOptions<GatewaySafetyOptions> safety,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var payment = await checkout.FindPaymentAsync(token, cancellationToken);
        if (payment is null)
        {
            return CheckoutPage.NotFound(http);
        }

        var now = time.GetUtcNow();
        var status = CryptoCustomerView.Status(payment, now);
        var merchant = await merchants.FindAsync(payment.ClientId, cancellationToken);
        var asset = payment.Quote.PayAmount.Asset;
        var refundReason = status is CryptoCustomerStatus.RefundStarted or CryptoCustomerStatus.Refunded
            ? CryptoCustomerView.RefundReason(payment)
            : CryptoRefundReason.None;
        var model = new CryptoCheckoutPageModel(
            merchant?.Name ?? payment.ClientId,
            payment.PaymentId.ToString("N")[..8].ToUpperInvariant(),
            CustomerFormat.Amount(payment.Quote.Price),
            status,
            asset.Id.Code,
            CustomerFormat.Network(asset.Id.Network),
            payment.Quote.PayAmount.ToFixedString(),
            payment.DepositAddress ?? string.Empty,
            CustomerFormat.TimeOfDay(payment.PayBy, options.Value.Zone),
            SecondsRemaining(payment, status, now),
            token,
            merchant?.CheckoutReturnUrl is { } returnUrl ? CheckoutEndpoints.WithParameter(returnUrl, "payment", payment.PaymentId) : null,
            safety.Value.Mode == GatewayMode.Sandbox,
            payment.Deposit?.Confirmations ?? 0,
            custody.RequiredConfirmations(asset),
            refundReason,
            payment.Refund is { } refund ? $"{refund.Amount.ToFixedString()} {asset.Id.Code}" : null,
            payment.Refund is { FeeKept.IsPositive: true } kept ? $"{kept.FeeKept.ToFixedString()} {kept.FeeKept.Asset.Id.Code}" : null)
        {
            TakesPayments = merchant is { Status: MerchantStatus.Active },
        };
        return CheckoutPage.RenderCrypto(http, model);
    }

    /// <summary>What the page polls: the customer-facing status, and while confirming, how many confirmations there are, so the page reloads as they grow.</summary>
    private static async Task<IResult> GetStatus(
        string token,
        HttpContext http,
        CryptoCheckoutService checkout,
        ICustodyProvider custody,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        CheckoutPage.ApplySecurityHeaders(http.Response);
        var payment = await checkout.FindPaymentAsync(token, cancellationToken);
        if (payment is null)
        {
            return Results.NotFound();
        }

        var now = time.GetUtcNow();
        var status = CryptoCustomerView.Status(payment, now);
        var progress = status == CryptoCustomerStatus.Confirming
            ? CheckoutPage.Progress(payment.Deposit?.Confirmations ?? 0, custody.RequiredConfirmations(payment.Quote.PayAmount.Asset))
            : null;
        return Results.Ok(new CheckoutStatusResponse(status.ToString(), SecondsRemaining(payment, status, now), progress));
    }

    /// <summary>
    /// Sandbox only: a test customer sends from a made-up wallet, as the page's form chooses: the exact amount confirmed at once
    /// (the default), the exact amount still waiting for the network, or too little. Then back to the page, which shows the result.
    /// </summary>
    private static async Task<IResult> PayInSandbox(
        string token,
        HttpContext http,
        CryptoCheckoutService checkout,
        CheckoutLinks links,
        CryptoPaymentService payments,
        SandboxChain chain,
        ICustodyProvider custody,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var payment = await checkout.FindPaymentAsync(token, cancellationToken);
        if (payment is null)
        {
            return CheckoutPage.NotFound(http);
        }

        if (CryptoCustomerView.Status(payment, time.GetUtcNow()) == CryptoCustomerStatus.AwaitingPayment)
        {
            var form = await CheckoutEndpoints.ReadFormAsync(http, cancellationToken);
            var scenario = form?["scenario"].ToString();
            var asset = payment.Quote.PayAmount.Asset;
            var address = payment.DepositAddress ?? throw new InvalidOperationException("A payment waiting for a transfer has a deposit address.");
            var sent = scenario == "short" ? Money.RoundDown(payment.Quote.PayAmount.Amount / 2m, asset) : payment.Quote.PayAmount;
            chain.Send(SandboxCryptoPaymentProvider.TestPayerAddress(asset.Id.Network ?? string.Empty), address, sent);
            if (scenario != "unconfirmed")
            {
                chain.Mine(custody.RequiredConfirmations(asset));
            }

            await payments.ProcessAsync(payment.PaymentId, cancellationToken);
        }

        return Back(http, links, payment.PaymentId);
    }

    /// <summary>Sandbox only: adds the blocks that confirm a transfer the page is waiting on, and moves the payment on.</summary>
    private static async Task<IResult> ConfirmInSandbox(
        string token,
        HttpContext http,
        CryptoCheckoutService checkout,
        CheckoutLinks links,
        CryptoPaymentService payments,
        SandboxChain chain,
        ICustodyProvider custody,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var payment = await checkout.FindPaymentAsync(token, cancellationToken);
        if (payment is null)
        {
            return CheckoutPage.NotFound(http);
        }

        if (CryptoCustomerView.Status(payment, time.GetUtcNow()) == CryptoCustomerStatus.Confirming)
        {
            chain.Mine(custody.RequiredConfirmations(payment.Quote.PayAmount.Asset));
            await payments.ProcessAsync(payment.PaymentId, cancellationToken);
        }

        return Back(http, links, payment.PaymentId);
    }

    private static IResult Back(HttpContext http, CheckoutLinks links, Guid paymentId)
    {
        CheckoutPage.ApplySecurityHeaders(http.Response);
        http.Response.Headers.Location = links.CryptoUrl(paymentId).ToString();
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    private static long SecondsRemaining(CryptoPaymentOrder payment, CryptoCustomerStatus status, DateTimeOffset now) =>
        status == CryptoCustomerStatus.AwaitingPayment ? Math.Max(0, (long)(payment.PayBy - now).TotalSeconds) : 0;
}
