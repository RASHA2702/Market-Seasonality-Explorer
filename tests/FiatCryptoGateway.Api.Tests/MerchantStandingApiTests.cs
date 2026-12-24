using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What a merchant that is not active is told by the API, and what its customers see on the pages they pay on.</summary>
public sealed partial class MerchantStandingApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string CannotPayNow = "This payment cannot be made right now";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task AMerchantBeingSetUp_IsToldThatItCannotTakePaymentsYet()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = kept.Client(factory);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "MERCHANT_NOT_ACTIVE"), await PostAsync(merchant, "/v1/quotes", AQuote));
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(merchant, "/v1/settlement/wallets", AWallet(kept.Wallet))).Status);
    }

    [Fact]
    public async Task ASuspendedMerchant_StartsNothingNew_AndStillReadsItsPaymentsAndItsBooks()
    {
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = kept.Client(factory);
        var order = await ApiFlows.CreateOrderAsync(merchant, wallet: kept.Wallet);

        await KeptMerchants.SuspendAsync(factory, kept);

        var customer = SandboxCustomerDirectory.Verified;
        var payment = new { priceCurrency = "INR", priceAmount = 10_000m, payAsset = "USDC@ethereum", customerId = customer };
        var notActive = (HttpStatusCode.UnprocessableEntity, "MERCHANT_NOT_ACTIVE");
        Assert.Equal(notActive, await PostAsync(merchant, "/v1/quotes", AQuote));
        Assert.Equal(notActive, await PostAsync(merchant, "/v1/orders", new { quoteId = Guid.NewGuid(), customerId = customer }));
        Assert.Equal(notActive, await PostAsync(merchant, "/v1/crypto-payments", payment));
        var suspended = (HttpStatusCode.UnprocessableEntity, "MERCHANT_SUSPENDED");
        Assert.Equal(suspended, await PostAsync(merchant, "/v1/settlement/wallets", AWallet(ApiFlows.Address)));
        Assert.Equal(suspended, await PostAsync(merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }));

        foreach (var path in new[] { $"/v1/orders/{order.OrderId}", "/v1/balance", "/v1/statement", "/v1/settlement/wallets", "/v1/settlement/schedule", "/v1/pricing" })
        {
            using var response = await merchant.GetAsync(new Uri(path, UriKind.Relative));
            Assert.Equal((path, HttpStatusCode.OK), (path, response.StatusCode));
        }
    }

    [Fact]
    public async Task TheCheckoutPage_OffersNoWayToPay_WhileItsMerchantIsSuspended()
    {
        using var host = ProcessorHost();
        var kept = await KeptMerchants.ActiveAsync(host);
        using var merchant = kept.Client(host);
        var order = await ApiFlows.CreateOrderAsync(merchant, wallet: kept.Wallet);
        var path = order.CheckoutUrl!.AbsolutePath;
        using var browser = CheckoutHosts.Browser(host);
        Assert.Contains("Pay with UPI", await browser.GetStringAsync(path), StringComparison.Ordinal);

        await KeptMerchants.SuspendAsync(host, kept);
        var page = await browser.GetStringAsync(path);

        Assert.Contains(CannotPayNow, page, StringComparison.Ordinal);
        Assert.Contains("Globex Tea cannot take payments at the moment. Please contact Globex Tea.", page, StringComparison.Ordinal);
        AssertNothingToPayWith(page);
        Assert.DoesNotContain("suspend", page, StringComparison.OrdinalIgnoreCase); // why is between the merchant and the gateway

        // A page that was still open can still send its form: it is refused, and the page says so once.
        using var late = await browser.PostAsync(new Uri($"{path}/pay", UriKind.Relative), new FormUrlEncodedContent(ACard("4111 1111 1111 1111")));
        Assert.Equal(HttpStatusCode.SeeOther, late.StatusCode);
        Assert.EndsWith("?problem=MERCHANT_NOT_ACTIVE", late.Headers.Location!.ToString(), StringComparison.Ordinal);
        page = await browser.GetStringAsync(late.Headers.Location.PathAndQuery);
        Assert.Contains(CannotPayNow, page, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"notice\"", page, StringComparison.Ordinal);
        Assert.Empty(await host.Services.GetRequiredService<IPaymentAttemptStore>().ListForOrderAsync(order.OrderId, None));

        await KeptMerchants.ResumeAsync(host, kept);
        page = await browser.GetStringAsync(path);
        Assert.Contains("Pay with UPI", page, StringComparison.Ordinal);
        Assert.DoesNotContain(CannotPayNow, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACustomerInTheMiddleOfPaying_CanFinish_ButIsNotOfferedAnotherWay()
    {
        using var host = ProcessorHost();
        var kept = await KeptMerchants.ActiveAsync(host);
        using var merchant = kept.Client(host);
        var order = await ApiFlows.CreateOrderAsync(merchant, wallet: kept.Wallet);
        var path = order.CheckoutUrl!.AbsolutePath;
        using var browser = CheckoutHosts.Browser(host);
        using var started = await browser.PostAsync(new Uri($"{path}/pay", UriKind.Relative), new FormUrlEncodedContent(ACard("4242 4242 4242 4242")));

        await KeptMerchants.SuspendAsync(host, kept);
        var page = await browser.GetStringAsync(path);

        Assert.Contains("Enter the code from your bank", page, StringComparison.Ordinal);
        Assert.Contains("Pay within", page, StringComparison.Ordinal);
        Assert.Contains("This page updates by itself.", page, StringComparison.Ordinal);
        Assert.Contains("the one-time password <code>123456</code>", page, StringComparison.Ordinal); // the sandbox's help is still needed
        Assert.DoesNotContain("Pay another way", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Skip the form", page, StringComparison.Ordinal);
        Assert.DoesNotContain(CannotPayNow, page, StringComparison.Ordinal);

        var answer = new Dictionary<string, string> { ["attempt"] = AttemptField().Match(page).Groups[1].Value, ["code"] = SandboxTestInstruments.Otp };
        using var answered = await browser.PostAsync(new Uri($"{path}/authenticate", UriKind.Relative), new FormUrlEncodedContent(answer));

        Assert.Equal(order.CheckoutUrl, answered.Headers.Location);
        Assert.Contains("Payment received", await browser.GetStringAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACustomerWhosePaymentWasDeclined_IsToldBoth_WhenTheMerchantIsSuspendedMeanwhile()
    {
        using var host = ProcessorHost();
        var kept = await KeptMerchants.ActiveAsync(host);
        using var merchant = kept.Client(host);
        var order = await ApiFlows.CreateOrderAsync(merchant, wallet: kept.Wallet);
        var path = order.CheckoutUrl!.AbsolutePath;
        using var browser = CheckoutHosts.Browser(host);
        using var declined = await browser.PostAsync(new Uri($"{path}/pay", UriKind.Relative), new FormUrlEncodedContent(ACard("4000 0000 0000 9995")));

        await KeptMerchants.SuspendAsync(host, kept);
        var page = await browser.GetStringAsync(path);

        Assert.Contains("There was not enough money available.", page, StringComparison.Ordinal);
        Assert.Contains(CannotPayNow, page, StringComparison.Ordinal);
        AssertNothingToPayWith(page);
    }

    [Fact]
    public async Task ThePageForCrypto_ShowsNoAddress_WhileItsMerchantIsSuspended_AndStillShowsATransferThatArrives()
    {
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = kept.Client(factory);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(merchant, "/v1/settlement/wallets", AWallet(kept.Wallet))).Status);
        var payment = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        var path = payment.CheckoutUrl.AbsolutePath;
        using var browser = CheckoutHosts.Browser(factory);

        await KeptMerchants.SuspendAsync(factory, kept);
        var page = await browser.GetStringAsync(path);

        Assert.Contains(CannotPayNow, page, StringComparison.Ordinal);
        Assert.Contains("do not send crypto for this one", page, StringComparison.Ordinal);
        Assert.Contains("If you already sent it, this page shows when it arrives.", page, StringComparison.Ordinal);
        Assert.Contains("This page updates by itself.", page, StringComparison.Ordinal);
        Assert.DoesNotContain(payment.DepositAddress, page, StringComparison.Ordinal);
        AssertNoForms(page);

        // The customer had copied the address before, and sends anyway.
        using var sent = await browser.PostAsync(
            new Uri($"{path}/sandbox-pay", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string> { ["scenario"] = "unconfirmed" }));
        Assert.Contains("Waiting for the network", await browser.GetStringAsync(path), StringComparison.Ordinal);

        await KeptMerchants.ResumeAsync(factory, kept);
        var next = await ApiFlows.CreateCryptoPaymentAsync(merchant);
        Assert.Contains(next.DepositAddress, await browser.GetStringAsync(next.CheckoutUrl.AbsolutePath), StringComparison.Ordinal);
    }

    private static object AQuote => new { sourceCurrency = "INR", sourceAmount = "10000.00", destinationAsset = "USDC@ethereum" };

    private static object AWallet(string address) => new { network = "ethereum", address };

    private static Dictionary<string, string> ACard(string number) =>
        new() { ["method"] = "card", ["card_number"] = number, ["card_expiry"] = "12/28", ["card_code"] = "737", ["card_name"] = "Asha Verma" };

    private static void AssertNothingToPayWith(string page)
    {
        AssertNoForms(page);
        Assert.DoesNotContain("Pay within", page, StringComparison.Ordinal);
        Assert.DoesNotContain("This page updates by itself.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Skip the form", page, StringComparison.Ordinal);
    }

    private static void AssertNoForms(string page) => Assert.DoesNotContain("<form", page, StringComparison.Ordinal);

    private WebApplicationFactory<Program> ProcessorHost() =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Fiat:Provider", "Processor"));

    private static async Task<(HttpStatusCode Status, string? Code)> PostAsync(HttpClient merchant, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await merchant.SendAsync(request);
        return response.IsSuccessStatusCode ? (response.StatusCode, null) : (response.StatusCode, await DisputeFlows.CodeAsync(response));
    }

    [GeneratedRegex("name=\"attempt\" value=\"([0-9a-f-]{36})\"", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptField();
}
