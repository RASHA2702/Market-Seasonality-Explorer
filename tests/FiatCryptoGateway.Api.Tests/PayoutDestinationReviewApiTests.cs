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

/// <summary>The compliance officer's side of payout destinations: the queue to decide, with the two names to compare, and the decisions.</summary>
public sealed class PayoutDestinationReviewApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string MerchantName = "Acme Foods Private Limited";
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task TheQueue_ListsWhatIsWaiting_OldestFirst_WithTheTwoNamesToCompare()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchantA = Merchant(host, GatewayApiFactory.ClientAKey);
        using var merchantB = Merchant(host, GatewayApiFactory.ClientBKey);
        using var reviewer = await host.SignInReviewerAsync();
        var different = await PostAsync<PayoutDestinationResponse>(
            merchantA, "/v1/payout-destinations", new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankDifferent, ifsc = SandboxBeneficiaries.TestIfsc, label = "Treasury" }, HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromMinutes(5));
        await PostAsync<PayoutDestinationResponse>(                                             // in the merchant's own name: nobody has to decide
            merchantA, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromMinutes(5));
        var blocked = await PostAsync<PayoutDestinationResponse>(
            merchantB, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiBlocked }, HttpStatusCode.Created);

        using var response = await reviewer.GetAsync(new Uri("/v1/review/payout-destinations", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();
        var queue = JsonSerializer.Deserialize<List<ReviewPayoutDestinationResponse>>(body, WebJson)!;

        Assert.Equal([different.DestinationId, blocked.DestinationId], queue.Select(item => item.DestinationId));
        var first = queue[0];
        Assert.Equal(("client-a", MerchantName, "BankAccount", "Test Bank XXXX0003", "Treasury"), (first.Merchant, first.MerchantName, first.Kind, first.Display, first.Label));
        Assert.Equal(("Unrelated Holder Traders", "Different", "Low", SandboxBeneficiaries.Provider), (first.HolderName, first.NameMatch, first.Screening, first.Provider));
        Assert.Equal(("UnderReview", "UnderReview"), (first.Status, first.MerchantSees));
        Assert.StartsWith("bnf_", first.Reference, StringComparison.Ordinal);
        Assert.Equal([("Registered", "client-a", (string?)null)], first.History.Select(action => (action.Action, action.Actor, action.Reason)));
        var second = queue[1];
        Assert.Equal(("client-b", "client-b", "UpiAddress", "Sanctioned Test Holder", "Blocked"), (second.Merchant, second.MerchantName, second.Kind, second.HolderName, second.Screening));
        Assert.DoesNotContain(SandboxBeneficiaries.BankDifferent, body, StringComparison.Ordinal);          // the reviewer is not shown an account number either
        Assert.DoesNotContain("third.party", body, StringComparison.Ordinal);
        Assert.DoesNotContain("blocked.holder", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADecision_NeedsAReason_AndIsKeptWithWhoMadeIt()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        using var reviewer = await host.SignInReviewerAsync();
        var waiting = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiSimilar }, HttpStatusCode.Created);

        using var noReason = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/payout-destinations/{waiting.DestinationId}/approve", UriKind.Relative), new { });
        using var noBody = await reviewer.PostAsync(new Uri($"/v1/review/payout-destinations/{waiting.DestinationId}/reject", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);
        Assert.Equal("REASON_REQUIRED", (await noReason.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        Assert.Equal("REASON_REQUIRED", (await noBody.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        var approved = await PostAsync<ReviewPayoutDestinationResponse>(
            reviewer, $"/v1/review/payout-destinations/{waiting.DestinationId}/approve", new { reason = "The proprietor's own address, confirmed by phone." });

        Assert.Equal(("Approved", "CoolingOff", "Similar"), (approved.Status, approved.MerchantSees, approved.NameMatch));
        Assert.Equal(("Approved", "compliance-officer", "The proprietor's own address, confirmed by phone."), (approved.History[^1].Action, approved.History[^1].Actor, approved.History[^1].Reason));
        Assert.Empty((await reviewer.GetFromJsonAsync<List<ReviewPayoutDestinationResponse>>("/v1/review/payout-destinations"))!);
        Assert.Equal("CoolingOff", (await merchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations"))![0].Status);
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal("Active", (await merchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations"))![0].Status);
    }

    [Fact]
    public async Task AnApprovalAfterTheCoolingOffPeriodHasPassed_IsActiveAtOnce()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        var waiting = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiSimilar }, HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromHours(30));                                         // the reviewer took longer than the cooling-off period
        using var reviewer = await host.SignInReviewerAsync();

        var approved = await PostAsync<ReviewPayoutDestinationResponse>(
            reviewer, $"/v1/review/payout-destinations/{waiting.DestinationId}/approve", new { reason = "The proprietor's own address." });

        Assert.Equal(("Approved", "Active"), (approved.Status, approved.MerchantSees));
        Assert.Equal("Active", (await merchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations"))![0].Status);
    }

    [Fact]
    public async Task AHolderOnASanctionsList_CanOnlyBeRejected()
    {
        using var host = Host(new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero)));
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        using var reviewer = await host.SignInReviewerAsync();
        var blocked = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiBlocked }, HttpStatusCode.Created);

        using var approve = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/payout-destinations/{blocked.DestinationId}/approve", UriKind.Relative), new { reason = "Looks fine to me." });
        var rejected = await PostAsync<ReviewPayoutDestinationResponse>(
            reviewer, $"/v1/review/payout-destinations/{blocked.DestinationId}/reject", new { reason = "On a sanctions list." });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, approve.StatusCode);
        Assert.Equal("PAYOUT_DESTINATION_BLOCKED", (await approve.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        Assert.Equal(("Rejected", "NotAccepted"), (rejected.Status, rejected.MerchantSees));
        Assert.Equal("NotAccepted", (await merchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations"))![0].Status);
        using var again = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/payout-destinations/{blocked.DestinationId}/reject", UriKind.Relative), new { reason = "Again." });
        Assert.Equal("PAYOUT_DESTINATION_NOT_UNDER_REVIEW", (await again.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task AReviewer_CanStopADestinationInUse_WithAReason()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        var active = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching }, HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromHours(25));
        using var reviewer = await host.SignInReviewerAsync();                 // signed in after the jump: a session ends after 30 idle minutes

        var inUse = await reviewer.GetFromJsonAsync<ReviewPayoutDestinationResponse>($"/v1/review/payout-destinations/{active.DestinationId}");
        Assert.Equal(("Approved", "Active", (DateTimeOffset?)null), (inUse!.Status, inUse.MerchantSees, inUse.RetiredAt));          // what the merchant sees follows the clock

        using var noReason = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/payout-destinations/{active.DestinationId}/disable", UriKind.Relative), new { reason = " " });
        var disabled = await PostAsync<ReviewPayoutDestinationResponse>(
            reviewer, $"/v1/review/payout-destinations/{active.DestinationId}/disable", new { reason = "Linked to a fraud report." });

        Assert.Equal("REASON_REQUIRED", (await noReason.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        Assert.Equal(("Disabled", "Disabled", "compliance-officer"), (disabled.Status, disabled.MerchantSees, disabled.History[^1].Actor));
        Assert.Equal("Disabled", (await merchant.GetFromJsonAsync<List<PayoutDestinationResponse>>("/v1/payout-destinations"))![0].Status);
        var one = await reviewer.GetFromJsonAsync<ReviewPayoutDestinationResponse>($"/v1/review/payout-destinations/{active.DestinationId}");
        Assert.Equal(["Registered", "Disabled"], one!.History.Select(action => action.Action));            // one record, whatever its state
    }

    [Fact]
    public async Task AReplacedDestination_ShowsWhenItWasRetired()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 25, 6, 0, 0, TimeSpan.Zero));
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        var first = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankMatching, ifsc = SandboxBeneficiaries.TestIfsc }, HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromHours(24));
        var second = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankMatchingOther, ifsc = SandboxBeneficiaries.TestIfsc }, HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromHours(24));
        using var reviewer = await host.SignInReviewerAsync();

        var replaced = await reviewer.GetFromJsonAsync<ReviewPayoutDestinationResponse>($"/v1/review/payout-destinations/{first.DestinationId}");
        var current = await reviewer.GetFromJsonAsync<ReviewPayoutDestinationResponse>($"/v1/review/payout-destinations/{second.DestinationId}");

        Assert.Equal((second.UsableFrom, "Replaced"), (replaced!.RetiredAt, replaced.MerchantSees));
        Assert.Equal((null, "Active"), (current!.RetiredAt, current.MerchantSees));
    }

    [Fact]
    public async Task AnUnknownDestination_IsNotFound_ForEveryReviewRoute()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var unknown = Guid.NewGuid();

        foreach (var path in new[] { "", "/webhooks" })
        {
            using var read = await reviewer.GetAsync(new Uri($"/v1/review/payout-destinations/{unknown}{path}", UriKind.Relative));
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        }

        foreach (var action in new[] { "approve", "reject", "disable" })
        {
            using var decision = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/payout-destinations/{unknown}/{action}", UriKind.Relative), new { reason = "Test." });
            Assert.Equal(HttpStatusCode.NotFound, decision.StatusCode);
            Assert.Equal("PAYOUT_DESTINATION_NOT_FOUND", (await decision.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }
    }

    [Fact]
    public async Task OnlyAReviewer_CanUseTheQueue()
    {
        using var merchant = factory.CreateClientFor(GatewayApiFactory.ClientAKey);
        using var anonymous = factory.CreateClient();

        foreach (var client in new[] { merchant, anonymous })
        {
            using var queue = await client.GetAsync(new Uri("/v1/review/payout-destinations", UriKind.Relative));
            using var approve = await client.PostAsJsonAsync(new Uri($"/v1/review/payout-destinations/{Guid.NewGuid()}/approve", UriKind.Relative), new { reason = "x" });
            var expected = client == merchant ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized;
            Assert.Equal((expected, expected), (queue.StatusCode, approve.StatusCode));
        }
    }

    [Fact]
    public async Task TheMerchantsNotifications_CanBeSeenByTheReviewer_WithTheirState()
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
        using var reviewer = await host.SignInReviewerAsync();
        var waiting = await PostAsync<PayoutDestinationResponse>(
            merchant, "/v1/payout-destinations", new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankSimilar, ifsc = SandboxBeneficiaries.TestIfsc }, HttpStatusCode.Created);
        await PostAsync<ReviewPayoutDestinationResponse>(
            reviewer, $"/v1/review/payout-destinations/{waiting.DestinationId}/approve", new { reason = "Group company, confirmed." });
        var before = await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/payout-destinations/{waiting.DestinationId}/webhooks");

        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var after = await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/payout-destinations/{waiting.DestinationId}/webhooks");
        Assert.Equal([("Pending", 1), ("Pending", 2)], before!.Select(delivery => (delivery.Status, delivery.OrderEventSequence)));
        Assert.Equal([("Delivered", 1), ("Delivered", 2)], after!.Select(delivery => (delivery.Status, delivery.OrderEventSequence)));
    }

    private WebApplicationFactory<Program> Host(ManualTimeProvider? clock = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", MerchantName);
            if (clock is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
            }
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
