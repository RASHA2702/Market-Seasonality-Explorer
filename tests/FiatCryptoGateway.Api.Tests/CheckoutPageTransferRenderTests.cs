using System.Net;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What the checkout page shows for a bank transfer, rendered without a server, and the words it uses.</summary>
public sealed class CheckoutPageTransferRenderTests
{
    private static readonly Guid AttemptId = new("a0000000-0000-0000-0000-00000000006b");

    [Fact]
    public void TheForm_IsOfferedWhenTheProcessorTakesBankTransfers_AndHasNothingToType()
    {
        var offered = Render(Model());
        var notOffered = Render(Model(methods: [PaymentMethod.Upi, PaymentMethod.Card]));

        Assert.Contains("<h2>Pay by bank transfer</h2>", offered, StringComparison.Ordinal);
        Assert.Contains("Send ₹10,000.00 from your bank's app or net banking to an account made for this payment.", Decoded(offered), StringComparison.Ordinal);
        var form = Regex.Match(offered, "<input type=\"hidden\" name=\"method\" value=\"bank_transfer\">(?:(?!</form>)[\\s\\S])*</form>").Value;
        Assert.Contains("<button type=\"submit\">Get account details</button>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("<input", form[1..], StringComparison.Ordinal); // only the hidden method
        Assert.DoesNotContain("bank_transfer", notOffered, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IMPS", "Send it by IMPS.")]
    [InlineData("IMPS,NEFT", "Send it by IMPS or NEFT. NEFT is paid in half-hourly batches, so it can arrive too late.")]
    [InlineData("IMPS,NEFT,RTGS", "Send it by IMPS, NEFT or RTGS. NEFT is paid in half-hourly batches, so it can arrive too late.")]
    [InlineData("RTGS,IMPS", "Send it by RTGS or IMPS.")]
    public void TheNetworks_AreNamed_AndNeftsBatchesWarnedOfOnlyWhenItIsOne(string networks, string words)
    {
        var page = Render(Model(attempt: Waiting(Transfer() with { Networks = networks.Split(',') })));

        Assert.Contains($"<li>{words}</li>", page, StringComparison.Ordinal);
    }

    [Fact]
    public void OutsideTheSandbox_TheAccountIsShown_WithoutAnyStandInForTheCustomersBank()
    {
        var page = Render(Model(sandbox: false, attempt: Waiting(Transfer())));

        Assert.Contains("<h2>Send ₹10,000.00 by bank transfer</h2>", page, StringComparison.Ordinal);
        Assert.Contains("<code>9200123412341234</code>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("sandbox-transfer", page, StringComparison.Ordinal);
        Assert.DoesNotContain("(sandbox)", page, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryDetailOfTheAccount_IsEncoded_InTheTextAndInWhatIsCopied()
    {
        var odd = new CheckoutTransfer("<b>Payee</b>", "1\"><script>x</script>", "I&F", "<i>Bank</i>", "₹1", "1\"", "<12:00>", ["<NEFT>"]);

        var page = Render(Model(attempt: Waiting(odd)));

        foreach (var markup in new[] { "<b>Payee", "<i>Bank", "<script>x", "<12:00>", "<NEFT>", "data-copy=\"1\"\"" })
        {
            Assert.DoesNotContain(markup, page, StringComparison.Ordinal);
        }

        Assert.Contains("&lt;b&gt;Payee&lt;/b&gt;", page, StringComparison.Ordinal);
        Assert.Contains("data-copy=\"I&amp;F\"", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PaymentMethod.BankTransfer, "Arrived", "Your money has reached us. This takes a moment.")]
    [InlineData(PaymentMethod.BankTransfer, "Authorized", "Your money has reached us. This takes a moment.")]
    [InlineData(PaymentMethod.Netbanking, "Authorized", "Your bank has approved it. This takes a moment.")]
    [InlineData(PaymentMethod.Card, "Authorized", "Your bank has approved it. This takes a moment.")]
    public void WhileAPaymentIsBeingCompleted_ItSaysWhatHappened(PaymentMethod method, string status, string words)
    {
        var page = Render(Model(attempt: new CheckoutAttemptModel(CheckoutAttemptStep.Finishing, AttemptId, "label", 0, null, status) { Method = method }));

        Assert.Contains(words, page, StringComparison.Ordinal);
    }

    [Fact]
    public void MoneyThatPaysNothing_IsSaidAboveTheWaysToPay_AndMarkedForThePageToWatch()
    {
        var page = Render(Model() with { MoneyBack = new CheckoutMoneyBack("₹5 <reached> us.", "held:1") });

        Assert.Contains("<p class=\"notice\" role=\"status\">₹5 &lt;reached&gt; us.</p>", page, StringComparison.Ordinal);
        Assert.Contains("data-money-back=\"held:1\"", page, StringComparison.Ordinal);
        Assert.True(page.IndexOf("₹5 &lt;reached", StringComparison.Ordinal) < page.IndexOf("<h2>Pay with UPI</h2>", StringComparison.Ordinal));
        Assert.Contains("data-money-back=\"\"", Render(Model()), StringComparison.Ordinal);
        Assert.Contains("moneyBack.startsWith('held')", page, StringComparison.Ordinal); // a paid page still waits to hear it went back
        Assert.Contains("(now.moneyBack || '') !== moneyBack", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.AwaitingAuthentication, false, 0, CheckoutAttemptStep.SendTransfer, "AwaitingAuthentication", null)]
    [InlineData(PaymentAttemptStatus.AwaitingAuthentication, false, 5, CheckoutAttemptStep.Ended, "Expired", "TIMED_OUT")]
    [InlineData(PaymentAttemptStatus.AwaitingAuthentication, true, 5, CheckoutAttemptStep.Finishing, "Arrived", null)]
    [InlineData(PaymentAttemptStatus.Authorized, false, 5, CheckoutAttemptStep.Finishing, "Authorized", null)]
    public void TheStepOfABankTransfer(PaymentAttemptStatus status, bool arrived, int minutesLater, CheckoutAttemptStep step, string shown, string? decline)
    {
        var now = new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero);
        var view = new PaymentAttemptView(
            AttemptId, Guid.NewGuid(), PaymentMethod.BankTransfer, status, "Bank transfer", ChallengeKind.BankTransfer, null, null, now.AddMinutes(5));

        var model = CheckoutEndpoints.AttemptModel(view, now.AddMinutes(minutesLater), arrived)!;

        Assert.Equal((step, shown, decline, (PaymentMethod?)PaymentMethod.BankTransfer), (model.Step, model.Status, model.DeclineCode, model.Method));
    }

    [Theory]
    [InlineData(BankCreditReturnReasons.WrongAmount, "₹9 reached us, which is not the amount due")]
    [InlineData(BankCreditReturnReasons.AlreadyPaid, "₹9 reached us after this order was already paid")]
    [InlineData(BankCreditReturnReasons.LateOrClosed, "₹9 reached us too late, or after that way of paying was closed")]
    [InlineData(BankCreditReturnReasons.OrderClosed, "₹9 reached us after this order had closed")]
    [InlineData(BankCreditReturnReasons.UnknownReference, "₹9 reached us and could not be used to pay")]
    public void MoneyThatPaysNothing_SaysWhy_AndWhetherItHasGoneBack(string reason, string why)
    {
        var rupees = new Money(9m, Asset.Fiat("INR", 2, "Indian rupee"));
        var at = new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero);

        var held = CustomerMessages.ForMoneyBack(new HeldTransfer(rupees, reason, at, null, null), "₹9");
        var returned = CustomerMessages.ForMoneyBack(new HeldTransfer(rupees, reason, at, at, "REF-1"), "₹9");

        Assert.Equal($"{why}, so it is being sent back to you.", held);
        Assert.Equal($"{why}, so it has been sent back to you. Return reference: REF-1.", returned);
    }

    [Fact]
    public void ATransferThatRanOutOfTime_NeverSaysNothingWasCharged_AndOtherEndingsReadAsUsual()
    {
        var late = CustomerMessages.ForTransferDecline(DeclineCodes.TimedOut);

        Assert.Equal("We did not receive your bank transfer in time. If you have sent it and it arrives late, it will be sent back to you.", late);
        Assert.All(
            CustomerMessages.DeclineCodesWithMessages.Where(code => code != DeclineCodes.TimedOut),
            code => Assert.Equal(CustomerMessages.ForDecline(code), CustomerMessages.ForTransferDecline(code)));
    }

    private static CheckoutTransfer Transfer() =>
        new("GATEWAY PROCESSOR (SANDBOX)", "9200123412341234", "SBXB0000001", "Sandbox Bank", "₹10,000.00", "10000.00", "11:45 IST", ["IMPS", "NEFT"]);

    private static CheckoutAttemptModel Waiting(CheckoutTransfer transfer) =>
        new(CheckoutAttemptStep.SendTransfer, AttemptId, "Bank transfer", 0, null, "AwaitingAuthentication")
        {
            Method = PaymentMethod.BankTransfer,
            Transfer = transfer,
        };

    private static CheckoutPageModel Model(bool sandbox = true, IReadOnlyList<PaymentMethod>? methods = null, CheckoutAttemptModel? attempt = null) =>
        new(
            "Acme Books",
            "ABCD1234",
            "₹10,000.00",
            CustomerPaymentStatus.AwaitingPayment,
            "11:45 IST",
            900,
            "TOKEN",
            null,
            sandbox,
            methods ?? [PaymentMethod.Upi, PaymentMethod.Card, PaymentMethod.BankTransfer],
            [],
            attempt);

    private static string Render(CheckoutPageModel model) =>
        ((ContentHttpResult)CheckoutPage.Render(new DefaultHttpContext(), model)).ResponseContent!;

    private static string Decoded(string page) => WebUtility.HtmlDecode(page);
}
