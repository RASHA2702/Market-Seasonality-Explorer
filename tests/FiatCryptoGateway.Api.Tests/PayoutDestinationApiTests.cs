using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The merchant's side of payout destinations: registering a bank account or a UPI address, and what comes back.</summary>
public sealed class PayoutDestinationApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string MerchantName = "Acme Foods Private Limited";
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ADestinationIsRegistered_CheckedByName_AndPaidIntoAfterTheCoolingOffPeriod()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        using var otherMerchant = Merchant(host, GatewayApiFactory.ClientBKey);

        var bank = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations",
            new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankMatching, ifsc = SandboxBeneficiaries.TestIfsc, label = "Main account" },
            HttpStatusCode.Created);
        Assert.Equal(("BankAccount", "Test Bank XXXX0001", "Main account", "CoolingOff", clock.GetUtcNow().AddHours(24)), (bank.Kind, bank.Display, bank.Label, bank.Status, bank.UsableFrom));
        var again = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "bankaccount", accountNumber = "1000 0000 0001", ifsc = "test0000001" });
        Assert.Equal(bank.DestinationId, again.DestinationId);                    // 200: already registered

        using var differentResponse = await merchant.PostAsJsonAsync(
            new Uri("/v1/payout-destinations", UriKind.Relative), new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiDifferent });
        Assert.Equal(HttpStatusCode.Created, differentResponse.StatusCode);
        var differentBody = await differentResponse.Content.ReadAsStringAsync();
        var different = JsonSerializer.Deserialize<PayoutDestinationResponse>(differentBody, WebJson)!;
        Assert.Equal(("UpiAddress", "t***@testbank", "UnderReview"), (different.Kind, different.Display, different.Status));
        foreach (var word in new[] { "Unrelated", "Holder", "Different", "Matched", "risk", "Risk", "screen", "bnf_", "third.party", "holder" })
        {
            Assert.DoesNotContain(word, differentBody, StringComparison.Ordinal);                      // the merchant learns nothing about the check
        }

        clock.Advance(TimeSpan.FromHours(24));
        var listed = await merchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations");
        Assert.Equal([(different.DestinationId, "UnderReview"), (bank.DestinationId, "Active")], listed!.Select(item => (item.DestinationId, item.Status)));

        using var otherDisable = await otherMerchant.PostAsync(new Uri($"/v1/payout-destinations/{bank.DestinationId}/disable", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.NotFound, otherDisable.StatusCode);
        Assert.Empty((await otherMerchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations"))!);
        var disabled = await PostAsync<PayoutDestinationResponse>(merchant, $"/v1/payout-destinations/{bank.DestinationId}/disable", new { });
        Assert.Equal("Disabled", disabled.Status);
        using var again2 = await merchant.PostAsync(new Uri($"/v1/payout-destinations/{bank.DestinationId}/disable", UriKind.Relative), null);
        Assert.Equal("PAYOUT_DESTINATION_ALREADY_CLOSED", (await again2.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        using var unknown = await merchant.PostAsync(new Uri($"/v1/payout-destinations/{Guid.NewGuid()}/disable", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task TheMerchantsOwnName_IsTheOneTheAccountIsComparedWith()
    {
        using var host = Host(new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero)), displayName: "Zenith Steel Works");
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);

        var upi = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiSimilar }, HttpStatusCode.Created);

        Assert.Equal("UnderReview", upi.Status);                              // "Zenith Steel Works Enterprises" is not the merchant's own name
        using var ownName = Host(new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero)), displayName: null);
        using var unnamed = Merchant(ownName, GatewayApiFactory.ClientAKey);
        var matching = await PostAsync<PayoutDestinationResponse>(
            unnamed, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);
        Assert.Equal("CoolingOff", matching.Status);                          // without a display name the merchant's name is its client ID, which the sandbox echoes
    }

    [Theory]
    [InlineData("  UpiAddress ")]
    [InlineData("UPIADDRESS")]
    [InlineData("upiaddress")]
    public async Task TheKind_IsReadWithoutRegardToCaseOrSpaces(string kind)
    {
        using var host = Host(new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero)));
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);

        var upi = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind, upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);

        Assert.Equal("UpiAddress", upi.Kind);
    }

    [Fact]
    public async Task ThePartnerIsAskedWithTheName_ThisMerchantIsKnownBy()
    {
        using var host = Host(new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero)));          // only client-a has a display name
        using var merchantA = Merchant(host, GatewayApiFactory.ClientAKey);
        using var merchantB = Merchant(host, GatewayApiFactory.ClientBKey);
        var forA = await PostAsync<PayoutDestinationResponse>(
            merchantA, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);
        var forB = await PostAsync<PayoutDestinationResponse>(
            merchantB, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);
        var payouts = host.Services.GetRequiredService<FiatCryptoGateway.Application.Payouts.PayoutDestinationService>();

        // The sandbox's own account carries the name it is asked about, so what each stored destination says is who it was asked about.
        Assert.Equal(MerchantName, (await payouts.GetForReviewAsync(forA.DestinationId, CancellationToken.None)).HolderName);
        Assert.Equal("client-b", (await payouts.GetForReviewAsync(forB.DestinationId, CancellationToken.None)).HolderName);
        Assert.Equal(("CoolingOff", "CoolingOff"), (forA.Status, forB.Status));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"kind\":null}")]
    [InlineData("{\"kind\":\"\"}")]
    [InlineData("{\"kind\":\"Cash\"}")]
    [InlineData("{\"kind\":\"1\"}")]
    [InlineData("{\"kind\":\"BankAccount\",\"accountNumber\":\"100000000001\",\"ifsc\":\"TEST0000001\",\"upiAddress\":\"test.merchant@testbank\"}")]
    [InlineData("{\"kind\":\"UpiAddress\",\"upiAddress\":\"test.merchant@testbank\",\"accountNumber\":\"100000000001\"}")]
    [InlineData("{\"kind\":\"UpiAddress\",\"upiAddress\":\"test.merchant@testbank\",\"ifsc\":\"TEST0000001\"}")]
    public async Task ARequestThatIsNotClearlyOneKindOrTheOther_IsRefused(string body)
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        using var response = await merchant.PostAsync(new Uri("/v1/payout-destinations", UriKind.Relative), new StringContent(body, new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("INVALID_REQUEST", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task ARequestWithNoBody_IsRefused()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        using var response = await merchant.PostAsync(new Uri("/v1/payout-destinations", UriKind.Relative), new StringContent("null", new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("INVALID_REQUEST", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Theory]
    [InlineData("{\"kind\":\"BankAccount\",\"accountNumber\":\"12345\",\"ifsc\":\"TEST0000001\"}", "INVALID_PAYOUT_DESTINATION")]
    [InlineData("{\"kind\":\"BankAccount\",\"accountNumber\":\"100000000001\",\"ifsc\":\"NOPE\"}", "INVALID_PAYOUT_DESTINATION")]
    [InlineData("{\"kind\":\"BankAccount\",\"ifsc\":\"TEST0000001\"}", "INVALID_PAYOUT_DESTINATION")]
    [InlineData("{\"kind\":\"UpiAddress\",\"upiAddress\":\"not an address\"}", "INVALID_PAYOUT_DESTINATION")]
    [InlineData("{\"kind\":\"UpiAddress\"}", "INVALID_PAYOUT_DESTINATION")]
    [InlineData("{\"kind\":\"BankAccount\",\"accountNumber\":\"123456789012\",\"ifsc\":\"HDFC0001234\"}", "TEST_ACCOUNTS_ONLY")]
    [InlineData("{\"kind\":\"UpiAddress\",\"upiAddress\":\"someone@okhdfcbank\"}", "TEST_ACCOUNTS_ONLY")]
    [InlineData("{\"kind\":\"BankAccount\",\"accountNumber\":\"100000000005\",\"ifsc\":\"TEST0000001\"}", "PAYOUT_DESTINATION_NOT_VERIFIED")]
    [InlineData("{\"kind\":\"UpiAddress\",\"upiAddress\":\"closed.account@testbank\"}", "PAYOUT_DESTINATION_NOT_VERIFIED")]
    public async Task ADestinationThatCannotBeUsed_IsRefusedWithItsReason(string body, string code)
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        using var response = await merchant.PostAsync(new Uri("/v1/payout-destinations", UriKind.Relative), new StringContent(body, new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Theory]
    [InlineData("{\"kind\":\"BankAccount\",\"accountNumber\":\"100000000006\",\"ifsc\":\"TEST0000001\"}")]
    [InlineData("{\"kind\":\"UpiAddress\",\"upiAddress\":\"outage.partner@testbank\"}")]
    public async Task WhenThePartnerCannotBeReached_TheMerchantIsToldToTryAgainLater(string body)
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        using var response = await merchant.PostAsync(new Uri("/v1/payout-destinations", UriKind.Relative), new StringContent(body, new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("30", Assert.Single(response.Headers.GetValues("Retry-After")));
        Assert.Equal("PAYOUT_VERIFICATION_UNAVAILABLE", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task OtherRefusals_AreNotMistakenForAnOutage()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);

        using var response = await merchant.PostAsJsonAsync(new Uri("/v1/orders", UriKind.Relative), new { });

        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(response.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task OnlyAMerchant_CanUseThem()
    {
        using var anonymous = factory.CreateClient();
        using var reviewer = await factory.SignInReviewerAsync();

        using var listAnonymous = await anonymous.GetAsync(new Uri("/v1/payout-destinations", UriKind.Relative));
        using var registerAnonymous = await anonymous.PostAsJsonAsync(new Uri("/v1/payout-destinations", UriKind.Relative), new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        using var listAsReviewer = await reviewer.GetAsync(new Uri("/v1/payout-destinations", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, listAnonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, registerAnonymous.StatusCode);
        Assert.Contains(listAsReviewer.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });
    }

    [Fact]
    public async Task Changes_AreNotifiedToTheMerchant_SignedAndWithoutBankDetails()
    {
        var sender = new RecordingWebhookSender();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", MerchantName);
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", WebhookSecret);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IWebhookSender>(sender);
            });
        });
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        var bank = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations",
            new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankDifferent, ifsc = SandboxBeneficiaries.TestIfsc }, HttpStatusCode.Created);
        var upi = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);
        await PostAsync<PayoutDestinationResponse>(merchant, $"/v1/payout-destinations/{upi.DestinationId}/disable", new { });

        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var now = clock.GetUtcNow();
        var delivered = sender.Sent
            .Select(delivery => (delivery, json: JsonDocument.Parse(delivery.Body).RootElement))
            .Where(item => item.json.GetProperty("type").GetString() == "payout_destination.status_changed")
            .ToList();
        Assert.Equal(
            new[] { (bank.DestinationId, "UnderReview"), (upi.DestinationId, "CoolingOff"), (upi.DestinationId, "Disabled") }.Order(),
            delivered.Select(item => (item.json.GetProperty("data").GetProperty("destinationId").GetGuid(), item.json.GetProperty("data").GetProperty("status").GetString()!)).Order());
        Assert.Equal(                                                            // one destination's notifications arrive in the order they happened
            ["CoolingOff", "Disabled"],
            delivered.Where(item => item.json.GetProperty("data").GetProperty("destinationId").GetGuid() == upi.DestinationId)
                .Select(item => item.json.GetProperty("data").GetProperty("status").GetString()));
        Assert.All(delivered, item =>
        {
            Assert.True(WebhookSignature.Verify(WebhookSecret, item.delivery.Signature, item.delivery.Body, now, TimeSpan.FromMinutes(5)));
            Assert.Equal(item.delivery.EventId, item.json.GetProperty("id").GetGuid());
            foreach (var word in new[] { SandboxBeneficiaries.BankDifferent, "test.merchant", "Unrelated", "Holder", "holder", "bnf_", "Blocked", "risk" })
            {
                Assert.DoesNotContain(word, item.delivery.Body, StringComparison.Ordinal);
            }
        });
        var first = delivered.First(item => item.json.GetProperty("data").GetProperty("destinationId").GetGuid() == bank.DestinationId).json.GetProperty("data");
        Assert.Equal(("BankAccount", "Test Bank XXXX0003"), (first.GetProperty("kind").GetString(), first.GetProperty("display").GetString()));
    }

    private WebApplicationFactory<Program> Host(ManualTimeProvider clock, string? displayName = MerchantName) =>
        factory.WithWebHostBuilder(builder =>
        {
            if (displayName is not null)
            {
                builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", displayName);
            }

            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });

    private static HttpClient Merchant(WebApplicationFactory<Program> host, string key)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await client.PostAsJsonAsync(new Uri(path, UriKind.Relative), body);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
