using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// One gateway for a whole class of tests about the merchant's page: it takes cards itself, as often as a test likes, and a new bank
/// account or UPI address can be used at once. Each test has merchants of its own.
/// </summary>
public sealed class GatewayOfMerchants : IDisposable
{
    private readonly GatewayApiFactory _factory = new();

    public GatewayOfMerchants() => Host = _factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Gateway:Fiat:Provider", "Processor");
        builder.UseSetting("Gateway:Payouts:CoolingOffHours", "0");
        builder.UseSetting("Gateway:Risk:MaxTriesPerInstrument", "10000");
    });

    public WebApplicationFactory<Program> Host { get; }

    public ManualTimeProvider Time => _factory.Time;

    public void Dispose()
    {
        Host.Dispose();
        _factory.Dispose();
    }

    /// <summary>A new merchant that may take payments, has a wallet, and is signed in.</summary>
    internal async Task<SignedInMerchant> MerchantAsync()
    {
        var kept = await KeptMerchants.ActiveAsync(Host);
        var merchant = new SignedInMerchant(Host, kept, kept.Client(Host), await KeptMerchantSignIns.SignedInAsync(Host, kept));
        await ApiFlows.PostAsync<SettlementWalletResponse>(merchant.Server, "/v1/settlement/wallets", new { network = "ethereum", address = kept.Wallet });
        return merchant;
    }
}

/// <summary>A merchant with a wallet, seen from both sides: its server with a key, and a person signed in for it.</summary>
internal sealed record SignedInMerchant(WebApplicationFactory<Program> Host, KeptMerchant Kept, HttpClient Server, HttpClient Person) : IDisposable
{
    /// <summary>Where the page's calls are.</summary>
    public const string Account = "/v1/account";

    private const string AVisa = "4111 1111 1111 1111";

    public void Dispose()
    {
        Server.Dispose();
        Person.Dispose();
    }

    public Task<OrderResponse> OrderAsync(string amount = "10000.00") => ApiFlows.CreateOrderAsync(Server, wallet: Kept.Wallet, amount: amount);

    /// <summary>The customer pays the order by card on the hosted page.</summary>
    public async Task PayAsync(OrderResponse order)
    {
        using var browser = CheckoutHosts.Browser(Host);
        using var card = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["method"] = "card", ["card_number"] = AVisa, ["card_expiry"] = "12/28", ["card_code"] = "737", ["card_name"] = "Asha Verma",
        });
        using var paid = await browser.PostAsync(new Uri($"{order.CheckoutUrl!.AbsolutePath}/pay", UriKind.Relative), card);
        Assert.Equal((HttpStatusCode.SeeOther, order.CheckoutUrl), (paid.StatusCode, paid.Headers.Location));
    }

    /// <summary>An order paid by card, whose crypto has reached the merchant.</summary>
    public async Task<OrderResponse> PaidOrderAsync(string amount = "10000.00")
    {
        var order = await OrderAsync(amount);
        await PayAsync(order);
        var completed = await ApiFlows.PostAsync<OrderResponse>(Server, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal("Completed", completed.Status);
        return completed;
    }

    /// <summary>
    /// A payment of 10,000 rupees the customer made in crypto, and the merchant's share of it on its way: to its wallet, or with
    /// <paramref name="settleIn"/> "INR" to its bank account or UPI address.
    /// </summary>
    public async Task<CryptoPaymentResponse> PaidInCryptoAsync(string? settleIn = null) => await DepositAsync(await AskedInCryptoAsync(settleIn));

    /// <summary>The same payment before the customer has sent anything.</summary>
    public async Task<CryptoPaymentResponse> AskedInCryptoAsync(string? settleIn = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/crypto-payments", UriKind.Relative))
        {
            Content = JsonContent.Create(new { priceCurrency = "INR", priceAmount = 10_000m, payAsset = "USDC@ethereum", customerId = "cust_verified", settleIn }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await Server.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CryptoPaymentResponse>())!;
    }

    /// <summary>The customer sends the crypto.</summary>
    public Task<CryptoPaymentResponse> DepositAsync(CryptoPaymentResponse payment) =>
        ApiFlows.PostAsync<CryptoPaymentResponse>(Server, $"/v1/sandbox/crypto-payments/{payment.PaymentId}/deposit", new { });

    public async Task<RefundResponse> RefundAsync(Guid orderId, decimal amount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/orders/{orderId}/refunds", UriKind.Relative))
        {
            Content = JsonContent.Create(new { amount, currency = "INR", reason = "Item returned by the customer." }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await Server.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RefundResponse>())!;
    }

    public Task<DisputeResponse> DisputedAsync(Guid orderId, decimal? amount = null) =>
        ApiFlows.PostAsync<DisputeResponse>(Server, $"/v1/sandbox/orders/{orderId}/dispute", amount is { } part ? new { amount = part } : new { });

    public async Task<MerchantPaymentPageResponse> PaymentsAsync(string query = "") =>
        (await Person.GetFromJsonAsync<MerchantPaymentPageResponse>($"{Account}/payments{query}"))!;

    /// <summary>What the person signed in is answered: the refusal's code, or null when it is not one.</summary>
    public async Task<(HttpStatusCode Status, string? Code)> PostAsync(string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{Account}{path}", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await Person.SendAsync(request);
        return (response.StatusCode, response.IsSuccessStatusCode ? null : await DisputeFlows.CodeAsync(response));
    }

    public async Task<(HttpStatusCode Status, T Answer)> PostAsync<T>(string path, object body)
    {
        using var response = await Person.PostAsJsonAsync(new Uri($"{Account}{path}", UriKind.Relative), body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<T>())!);
    }

    public async Task<(HttpStatusCode Status, string Code)> RefusalAsync(string path)
    {
        using var response = await Person.GetAsync(new Uri($"{Account}{path}", UriKind.Relative));
        return (response.StatusCode, await DisputeFlows.CodeAsync(response));
    }
}
