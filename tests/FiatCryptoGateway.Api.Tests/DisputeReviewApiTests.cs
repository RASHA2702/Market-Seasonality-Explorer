using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static FiatCryptoGateway.Api.Tests.DisputeFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// The compliance officer's side of card disputes: every merchant's disputes still going and those that ended, one dispute with
/// its whole history, how its notifications to the merchant went, and the refunds the payment network has not yet confirmed.
/// A reviewer only watches: the merchant answers and the card network rules.
/// </summary>
public sealed class DisputeReviewApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string MerchantName = "Acme Books";
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task TheDisputesStillGoing_OfEveryMerchant_AreListedNearestDeadlineFirst_WithTheMerchantsNameAndTheHoursLeft()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchantA = Merchant(host, GatewayApiFactory.ClientAKey);
        using var merchantB = Merchant(host, GatewayApiFactory.ClientBKey);
        var dueFirst = await OpenedDisputeAsync(host, merchantB); // opened first: due on 1 December at 12:00
        clock.Advance(TimeSpan.FromHours(3));
        var dueSecond = await OpenedDisputeAsync(host, merchantA); // 15:00
        clock.Advance(TimeSpan.FromHours(1));
        var answered = await OpenedDisputeAsync(host, merchantA); // 16:00, and answered at once
        using (var answer = await AnswerAsync(merchantA, answered.DisputeId, """{ "text": "Delivered on 12 February." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        clock.Advance(TimeSpan.FromHours(26)); // 25 November, 18:00
        using var reviewer = await host.SignInReviewerAsync(); // signed in now: a session does not outlast its idle time on the clock
        using var response = await reviewer.GetAsync(new Uri("/v1/review/disputes", UriKind.Relative));
        var raw = await response.Content.ReadAsStringAsync();
        var list = JsonSerializer.Deserialize<List<ReviewDisputeResponse>>(raw, WebJson)!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([dueFirst.DisputeId, dueSecond.DisputeId, answered.DisputeId], list.Select(dispute => dispute.DisputeId));
        Assert.Equal(
            [("client-b", "client-b", "Open", (double?)138.0), ("client-a", MerchantName, "Open", 141.0), ("client-a", MerchantName, "UnderReview", null)],
            list.Select(dispute => (dispute.Merchant, dispute.MerchantName, dispute.Status, dispute.HoursToRespond)));
        var first = list[0];
        Assert.Equal(
            (dueFirst.OrderId, "10000.00", "INR", "Fraud", dueFirst.NetworkCaseId, Start, Start.AddDays(7), Start),
            (first.OrderId, first.Amount, first.Currency, first.Reason, first.NetworkCaseId, first.OpenedAt, first.RespondBy, first.UpdatedAt));
        Assert.Null(first.Evidence);
        Assert.Null(first.DecidedAt);
        Assert.Equal(
            [(1, (string?)null, "Open", "DISPUTE_OPENED", Start)],
            first.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.Cause, entry.OccurredAt)));
        Assert.Equal(
            ("Delivered on 12 February.", Start.AddHours(4)), // the reviewer reads the merchant's answer
            (list[2].Evidence!.Text, list[2].Evidence!.SubmittedAt));
        Assert.Equal(
            [("Open", "UnderReview", "EVIDENCE_SUBMITTED")],
            list[2].Events.Skip(1).Select(entry => (entry.From!, entry.To, entry.Cause)));
        using var json = JsonDocument.Parse(raw); // the names a console's code reads
        var item = json.RootElement[0];
        Assert.Equal(
            ("client-b", "client-b", 138.0, "DISPUTE_OPENED"),
            (item.GetProperty("merchant").GetString(), item.GetProperty("merchantName").GetString(), item.GetProperty("hoursToRespond").GetDouble(),
                item.GetProperty("events")[0].GetProperty("cause").GetString()));
        Assert.Equal(JsonValueKind.Null, json.RootElement[2].GetProperty("hoursToRespond").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("evidence").ValueKind);
    }

    [Fact]
    public async Task ADisputePastTheNetworksDeadline_ThatTheGatewayHasNotYetClosed_ShowsNegativeHoursLeft()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant);
        clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(90)); // 90 minutes past the deadline
        using var reviewer = await host.SignInReviewerAsync();

        var list = (await reviewer.GetFromJsonAsync<List<ReviewDisputeResponse>>("/v1/review/disputes"))!;

        var shown = Assert.Single(list);
        Assert.Equal((dispute.DisputeId, "Open", -1.5), (shown.DisputeId, shown.Status, shown.HoursToRespond));
    }

    [Fact]
    public async Task TheDisputesThatEnded_AreListedNewestFirst_WithHowTheyEnded_AndTheOnesStillGoingAreNot()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchantA = Merchant(host, GatewayApiFactory.ClientAKey);
        using var merchantB = Merchant(host, GatewayApiFactory.ClientBKey);
        var accepted = await OpenedDisputeAsync(host, merchantA);
        var lost = await OpenedDisputeAsync(host, merchantB);
        var won = await OpenedDisputeAsync(host, merchantA);
        var going = await OpenedDisputeAsync(host, merchantB);
        clock.Advance(TimeSpan.FromHours(1));
        using (var acceptance = await AcceptAsync(merchantA, accepted.DisputeId)) // lost by acceptance, at 13:00
        {
            Assert.Equal(HttpStatusCode.OK, acceptance.StatusCode);
        }

        clock.Advance(TimeSpan.FromHours(1));
        using (var ruling = await DecideAsync(merchantB, lost.DisputeId, """{ "outcome": "Lost" }""")) // 14:00
        {
            Assert.Equal(HttpStatusCode.OK, ruling.StatusCode);
        }

        clock.Advance(TimeSpan.FromHours(1));
        using (var answer = await AnswerAsync(merchantA, won.DisputeId, """{ "text": "Delivered." }""")) // 15:00
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        clock.Advance(TimeSpan.FromHours(1));
        using (var ruling = await DecideAsync(merchantA, won.DisputeId, """{ "outcome": "Won" }""")) // 16:00
        {
            Assert.Equal(HttpStatusCode.OK, ruling.StatusCode);
        }

        using var reviewer = await host.SignInReviewerAsync();
        var ended = (await reviewer.GetFromJsonAsync<List<ReviewDisputeResponse>>("/v1/review/disputes/ended"))!;

        Assert.Equal([won.DisputeId, lost.DisputeId, accepted.DisputeId], ended.Select(dispute => dispute.DisputeId));
        Assert.Equal(
            [("Won", "NETWORK_RULED_FOR_MERCHANT", (DateTimeOffset?)Start.AddHours(4), "client-a", MerchantName),
                ("Lost", "NETWORK_RULED_AGAINST_MERCHANT", Start.AddHours(2), "client-b", "client-b"),
                ("Lost", "DISPUTE_ACCEPTED", null, "client-a", MerchantName)],
            ended.Select(dispute => (dispute.Status, dispute.Events[^1].Cause, dispute.DecidedAt, dispute.Merchant, dispute.MerchantName)));
        Assert.All(ended, dispute => Assert.Null(dispute.HoursToRespond)); // nothing is left to answer
        Assert.Equal(
            (Start.AddHours(4), "Delivered."),
            (ended[0].UpdatedAt, ended[0].Evidence!.Text));
        Assert.Null(ended[1].Evidence);
        var ongoing = (await reviewer.GetFromJsonAsync<List<ReviewDisputeResponse>>("/v1/review/disputes"))!;
        Assert.Equal([going.DisputeId], ongoing.Select(dispute => dispute.DisputeId));
    }

    [Fact]
    public async Task OneDispute_IsShownWithItsWholeHistory_WhicheverMerchantsItIs_AndOneThatDoesNotExistIsNotFound()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchantA = Merchant(host, GatewayApiFactory.ClientAKey);
        using var merchantB = Merchant(host, GatewayApiFactory.ClientBKey);
        var dispute = await OpenedDisputeAsync(host, merchantA);
        clock.Advance(TimeSpan.FromHours(2));
        using (var answer = await AnswerAsync(merchantA, dispute.DisputeId, """{ "text": "Delivered." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        clock.Advance(TimeSpan.FromHours(3));
        using (var ruling = await DecideAsync(merchantA, dispute.DisputeId, """{ "outcome": "Won" }"""))
        {
            Assert.Equal(HttpStatusCode.OK, ruling.StatusCode);
        }

        using var reviewer = await host.SignInReviewerAsync();
        var shown = (await reviewer.GetFromJsonAsync<ReviewDisputeResponse>($"/v1/review/disputes/{dispute.DisputeId}"))!;

        Assert.Equal(
            (dispute.DisputeId, dispute.OrderId, "client-a", MerchantName, "Won", Start.AddHours(5), (DateTimeOffset?)Start.AddHours(5)),
            (shown.DisputeId, shown.OrderId, shown.Merchant, shown.MerchantName, shown.Status, shown.UpdatedAt, shown.DecidedAt));
        Assert.Equal(
            [(1, (string?)null, "Open", "DISPUTE_OPENED", Start),
                (2, "Open", "UnderReview", "EVIDENCE_SUBMITTED", Start.AddHours(2)),
                (3, "UnderReview", "Won", "NETWORK_RULED_FOR_MERCHANT", Start.AddHours(5))],
            shown.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.Cause, entry.OccurredAt)));
        Assert.Equal(("Delivered.", Start.AddHours(2)), (shown.Evidence!.Text, shown.Evidence.SubmittedAt));
        var listed = (await reviewer.GetFromJsonAsync<List<ReviewDisputeResponse>>("/v1/review/disputes/ended"))!.Single();
        Assert.Equal(JsonSerializer.Serialize(shown, WebJson), JsonSerializer.Serialize(listed, WebJson)); // the same dispute, in the list and on its own

        using var nobody = await reviewer.GetAsync(new Uri($"/v1/review/disputes/{Guid.NewGuid()}", UriKind.Relative));
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (nobody.StatusCode, await CodeAsync(nobody)));
        using var notTheirs = await merchantB.GetAsync(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)); // the other merchant still cannot
        Assert.Equal(HttpStatusCode.NotFound, notTheirs.StatusCode);
    }

    [Fact]
    public async Task TheMerchantsNotificationsAboutADispute_CanBeSeenByTheReviewer_WithTheirState_AndForAnUnknownDisputeThereIsNoSuchList()
    {
        var sender = new RecordingWebhookSender();
        var clock = new ManualTimeProvider(Start);
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", "Processor");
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
        var dispute = await OpenedDisputeAsync(host, merchant);
        using (var answer = await AnswerAsync(merchant, dispute.DisputeId, """{ "text": "Delivered." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        using (var ruling = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Won" }"""))
        {
            Assert.Equal(HttpStatusCode.OK, ruling.StatusCode);
        }

        var before = (await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/disputes/{dispute.DisputeId}/webhooks"))!;
        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var after = (await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/disputes/{dispute.DisputeId}/webhooks"))!;

        Assert.Equal([("Pending", 1), ("Pending", 2), ("Pending", 3)], before.Select(delivery => (delivery.Status, delivery.OrderEventSequence)));
        Assert.Equal([("Delivered", 1), ("Delivered", 2), ("Delivered", 3)], after.Select(delivery => (delivery.Status, delivery.OrderEventSequence)));
        using var nobody = await reviewer.GetAsync(new Uri($"/v1/review/disputes/{Guid.NewGuid()}/webhooks", UriKind.Relative));
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (nobody.StatusCode, await CodeAsync(nobody)));
    }

    [Fact]
    public async Task TheRefundsTheNetworkHasNotConfirmed_AreListedForAReviewer_OldestFirst_WithTheMerchantAndHowLongTheyHaveWaited()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var reviewer = await host.SignInReviewerAsync();
        var store = host.Services.GetRequiredService<IMerchantRefundStore>();
        var inr = host.Services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("INR"));
        var usd = host.Services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("USD"));
        var longest = PendingRefund("client-a", new Money(2_500m, inr), Start.AddHours(-1));
        var middle = PendingRefund("client-b", new Money(1_000.5m, inr), Start.AddMinutes(-20));
        var abroad = PendingRefund("client-a", new Money(12.5m, usd), Start.AddMinutes(-5)); // a refund is in the currency the customer paid in
        var justNow = PendingRefund("client-a", new Money(300m, inr), Start.AddSeconds(-30)); // not yet a whole minute
        var ahead = PendingRefund("client-b", new Money(40m, inr), Start.AddMinutes(5)); // another machine's clock a little ahead: never negative
        var done = PendingRefund("client-a", new Money(10m, inr), Start.AddHours(-2));
        done.Complete(Start.AddHours(-2), Start.AddHours(-2)); // the network has confirmed this one
        foreach (var refund in new[] { justNow, longest, abroad, done, ahead, middle })
        {
            await store.AddAsync(refund, CancellationToken.None);
        }

        using var response = await reviewer.GetAsync(new Uri("/v1/review/refunds/pending", UriKind.Relative));
        var raw = await response.Content.ReadAsStringAsync();
        var list = JsonSerializer.Deserialize<List<ReviewPendingRefundResponse>>(raw, WebJson)!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [(longest.RefundId, longest.OrderId, "client-a", MerchantName, "2500.00", "INR", Start.AddHours(-1), 60),
                (middle.RefundId, middle.OrderId, "client-b", "client-b", "1000.50", "INR", Start.AddMinutes(-20), 20),
                (abroad.RefundId, abroad.OrderId, "client-a", MerchantName, "12.50", "USD", Start.AddMinutes(-5), 5),
                (justNow.RefundId, justNow.OrderId, "client-a", MerchantName, "300.00", "INR", Start.AddSeconds(-30), 0),
                (ahead.RefundId, ahead.OrderId, "client-b", "client-b", "40.00", "INR", Start.AddMinutes(5), 0)],
            list.Select(refund => (refund.RefundId, refund.OrderId, refund.Merchant, refund.MerchantName, refund.Amount, refund.Currency, refund.RequestedAt, refund.WaitingMinutes)));
        using var json = JsonDocument.Parse(raw); // the names a console's code reads
        Assert.Equal(
            ("client-a", MerchantName, "2500.00", "INR", 60),
            (json.RootElement[0].GetProperty("merchant").GetString(), json.RootElement[0].GetProperty("merchantName").GetString(),
                json.RootElement[0].GetProperty("amount").GetString(), json.RootElement[0].GetProperty("currency").GetString(),
                json.RootElement[0].GetProperty("waitingMinutes").GetInt32()));
    }

    [Fact]
    public async Task TheReviewersLists_AskFor500DisputesStillGoing_50ThatEnded_AndTheOldest200PendingRefunds()
    {
        var disputes = new LimitNotingDisputeStore();
        var refunds = new LimitNotingRefundStore();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", "Processor");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ICardDisputeStore>(disputes);
                services.AddSingleton<IMerchantRefundStore>(refunds);
            });
        });
        using var reviewer = await host.SignInReviewerAsync();

        Assert.Empty((await reviewer.GetFromJsonAsync<List<ReviewDisputeResponse>>("/v1/review/disputes"))!);
        Assert.Empty((await reviewer.GetFromJsonAsync<List<ReviewDisputeResponse>>("/v1/review/disputes/ended"))!);
        Assert.Empty((await reviewer.GetFromJsonAsync<List<ReviewPendingRefundResponse>>("/v1/review/refunds/pending"))!);

        Assert.Equal([500], disputes.OngoingLimits);
        Assert.Equal([50], disputes.EndedLimits);
        Assert.Equal([200], refunds.Limits);
        Assert.Empty(disputes.Limits); // the merchants' own lists were not asked for
    }

    [Fact]
    public async Task TheReviewRoutes_NeedAReviewer_AMerchantsKeyIsRefused_AndSoIsNoOne()
    {
        using var host = Host(new ManualTimeProvider(Start));
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        using var anonymous = host.CreateClient();
        var dispute = await OpenedDisputeAsync(host, merchant);

        foreach (var path in new[]
        {
            "/v1/review/disputes",
            "/v1/review/disputes/ended",
            $"/v1/review/disputes/{dispute.DisputeId}",
            $"/v1/review/disputes/{dispute.DisputeId}/webhooks",
            "/v1/review/refunds/pending",
        })
        {
            using var asMerchant = await merchant.GetAsync(new Uri(path, UriKind.Relative));
            using var asNobody = await anonymous.GetAsync(new Uri(path, UriKind.Relative));
            Assert.Equal((path, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized), (path, asMerchant.StatusCode, asNobody.StatusCode));
        }
    }

    [Fact]
    public async Task AReviewerOnlyWatches_ItCannotAnswerAcceptOrRuleOnAMerchantsDispute()
    {
        var clock = new ManualTimeProvider(Start);
        using var host = Host(clock);
        using var merchant = Merchant(host, GatewayApiFactory.ClientAKey);
        using var reviewer = await host.SignInReviewerAsync();
        var dispute = await OpenedDisputeAsync(host, merchant);
        var id = dispute.DisputeId;

        foreach (var (onReview, onMerchantApi) in new[]
        {
            ($"/v1/review/disputes/{id}/evidence", $"/v1/disputes/{id}/evidence"),
            ($"/v1/review/disputes/{id}/accept", $"/v1/disputes/{id}/accept"),
            ($"/v1/review/disputes/{id}/decide", $"/v1/sandbox/disputes/{id}/decide"),
        })
        {
            using var noRoute = await reviewer.PostAsJsonAsync(new Uri(onReview, UriKind.Relative), new { text = "Delivered.", outcome = "Won" });
            using var notAKey = await reviewer.PostAsJsonAsync(new Uri(onMerchantApi, UriKind.Relative), new { text = "Delivered.", outcome = "Won" });
            Assert.Equal((onReview, HttpStatusCode.NotFound, string.Empty), (onReview, noRoute.StatusCode, await noRoute.Content.ReadAsStringAsync())); // no such route, not even "no such dispute"
            Assert.Equal((onMerchantApi, HttpStatusCode.Forbidden), (onMerchantApi, notAKey.StatusCode)); // a reviewer's session is not a merchant's key
        }

        using var onTheDispute = await reviewer.PostAsJsonAsync(new Uri($"/v1/review/disputes/{id}", UriKind.Relative), new { });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, onTheDispute.StatusCode);
        Assert.Equal(dispute, (await merchant.GetFromJsonAsync<DisputeResponse>($"/v1/disputes/{id}"))!); // nothing changed
    }

    private static MerchantRefund PendingRefund(string clientId, Money amount, DateTimeOffset at) =>
        MerchantRefund.Request(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), clientId, amount, "Item returned.", $"gp_rfd_{Guid.NewGuid():N}", at);

    private WebApplicationFactory<Program> Host(ManualTimeProvider clock) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", "Processor");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", MerchantName);
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });

    private static HttpClient Merchant(WebApplicationFactory<Program> host, string key)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>A store of refunds that holds none and notes how many pending ones each list of a reviewer's asked for.</summary>
    private sealed class LimitNotingRefundStore : IMerchantRefundStore
    {
        private readonly List<int> _limits = [];

        public IReadOnlyList<int> Limits
        {
            get
            {
                lock (_limits)
                {
                    return [.. _limits];
                }
            }
        }

        public Task AddAsync(MerchantRefund refund, CancellationToken cancellationToken) => throw new NotSupportedException("This store only lists.");

        public Task SaveAsync(MerchantRefund refund, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store only lists.");

        public Task<MerchantRefund?> FindAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult<MerchantRefund?>(null);

        public Task<IReadOnlyList<MerchantRefund>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MerchantRefund>>([]);

        public Task<IReadOnlyList<MerchantRefund>> ListForMerchantAsync(string clientId, ListPosition? after, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MerchantRefund>>([]);

        public Task<IReadOnlyList<MerchantRefund>> ListPendingAsync(int limit, CancellationToken cancellationToken)
        {
            lock (_limits)
            {
                _limits.Add(limit);
            }

            return Task.FromResult<IReadOnlyList<MerchantRefund>>([]);
        }

        public Task<IReadOnlyList<MerchantRefund>> ListRefundedBetweenAsync(
            DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MerchantRefund>>([]);

        public Task<decimal> GetPendingAmountAsync(string clientId, AssetId asset, CancellationToken cancellationToken) => Task.FromResult(0m);
    }
}
