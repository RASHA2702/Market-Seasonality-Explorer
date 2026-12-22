using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A customer paying by bank transfer on the hosted page, driven over HTTP as a browser would, with the sandbox's bank.</summary>
public sealed partial class CheckoutBankTransferTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 6, 0, 0, TimeSpan.Zero); // 11:30 in India

    [Fact]
    public async Task ChoosingBankTransfer_ShowsTheAccountMadeForThisPayment_AndTheExactMoneyToSend()
    {
        using var host = Host(new ManualTimeProvider(Start));
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);

        using var chosen = await PostFormAsync(browser, order, "pay", Choose());
        var page = await browser.GetStringAsync(Path(order));
        var reloaded = await browser.GetStringAsync(Path(order));

        Assert.Equal(order.CheckoutUrl, chosen.Headers.Location);
        var attempt = Assert.Single(await Attempts(host).ListForOrderAsync(order.OrderId, None));
        Assert.Equal(PaymentMethod.BankTransfer, attempt.Method);
        Assert.Matches("^9200[0-9]{12}$", attempt.RailReference!);
        foreach (var shown in new[] { page, reloaded }) // the same account on every visit
        {
            Assert.Contains($"<code>{attempt.RailReference}</code>", shown, StringComparison.Ordinal);
            Assert.Contains($"data-copy=\"{attempt.RailReference}\"", shown, StringComparison.Ordinal);
        }

        Assert.Contains("<h2>Send ₹10,000.00 by bank transfer</h2>", page, StringComparison.Ordinal);
        Assert.Contains("GATEWAY PROCESSOR (SANDBOX)", page, StringComparison.Ordinal);
        Assert.Contains("<code>SBXB0000001</code>", page, StringComparison.Ordinal);
        Assert.Contains("data-copy=\"SBXB0000001\"", page, StringComparison.Ordinal);
        Assert.Contains("<dd>Sandbox Bank</dd>", page, StringComparison.Ordinal);
        Assert.Contains("data-copy=\"10000.00\"", page, StringComparison.Ordinal);
        Assert.Contains("Send exactly ₹10,000.00. A different amount is sent back to you.", page, StringComparison.Ordinal);
        Assert.Contains("It must reach us by 11:45 IST.", page, StringComparison.Ordinal); // never past the order's deadline
        Assert.Contains("Send it by IMPS or NEFT. NEFT is paid in half-hourly batches, so it can arrive too late.", page, StringComparison.Ordinal);
        Assert.Contains("<button type=\"submit\" name=\"send\" value=\"exact\">Send ₹10,000.00 (sandbox)</button>", page, StringComparison.Ordinal);
        Assert.Contains("name=\"send\" value=\"wrong\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-money-back=\"held", page, StringComparison.Ordinal);

        // Another way may still be chosen, but not bank transfer again: that would make a new account and turn this one's money away.
        var other = page[page.IndexOf("<details class=\"other\">", StringComparison.Ordinal)..];
        Assert.Contains("If you have already sent the money, do not pay again", other, StringComparison.Ordinal);
        Assert.Contains("Pay with UPI", other, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"bank_transfer\"", page, StringComparison.Ordinal);

        var status = await StatusAsync(browser, order);
        Assert.Equal(("AwaitingPayment", "AwaitingAuthentication", (string?)null), (status.Status, status.Attempt, status.MoneyBack));
    }

    [Fact]
    public async Task TheSandboxSend_PaysTheOrder_WithTheMoneyReadAtOnce()
    {
        using var host = Host();
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var attemptId = await StartTransferAsync(browser, order);

        using var sent = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "exact" });
        var page = await browser.GetStringAsync(Path(order));

        Assert.Equal(order.CheckoutUrl, sent.Headers.Location);
        Assert.Contains("Payment received", page, StringComparison.Ordinal);
        var taken = Assert.Single(await Attempts(host).ListForOrderAsync(order.OrderId, None));
        Assert.True(taken.WasCaptured);
        Assert.Equal((PaymentMethod.BankTransfer, attemptId), (taken.Method, taken.AttemptId.ToString()));
        Assert.Equal((null, "PaymentReceived"), ((await StatusAsync(browser, order)).MoneyBack, (await StatusAsync(browser, order)).Status));
    }

    [Fact]
    public async Task AWrongAmount_IsShownAsSentBack_AndTheExactAmountStillPaysTheSameAccount()
    {
        using var host = Host();
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var attemptId = await StartTransferAsync(browser, order);
        var account = (await Attempts(host).ListForOrderAsync(order.OrderId, None))[0].RailReference!;

        using var wrong = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "wrong" });
        var page = await browser.GetStringAsync(Path(order));
        var status = await StatusAsync(browser, order);

        Assert.Equal(order.CheckoutUrl, wrong.Headers.Location);
        Assert.Contains("₹9,999.00 reached us, which is not the amount due, so it has been sent back to you. Return reference: SBXRET-", page, StringComparison.Ordinal);
        Assert.Contains($"<code>{account}</code>", page, StringComparison.Ordinal); // the same account still waits for the right amount
        Assert.Contains("Send ₹10,000.00 (sandbox)", page, StringComparison.Ordinal);
        Assert.Equal("AwaitingAuthentication", status.Attempt);
        Assert.StartsWith("returned:", status.MoneyBack, StringComparison.Ordinal);
        Assert.Contains($"data-money-back=\"{status.MoneyBack}\"", page, StringComparison.Ordinal);

        using var right = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "exact" });
        var paid = await browser.GetStringAsync(Path(order));

        Assert.Contains("Payment received", paid, StringComparison.Ordinal);
        Assert.Contains("₹9,999.00 reached us", paid, StringComparison.Ordinal); // still told what happened to the first
        Assert.Equal(status.MoneyBack, (await StatusAsync(browser, order)).MoneyBack);
    }

    [Fact]
    public async Task EachNewMoneyThatPaysNothing_ChangesWhatThePageWatches()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var attemptId = await StartTransferAsync(browser, order);
        using var first = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "wrong" });
        var afterFirst = (await StatusAsync(browser, order)).MoneyBack;

        clock.Advance(TimeSpan.FromSeconds(1));
        using var second = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "wrong" });
        var afterSecond = (await StatusAsync(browser, order)).MoneyBack;

        Assert.StartsWith("returned:", afterSecond, StringComparison.Ordinal);
        Assert.NotEqual(afterFirst, afterSecond); // the page reloads and names the newer return
    }

    [Fact]
    public async Task MoneyHeldButNotYetSentBack_IsShownAsBeingSentBack()
    {
        using var host = Host();
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        await StartTransferAsync(browser, order);
        var payment = (await Attempts(host).ListForOrderAsync(order.OrderId, None))[0];
        var credits = host.Services.GetRequiredService<IBankCreditStore>();
        var now = DateTimeOffset.UtcNow;
        var credit = BankCredit.Receive(Guid.NewGuid(), $"TEST-{Guid.NewGuid():N}", payment.RailReference!, payment.Amount, TransferNetwork.Imps, null, now, now);
        await credits.AddIfNewAsync(credit, None);
        var held = (await credits.FindAsync(credit.CreditId, None))!;
        held.Hold(BankCreditReturnReasons.LateOrClosed, payment, now);
        await credits.SaveAsync(held, [], None);

        var page = await browser.GetStringAsync(Path(order));
        var status = await StatusAsync(browser, order);

        Assert.Contains("₹10,000.00 reached us too late, or after that way of paying was closed, so it is being sent back to you.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Return reference", page, StringComparison.Ordinal);
        Assert.StartsWith("held:", status.MoneyBack, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecondTransferForAPaidOrder_IsShownAsSentBack()
    {
        using var host = Host();
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var attemptId = await StartTransferAsync(browser, order);
        using var paid = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "exact" });
        var payment = (await Attempts(host).ListForOrderAsync(order.OrderId, None))[0];

        Bank(host).Send(payment.RailReference!, payment.Amount, TransferNetwork.Imps, null);
        await host.Services.GetRequiredService<PaymentProcessor>().TakeBankCreditsAsync(None);
        var page = await browser.GetStringAsync(Path(order));
        var status = await StatusAsync(browser, order);

        Assert.Contains("Payment received", page, StringComparison.Ordinal);
        Assert.Contains("₹10,000.00 reached us after this order was already paid, so it has been sent back to you.", page, StringComparison.Ordinal);
        Assert.Equal("PaymentReceived", status.Status);
        Assert.NotNull(status.MoneyBack);
    }

    [Fact]
    public async Task ATransferWhoseTimeRanOut_SaysSo_WithoutSayingNothingWasCharged_AndLateMoneyIsSentBack()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock, windowMinutes: 5);
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var attemptId = await StartTransferAsync(browser, order);
        var payment = (await Attempts(host).ListForOrderAsync(order.OrderId, None))[0];

        clock.Advance(TimeSpan.FromMinutes(6)); // past the transfer's five minutes, inside the order's fifteen
        var ended = await browser.GetStringAsync(Path(order));
        var status = await StatusAsync(browser, order);
        using var tooLate = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "exact" });

        Assert.Contains("We did not receive your bank transfer in time. If you have sent it and it arrives late, it will be sent back to you.", ended, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was charged", ended, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<h2>Pay by bank transfer</h2>", ended, StringComparison.Ordinal);
        Assert.Equal("Expired", status.Attempt);
        Assert.Equal(order.CheckoutUrl, tooLate.Headers.Location); // nothing waits for the money, so the sandbox sends none
        Assert.Empty(await Bank(host).PollCreditsAsync(10, None));

        Bank(host).Send(payment.RailReference!, payment.Amount, TransferNetwork.Imps, null); // the customer sends it anyway
        await host.Services.GetRequiredService<PaymentProcessor>().TakeBankCreditsAsync(None);
        var late = await browser.GetStringAsync(Path(order));

        Assert.Contains("₹10,000.00 reached us too late, or after that way of paying was closed, so it has been sent back to you.", late, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoneyThatArrived_ButIsStillBeingApplied_IsShownAsReceived_EvenPastTheTransfersTime()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock, windowMinutes: 5, services: services => services.Intercept<IPaymentAttemptStore>());
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var attemptId = await StartTransferAsync(browser, order);
        var store = FaultyStores.ControlOf(Attempts(host));
        store.Fail("SaveAsync"); // the money is matched, but the approval cannot be saved yet

        using var sent = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = attemptId, ["send"] = "exact" });
        clock.Advance(TimeSpan.FromMinutes(6));
        var page = await browser.GetStringAsync(Path(order));
        var status = await StatusAsync(browser, order);

        Assert.Contains("Finishing your payment", page, StringComparison.Ordinal);
        Assert.Contains("Your money has reached us. This takes a moment.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<h2>Send", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<h2>Pay with", page, StringComparison.Ordinal); // no other way while the money is here
        Assert.Equal("Arrived", status.Attempt);
    }

    [Theory]
    [InlineData(null, "exact")]
    [InlineData("not-a-guid", "exact")]
    [InlineData("00000000-0000-0000-0000-000000000001", null)]
    [InlineData("00000000-0000-0000-0000-000000000001", "lots")]
    public async Task ASandboxSendThatCannotBeRead_IsRefused(string? attempt, string? send)
    {
        using var host = Host();
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var fields = new Dictionary<string, string>();
        if (attempt is not null)
        {
            fields["attempt"] = attempt;
        }

        if (send is not null)
        {
            fields["send"] = send;
        }

        using var response = await PostFormAsync(browser, order, "sandbox-transfer", fields);

        Assert.EndsWith("?problem=INVALID_INSTRUMENT", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSandboxSend_SendsOnlyToTheOrdersOwnWaitingTransfer()
    {
        using var host = Host();
        using var merchant = Merchant(host);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        var other = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(host);
        var othersTransfer = await StartTransferAsync(browser, other);
        using var netbanking = await PostFormAsync(browser, order, "pay", new() { ["method"] = "netbanking", ["bank"] = "sandbox-bank" });
        var mine = (await Attempts(host).ListForOrderAsync(order.OrderId, None))[0].AttemptId.ToString();

        using var othersAttempt = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = othersTransfer, ["send"] = "exact" });
        using var notATransfer = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = mine, ["send"] = "exact" });
        using var unknown = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = Guid.NewGuid().ToString(), ["send"] = "exact" });

        Assert.All([othersAttempt, notATransfer, unknown], response => Assert.Equal(order.CheckoutUrl, response.Headers.Location));
        Assert.Empty(await Bank(host).PollCreditsAsync(10, None));
        var credits = host.Services.GetRequiredService<IBankCreditStore>();
        foreach (var status in Enum.GetValues<BankCreditStatus>())
        {
            Assert.Empty(await credits.ListByStatusAsync(status, 10, None));
        }
    }

    [Fact]
    public async Task TheSandboxSend_IsNotThereWithoutTheProcessor_OrForAnUnknownLink()
    {
        using var partner = Host(provider: "SandboxPartner");
        using var merchant = Merchant(partner);
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using var browser = Browser(partner);

        using var refused = await PostFormAsync(browser, order, "sandbox-transfer", new() { ["attempt"] = Guid.NewGuid().ToString(), ["send"] = "exact" });
        using var choose = await PostFormAsync(browser, order, "pay", Choose());
        using var unknown = await browser.PostAsync(
            new Uri("/checkout/no-such-link/sandbox-transfer", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>()));

        Assert.EndsWith("?problem=PAYMENT_METHOD_UNAVAILABLE", refused.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("?problem=PAYMENT_METHOD_UNAVAILABLE", choose.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Null((await StatusAsync(browser, order)).MoneyBack);
    }

    private WebApplicationFactory<Program> Host(
        ManualTimeProvider? clock = null, string provider = "Processor", int? windowMinutes = null, Action<IServiceCollection>? services = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", provider);
            if (windowMinutes is { } minutes)
            {
                builder.UseSetting("Gateway:Processor:TransferWindowMinutes", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            builder.ConfigureTestServices(collection =>
            {
                if (clock is not null)
                {
                    collection.AddSingleton<TimeProvider>(clock);
                }

                services?.Invoke(collection);
            });
        });

    private static IPaymentAttemptStore Attempts(WebApplicationFactory<Program> host) => host.Services.GetRequiredService<IPaymentAttemptStore>();

    private static SandboxBankTransferRail Bank(WebApplicationFactory<Program> host) => host.Services.GetRequiredService<SandboxBankTransferRail>();

    private static HttpClient Merchant(WebApplicationFactory<Program> host)
    {
        var merchant = host.CreateClient();
        merchant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GatewayApiFactory.ClientAKey);
        return merchant;
    }

    /// <summary>A customer's browser: no API key, and redirects are seen rather than followed.</summary>
    private static HttpClient Browser(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string Path(OrderResponse order) => order.CheckoutUrl!.AbsolutePath;

    private static Task<HttpResponseMessage> PostFormAsync(HttpClient browser, OrderResponse order, string action, Dictionary<string, string> fields) =>
        browser.PostAsync(new Uri($"{Path(order)}/{action}", UriKind.Relative), new FormUrlEncodedContent(fields));

    private static Dictionary<string, string> Choose() => new() { ["method"] = "bank_transfer" };

    private static async Task<CheckoutStatusResponse> StatusAsync(HttpClient browser, OrderResponse order) =>
        (await browser.GetFromJsonAsync<CheckoutStatusResponse>(new Uri(Path(order) + "/status", UriKind.Relative)))!;

    /// <summary>Chooses bank transfer and returns the attempt the page offers to send money for.</summary>
    private static async Task<string> StartTransferAsync(HttpClient browser, OrderResponse order)
    {
        using var chosen = await PostFormAsync(browser, order, "pay", Choose());
        var match = AttemptField().Match(await browser.GetStringAsync(Path(order)));
        Assert.True(match.Success, "The page has no transfer to send money to.");
        return match.Groups[1].Value;
    }

    [GeneratedRegex("name=\"attempt\" value=\"([0-9a-f-]{36})\"", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptField();
}
