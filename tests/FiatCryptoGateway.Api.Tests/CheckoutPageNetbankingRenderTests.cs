using System.Net;
using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What the checkout page shows for netbanking, rendered without a server: the form, the step at the bank, and the sandbox help.</summary>
public sealed class CheckoutPageNetbankingRenderTests
{
    private static readonly NetbankingBank[] TwoBanks = [new("bank-one", "Bank One"), new("bank-two", "Bank Two")];

    [Fact]
    public void TheForm_OffersEachBankOfTheRail_AsAChoiceThatMustBeMade_AndPaysByNetbanking()
    {
        var page = Render(Model(banks: TwoBanks));

        Assert.Contains("<h2>Pay with netbanking</h2>", page, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"method\" value=\"netbanking\">", page, StringComparison.Ordinal);
        Assert.Contains("<select id=\"bank\" name=\"bank\" required>", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"\" selected disabled>Choose your bank</option>", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"bank-one\">Bank One</option>", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"bank-two\">Bank Two</option>", page, StringComparison.Ordinal);
        Assert.Contains("You approve the payment at your bank. We never see your bank login.", page, StringComparison.Ordinal);
        Assert.Contains("<button type=\"submit\">Pay ₹10,000.00</button>", page, StringComparison.Ordinal);
    }

    [Fact]
    public void WithNoBankToChoose_NoNetbankingFormIsOffered_ButTheOtherWaysAre()
    {
        var page = Render(Model(banks: []));

        Assert.DoesNotContain("Pay with netbanking", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"bank\"", page, StringComparison.Ordinal);
        Assert.Contains("Pay with UPI", page, StringComparison.Ordinal);
        Assert.Contains("Pay with a card", page, StringComparison.Ordinal);
    }

    [Fact]
    public void WhenTheProcessorHasNoNetbanking_NeitherItsFormNorItsTestBanksAreShown()
    {
        var page = Render(Model(methods: [PaymentMethod.Upi, PaymentMethod.Card], banks: TwoBanks));

        Assert.DoesNotContain("Pay with netbanking", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Bank One", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sandbox Bank", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"bank\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void ABanksCodeAndName_AreNeverPutIntoThePageAsMarkup()
    {
        var page = Render(Model(banks: [new("x\"><script>alert(1)</script>", "<b>Evil</b> & 'co'")]));

        Assert.DoesNotContain("<b>Evil</b>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("x\"><script>alert(1)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("alert(1)</script>", page, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;Evil&lt;/b&gt;", page, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStepAtTheBank_NamesTheBank_HasOnlyTwoButtons_AndLetsTheCustomerChooseAnotherWay()
    {
        var page = Render(Model(attempt: Attempt()));

        Assert.Contains("Approve the payment at your bank", page, StringComparison.Ordinal);
        Assert.Contains("Approve the payment of ₹10,000.00 at Sandbox Bank. This page updates by itself once you have.", page, StringComparison.Ordinal);
        Assert.Contains("<button type=\"submit\" name=\"approve\" value=\"yes\">Approve at the bank (sandbox)</button>", page, StringComparison.Ordinal);
        Assert.Contains("<button type=\"submit\" name=\"approve\" value=\"no\" class=\"secondary\">Decline at the bank (sandbox)</button>", page, StringComparison.Ordinal);
        Assert.Contains("There is nothing to type: never enter real bank details here.", page, StringComparison.Ordinal);
        Assert.Contains("<summary>Pay another way</summary>", page, StringComparison.Ordinal);
        Assert.Contains("action=\"TOKEN/authenticate\"", page, StringComparison.Ordinal);
        Assert.Contains($"name=\"attempt\" value=\"{Attempt().AttemptId}\"", page, StringComparison.Ordinal);
        // The stand-in for the bank's page has nothing to type into.
        Assert.DoesNotMatch(@"<form[^>]*/authenticate[^>]*>(?:(?!</form>)[\s\S])*<input[^>]*type=""(text|password|tel|email)""", page);
    }

    [Fact]
    public void OutsideTheSandbox_TheStepAtTheBankHasNoStandInForTheBanksPage_AndNoHelp()
    {
        var page = Render(Model(sandbox: false, banks: [new NetbankingBank("test-bank", "Test Bank")], attempt: Attempt("Test Bank")));

        Assert.Contains("Approve the payment at your bank", page, StringComparison.Ordinal);
        Assert.DoesNotContain("(sandbox)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("/authenticate", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sandbox", page, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSandboxHelp_ListsEveryTestBank_WithWhatItDoes_BesideTheCardsAndAddresses()
    {
        var page = Render(Model(banks: [.. SandboxTestInstruments.Banks.Select(bank => new NetbankingBank(bank.Code, bank.Name))]));

        Assert.Contains("Sandbox: test cards, UPI addresses and banks", page, StringComparison.Ordinal);
        Assert.Contains("<th>Card, address or bank</th>", page, StringComparison.Ordinal);
        var decoded = WebUtility.HtmlDecode(page); // a meaning may hold an apostrophe, which the page escapes
        foreach (var bank in SandboxTestInstruments.Banks)
        {
            Assert.Contains($"<tr><td><code class=\"wrap\">{bank.Name}</code></td><td>{bank.Meaning}</td></tr>", decoded, StringComparison.Ordinal);
        }

        // A bank's name may wrap, so that the table fits a 390px phone; a card number and a UPI address never do.
        Assert.Contains("code.wrap { white-space: normal; }", page, StringComparison.Ordinal);
        Assert.Contains("code { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 13px; white-space: nowrap; }", page, StringComparison.Ordinal);
        Assert.Contains("<td><code>4111 1111 1111 1111</code>", page, StringComparison.Ordinal);
        Assert.Contains("<td><code>success@sandbox</code>", page, StringComparison.Ordinal);
    }

    private static CheckoutAttemptModel Attempt(string bank = "Sandbox Bank") =>
        new(CheckoutAttemptStep.ApproveAtBank, new Guid("a0000000-0000-0000-0000-00000000005a"), bank, 1, null, "AwaitingAuthentication");

    private static CheckoutPageModel Model(
        bool sandbox = true,
        IReadOnlyList<PaymentMethod>? methods = null,
        IReadOnlyList<NetbankingBank>? banks = null,
        CheckoutAttemptModel? attempt = null) =>
        new(
            "Acme Books",
            "ABCD1234",
            "₹10,000.00",
            CustomerPaymentStatus.AwaitingPayment,
            "18:00 IST",
            900,
            "TOKEN",
            null,
            sandbox,
            methods ?? [PaymentMethod.Upi, PaymentMethod.Card, PaymentMethod.Netbanking],
            banks ?? [new NetbankingBank("sandbox-bank", "Sandbox Bank")],
            attempt);

    private static string Render(CheckoutPageModel model) =>
        ((ContentHttpResult)CheckoutPage.Render(new DefaultHttpContext(), model)).ResponseContent!;
}
