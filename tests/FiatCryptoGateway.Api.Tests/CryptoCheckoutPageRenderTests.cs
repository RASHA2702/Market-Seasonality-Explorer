using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Application.CryptoPayments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What the page for a payment in crypto says in every state, rendered without a server.</summary>
public sealed class CryptoCheckoutPageRenderTests
{
    [Fact]
    public void AnUnpaidPayment_ShowsWhatToSendAndWhere_WithNoSandboxHelpOutsideTheSandbox()
    {
        var page = Render(Model());

        Assert.Contains("Pay with USDC on Ethereum", page, StringComparison.Ordinal);
        Assert.Contains("<p class=\"send\">118.000000 USDC</p>", page, StringComparison.Ordinal);
        Assert.Contains("<code class=\"address\">0xdepositaddress</code>", page, StringComparison.Ordinal);
        Assert.Contains("data-copy=\"118.000000\"", page, StringComparison.Ordinal);
        Assert.Contains("data-copy=\"0xdepositaddress\"", page, StringComparison.Ordinal);
        Assert.Contains("Pay within <strong id=\"countdown\">30:00</strong>, by 18:00 IST", page, StringComparison.Ordinal);
        Assert.Contains("Send only USDC on Ethereum", page, StringComparison.Ordinal);
        Assert.Contains("A different amount, or a transfer that reaches the network after the time is up", page, StringComparison.Ordinal);
        Assert.Contains("<p class=\"amount\">₹10,000.00</p>", page, StringComparison.Ordinal);
        Assert.Contains("Reference ABCD1234", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sandbox", page, StringComparison.Ordinal);
        Assert.DoesNotContain("sandbox-pay", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", page, StringComparison.Ordinal);
    }

    [Fact]
    public void InTheSandbox_ThePageOffersAWalletThatPaysInThreeWays()
    {
        var page = Render(Model(sandbox: true));

        Assert.Contains("Sandbox: no real money moves.", page, StringComparison.Ordinal);
        Assert.Contains("action=\"TOKEN/sandbox-pay\"", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"exact\">", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"unconfirmed\">", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"short\">", page, StringComparison.Ordinal);
    }

    [Fact]
    public void WhileConfirming_ThePageShowsHowFarTheTransferHasGot_AndNoAddress()
    {
        var page = Render(Model(CryptoCustomerStatus.Confirming, confirmations: 3));

        Assert.Contains("Waiting for the network", page, StringComparison.Ordinal);
        Assert.Contains("3 of 12 so far", page, StringComparison.Ordinal);
        Assert.Contains("needs 12 confirmations", page, StringComparison.Ordinal);
        Assert.Contains("data-attempt=\"3/12\"", page, StringComparison.Ordinal);
        Assert.Contains("data-status=\"Confirming\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("0xdepositaddress", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", page, StringComparison.Ordinal);
        Assert.DoesNotContain("sandbox-confirm", page, StringComparison.Ordinal);
    }

    [Fact]
    public void InTheSandbox_AConfirmingPageHasAButtonThatStandsInForTheNetwork()
    {
        var page = Render(Model(CryptoCustomerStatus.Confirming, sandbox: true));

        Assert.Contains("action=\"TOKEN/sandbox-confirm\"", page, StringComparison.Ordinal);
        Assert.Contains("Add confirmations (sandbox)", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CryptoCustomerStatus.PaymentReceived, "Payment received", "Acme Books has been told about your payment")]
    [InlineData(CryptoCustomerStatus.Expired, "This payment has expired", "Do not send crypto to this address any more")]
    [InlineData(CryptoCustomerStatus.RefundStarted, "Refund started", "being returned to the wallet it came from")]
    [InlineData(CryptoCustomerStatus.Refunded, "Payment refunded", "has been returned to the wallet it came from")]
    public void EachEndingState_SaysWhatHappened_AndOffersNothingToSend(CryptoCustomerStatus status, string title, string text)
    {
        var page = Render(Model(status, sandbox: true));

        Assert.Contains(title, page, StringComparison.Ordinal);
        Assert.Contains(text, page, StringComparison.Ordinal);
        Assert.DoesNotContain("0xdepositaddress", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"countdown\"", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CryptoCustomerStatus.AwaitingPayment, true)]
    [InlineData(CryptoCustomerStatus.Confirming, true)]
    [InlineData(CryptoCustomerStatus.RefundStarted, true)]
    [InlineData(CryptoCustomerStatus.PaymentReceived, false)]
    [InlineData(CryptoCustomerStatus.Expired, false)]
    [InlineData(CryptoCustomerStatus.Refunded, false)]
    public void OnlyAPageThatWillChange_SaysItUpdatesByItself(CryptoCustomerStatus status, bool updates)
    {
        Assert.Equal(updates, Render(Model(status)).Contains("This page updates by itself.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CryptoCustomerStatus.AwaitingPayment, "")]
    [InlineData(CryptoCustomerStatus.RefundStarted, "")]
    [InlineData(CryptoCustomerStatus.Confirming, "5/12")]
    public void TheProgressMark_IsSetOnlyWhileConfirming(CryptoCustomerStatus status, string mark)
    {
        Assert.Contains($"data-attempt=\"{mark}\"", Render(Model(status, confirmations: 5)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CryptoRefundReason.None, "Your payment is being returned to the wallet it came from.")]
    [InlineData(
        CryptoRefundReason.WrongAmount,
        "You sent a different amount from the one this payment asked for, so it could not be completed. Your crypto is being returned to the wallet it came from, less the network fee.")]
    [InlineData(
        CryptoRefundReason.TooLate,
        "Your transfer reached the network after the time to pay ran out, so it could not be completed. Your crypto is being returned to the wallet it came from, less the network fee.")]
    public void ARefundThatStarted_GivesTheReason_OnlyWhenTheCustomersOwnTransferIsTheReason(CryptoRefundReason reason, string text)
    {
        Assert.Contains(text, Render(Model(CryptoCustomerStatus.RefundStarted, reason: reason)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CryptoRefundReason.None, "57.500000 USDC", "1.500000 USDC", "Your crypto has been returned to the wallet it came from. We sent back 57.500000 USDC. The network fee of 1.500000 USDC was kept.")]
    [InlineData(CryptoRefundReason.None, "57.500000 USDC", null, "Your crypto has been returned to the wallet it came from. We sent back 57.500000 USDC.</p>")]
    [InlineData(CryptoRefundReason.None, null, null, "Your crypto has been returned to the wallet it came from. It has been sent back.</p>")]
    [InlineData(
        CryptoRefundReason.WrongAmount,
        "57.500000 USDC",
        "1.500000 USDC",
        "You sent a different amount from the one this payment asked for, so it could not be completed. Your crypto has been returned")]
    [InlineData(
        CryptoRefundReason.TooLate,
        "57.500000 USDC",
        "1.500000 USDC",
        "Your transfer reached the network after the time to pay ran out, so it could not be completed. Your crypto has been returned")]
    public void ARefundThatWasSent_SaysWhatCameBack_AndWhatWasKept(CryptoRefundReason reason, string? returned, string? feeKept, string text)
    {
        var page = Render(Model(CryptoCustomerStatus.Refunded, reason: reason, returned: returned, feeKept: feeKept));

        Assert.Contains(text, page, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefundWithoutAReason_NeverSuggestsOne()
    {
        var page = Render(Model(CryptoCustomerStatus.Refunded, returned: "57.500000 USDC", feeKept: "1.500000 USDC"));

        Assert.DoesNotContain("different amount", page, StringComparison.Ordinal);
        Assert.DoesNotContain("after the time to pay", page, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be completed", page, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReturnLink_OffersToCancelWhileThereIsStillSomethingToPay_AndToGoBackAfterwards()
    {
        var returnUrl = new Uri("https://merchant.example/return?payment=abc&from=pay");

        var awaiting = Render(Model(returnUrl: returnUrl));
        var paid = Render(Model(CryptoCustomerStatus.PaymentReceived, returnUrl: returnUrl));
        var closed = Render(Model(returnUrl: returnUrl) with { TakesPayments = false }); // its merchant takes no payments now
        var none = Render(Model());

        Assert.Contains("href=\"https://merchant.example/return?payment=abc&amp;from=pay\">Cancel and return to Acme Books</a>", awaiting, StringComparison.Ordinal);
        Assert.Contains("href=\"https://merchant.example/return?payment=abc&amp;from=pay\">Back to Acme Books</a>", paid, StringComparison.Ordinal);
        Assert.Contains(">Back to Acme Books</a>", closed, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"return\"", none, StringComparison.Ordinal);
    }

    [Fact]
    public void EverythingFromTheModel_IsShownAsTextNeverAsMarkup()
    {
        const string Attack = "<img src=x onerror=alert(1)>";
        var model = new CryptoCheckoutPageModel(
            Attack, Attack, Attack, CryptoCustomerStatus.AwaitingPayment, Attack, Attack, Attack, Attack, Attack, 60, Attack, null, true, 0, 12);

        var page = Render(model);

        Assert.DoesNotContain("<img src=x", page, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", page, StringComparison.Ordinal);
        var refunded = Render(model with { Status = CryptoCustomerStatus.Refunded, Returned = Attack, FeeKept = Attack });
        Assert.DoesNotContain("<img src=x", refunded, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSecondsLeft_AreGivenToTheScriptAndShownAsMinutesAndSeconds()
    {
        var page = Render(Model() with { SecondsRemaining = 125 });

        Assert.Contains("data-seconds-left=\"125\"", page, StringComparison.Ordinal);
        Assert.Contains("<strong id=\"countdown\">2:05</strong>", page, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePageIsLockedDown()
    {
        var http = new DefaultHttpContext();

        CheckoutPage.RenderCrypto(http, Model());

        Assert.Contains("default-src 'none'", http.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void AStatusItDoesNotKnow_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Render(Model((CryptoCustomerStatus)99)));
    }

    [Fact]
    public void TheArgumentsAreRequired()
    {
        Assert.Throws<ArgumentNullException>(() => CheckoutPage.RenderCrypto(null!, Model()));
        Assert.Throws<ArgumentNullException>(() => CheckoutPage.RenderCrypto(new DefaultHttpContext(), null!));
    }

    private static CryptoCheckoutPageModel Model(
        CryptoCustomerStatus status = CryptoCustomerStatus.AwaitingPayment,
        bool sandbox = false,
        int confirmations = 3,
        CryptoRefundReason reason = CryptoRefundReason.None,
        string? returned = null,
        string? feeKept = null,
        Uri? returnUrl = null) =>
        new(
            "Acme Books",
            "ABCD1234",
            "₹10,000.00",
            status,
            "USDC",
            "Ethereum",
            "118.000000",
            "0xdepositaddress",
            "18:00 IST",
            1800,
            "TOKEN",
            returnUrl,
            sandbox,
            confirmations,
            12,
            reason,
            returned,
            feeKept);

    private static string Render(CryptoCheckoutPageModel model) =>
        ((ContentHttpResult)CheckoutPage.RenderCrypto(new DefaultHttpContext(), model)).ResponseContent!;
}
