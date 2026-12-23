using System.Net;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Merchants;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Staff open and look after the gateway's own merchants over HTTP.</summary>
public sealed class MerchantReviewApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Why = "Agreement signed on 20 December.";
    private const string Path = "/v1/review/merchants";

    private static readonly string[] Changes =
    [
        "activate", "suspend", "resume", $"business/{Guid.Empty}/approve", $"business/{Guid.Empty}/reject", $"business/{Guid.Empty}/revoke", "name", "tier",
        "terms", "invitation", "sign-in/remove", $"keys/{Guid.Empty}/revoke", "webhook/remove", "return-url/remove",
    ];

    [Fact]
    public async Task AReviewerOpensAMerchant_OnItsOwnTerms_AndTheGatewaysRulesFillInTheRest()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var id = NewId();

        using var response = await PostAsync(reviewer, Path, new
        {
            clientId = $" {id} ",
            name = "Globex Tea",
            fees = new { serviceFeeBasisPoints = 80, fixedFee = "3.00" },
            schedule = new { mode = "daily", cutOffUtc = "12:30" },
            reason = Why,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var opened = (await response.Content.ReadFromJsonAsync<ReviewMerchantResponse>())!;
        Assert.Equal((id, "Globex Tea", "Gateway", "Onboarding", "Standard"), (opened.ClientId, opened.Name, opened.KeptIn, opened.Status, opened.Tier));
        Assert.Equal(factory.Time.GetUtcNow(), opened.OpenedAt);
        Assert.Equal(new MerchantFeesResponse(80, "3.00", null), opened.OwnFees);
        Assert.Equal(new MerchantScheduleResponse("Daily", "12:30", null), opened.OwnSchedule);
        Assert.Equal((80, "3.00", "0.00", true), (opened.Pricing.ServiceFeeBasisPoints, opened.Pricing.FixedFee, opened.Pricing.MinimumFee, opened.Pricing.CustomTerms));
        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 0, CustomTerms: true), opened.SettlementSchedule);
        Assert.Empty(opened.Keys);
        var action = Assert.Single(opened.History);
        Assert.Equal((1, "Opened", TestReviewer.Username, Why), (action.Sequence, action.Action, action.Actor, action.Reason));
        Assert.Equal("Globex Tea. Fees: 0.80%, fixed fee ₹3.00. Payouts: daily, cut-off 12:30 UTC.", action.Detail);

        var read = await GetAsync(reviewer, id);
        Assert.Equal((opened.ClientId, opened.OwnFees, opened.OwnSchedule, opened.Pricing), (read.ClientId, read.OwnFees, read.OwnSchedule, read.Pricing));
        Assert.Equal(opened.History, read.History);
    }

    [Fact]
    public async Task TheList_HasTheMerchantsStaffOpened_NewestFirst_ThenTheOnesInTheSettings()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var earlier = await OpenAsync(reviewer);
        factory.Time.Advance(TimeSpan.FromSeconds(1));
        var later = await OpenAsync(reviewer);

        var list = (await reviewer.GetFromJsonAsync<List<MerchantSummaryResponse>>(new Uri(Path, UriKind.Relative)))!;

        var mine = list.Where(merchant => merchant.ClientId == earlier || merchant.ClientId == later).ToList();
        Assert.Equal([later, earlier], mine.Select(merchant => merchant.ClientId));
        Assert.All(mine, merchant => Assert.Equal(("Gateway", "Onboarding", "Standard"), (merchant.KeptIn, merchant.Status, merchant.Tier)));
        Assert.Equal(factory.Time.GetUtcNow(), mine[0].OpenedAt);
        Assert.Equal(
            [
                new MerchantSummaryResponse("client-a", "client-a", "Settings", "Active", "Standard", Business: null, OpenedAt: null),
                new MerchantSummaryResponse("client-b", "client-b", "Settings", "Active", "Standard", Business: null, OpenedAt: null),
            ],
            list.TakeLast(2));
        Assert.Equal(2, list.Count(merchant => merchant.KeptIn == "Settings"));
    }

    [Fact]
    public async Task EachStep_TakesEffectAtOnce_AndIsKeptWithWhoTookItAndWhy()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = kept.Client(factory);
        Assert.Equal("MERCHANT_NOT_ACTIVE", await QuoteAsync(merchant));
        await KeptMerchants.VerifyBusinessAsync(factory, kept);

        Assert.Equal("Active", (await ChangeAsync(reviewer, kept.Id, "activate", new { reason = "Papers seen." })).Status);
        Assert.Null(await QuoteAsync(merchant));
        Assert.Equal("MERCHANT_NOT_ONBOARDING", await RefusalAsync(reviewer, kept.Id, "activate", new { reason = Why }));
        Assert.Equal("MERCHANT_NOT_SUSPENDED", await RefusalAsync(reviewer, kept.Id, "resume", new { reason = Why }));

        Assert.Equal("Suspended", (await ChangeAsync(reviewer, kept.Id, "suspend", new { reason = "Complaints from customers." })).Status);
        Assert.Equal("MERCHANT_NOT_ACTIVE", await QuoteAsync(merchant));
        Assert.Equal("MERCHANT_NOT_ACTIVE", await RefusalAsync(reviewer, kept.Id, "suspend", new { reason = Why }));

        var resumed = await ChangeAsync(reviewer, kept.Id, "resume", new { reason = "Sorted out." });
        Assert.Null(await QuoteAsync(merchant));
        Assert.Equal(
            [("Opened", TestReviewer.Username, Why), ("KeyCreated", kept.Id, null), ("BusinessSent", kept.Id, null),
             ("Activated", TestReviewer.Username, "Papers seen."), ("Suspended", TestReviewer.Username, "Complaints from customers."), ("Resumed", TestReviewer.Username, "Sorted out.")],
            resumed.History.Select(action => (action.Action, action.Actor, action.Reason)));
    }

    [Fact]
    public async Task NameTierAndTerms_AreChanged_AndTheMerchantIsPricedOnThemFromThenOn()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = kept.Client(factory);

        Assert.Equal("Initech Books", (await ChangeAsync(reviewer, kept.Id, "name", new { name = " Initech Books ", reason = Why })).Name);
        Assert.Equal("Verified", (await ChangeAsync(reviewer, kept.Id, "tier", new { tier = "Verified", reason = Why })).Tier);
        var changed = await ChangeAsync(reviewer, kept.Id, "terms", new { fees = new { minimumFee = 25.5m }, schedule = new { mode = "Daily", delayDays = 1 }, reason = Why });

        Assert.Equal((new MerchantFeesResponse(null, null, "25.50"), new MerchantScheduleResponse("Daily", null, 1)), (changed.OwnFees, changed.OwnSchedule));
        var pricing = (await merchant.GetFromJsonAsync<PricingResponse>(new Uri("/v1/pricing", UriKind.Relative)))!;
        Assert.Equal((150, "25.50", true), (pricing.ServiceFeeBasisPoints, pricing.MinimumFee, pricing.CustomTerms)); // 1.5% is the gateway's
        Assert.Equal(pricing, changed.Pricing);
        Assert.Equal(changed.SettlementSchedule, await merchant.GetFromJsonAsync<SettlementScheduleResponse>(new Uri("/v1/settlement/schedule", UriKind.Relative)));

        // Two empty parts put it back on the gateway's rules.
        var standard = await ChangeAsync(reviewer, kept.Id, "terms", new { fees = new { }, schedule = new { }, reason = Why });
        Assert.False(standard.Pricing.CustomTerms);
        Assert.False(standard.SettlementSchedule.CustomTerms);
        Assert.Equal(
            [("Renamed", "Initech Books"), ("TierChanged", "Verified"),
             ("TermsChanged", "Fees: minimum fee ₹25.50. Payouts: daily, 1 day after the cut-off."),
             ("TermsChanged", "Fees: the gateway's. Payouts: the gateway's schedule.")],
            standard.History.Skip(4).Select(action => (action.Action, action.Detail)));
        Assert.All(standard.History.Skip(4), action => Assert.Equal((TestReviewer.Username, Why), (action.Actor, action.Reason)));
    }

    [Theory]
    [InlineData("""{"fees":{"serviceFeeBasisPoints":80},"reason":"Why."}""", "INVALID_REQUEST", "Send both fees and schedule")]
    [InlineData("""{"schedule":{},"reason":"Why."}""", "INVALID_REQUEST", "Send both fees and schedule")]
    [InlineData("""{"fees":{},"schedule":{"cutOff":"12:30"},"reason":"Why."}""", "INVALID_REQUEST", "schedule.cutOff")] // a misspelled field is not ignored
    [InlineData("""{"fees":{"percent":1},"schedule":{},"reason":"Why."}""", "INVALID_REQUEST", "fees.percent")]
    [InlineData("""{"fees":{"fixedFee":"three"},"schedule":{},"reason":"Why."}""", "INVALID_REQUEST", "fees.fixedFee")]
    [InlineData("""{"fees":{},"schedule":{},"because":"Why."}""", "INVALID_REQUEST", "because")]
    [InlineData("""{"fees":{},"schedule":{"mode":"weekly"},"reason":"Why."}""", "INVALID_REQUEST", "\"Immediate\", \"Daily\"")]
    [InlineData("""{"fees":{},"schedule":{"cutOffUtc":"25:00"},"reason":"Why."}""", "INVALID_MERCHANT_TERMS", "HH:mm")]
    [InlineData("""{"fees":{"serviceFeeBasisPoints":10000},"schedule":{"delayDays":31},"reason":"Why."}""", "INVALID_MERCHANT_TERMS", "DelayDays must be between 0 and 30")]
    [InlineData("""{"fees":{"serviceFeeBasisPoints":80},"schedule":{}}""", "REASON_REQUIRED", "needs a reason")]
    [InlineData("null", "INVALID_REQUEST", "needs a JSON body")]
    [InlineData("", "INVALID_REQUEST", "not valid JSON")]
    [InlineData("not json", "INVALID_REQUEST", "not valid JSON")]
    public async Task TermsThatCannotBeRead_AreRefused_WithWhatIsWrong_AndNothingChanges(string body, string code, string message)
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var id = await OpenAsync(reviewer);

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await reviewer.PostAsync(new Uri($"{Path}/{id}/terms", UriKind.Relative), content);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Single((await GetAsync(reviewer, id)).History);
    }

    [Theory]
    [InlineData("client-a", "Globex Tea", Why, "MERCHANT_ID_TAKEN")]                 // a merchant in the settings
    [InlineData(TestReviewer.Username, "Globex Tea", Why, "MERCHANT_ID_TAKEN")]
    [InlineData("owing", "Globex Tea", Why, "MERCHANT_ID_TAKEN")]                    // a list has that name
    [InlineData("Globex Tea", "Globex Tea", Why, "INVALID_MERCHANT_ID")]
    [InlineData(null, "Globex Tea", Why, "INVALID_MERCHANT_ID")]
    [InlineData("globex-refused", "", Why, "INVALID_MERCHANT_NAME")]
    [InlineData("globex-refused", "Globex Tea", " ", "REASON_REQUIRED")]
    public async Task AMerchantThatCannotBeOpened_IsRefused(string? id, string name, string reason, string code)
    {
        using var reviewer = await factory.SignInReviewerAsync();

        using var response = await PostAsync(reviewer, Path, new { clientId = id, name, reason });

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
    }

    [Fact]
    public async Task AnIdIsUsedOnce_AndAnUnknownFieldStopsTheOpening()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var id = await OpenAsync(reviewer);

        using var again = await PostAsync(reviewer, Path, new { clientId = id, name = "Another", reason = Why });
        using var misspelled = await PostAsync(reviewer, Path, new { clientId = NewId(), name = "Another", fee = new { fixedFee = 3 }, reason = Why });

        Assert.Equal("MERCHANT_ID_TAKEN", await DisputeFlows.CodeAsync(again));
        Assert.Equal("INVALID_REQUEST", await DisputeFlows.CodeAsync(misspelled));
    }

    [Fact]
    public async Task EveryChange_NeedsAReason()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var kept = await KeptMerchants.VerifiedAsync(factory);
        var active = await KeptMerchants.ActiveAsync(factory);
        var suspended = await KeptMerchants.ActiveAsync(factory);
        await KeptMerchants.SuspendAsync(factory, suspended);
        await ChangeAsync(reviewer, active.Id, "invitation", new { reason = Why }); // so that there is a link to take back

        foreach (var reason in new[] { null, " " })
        {
            (string Merchant, string Change, object Body)[] changes =
            [
                (kept.Id, "activate", new { reason }),
                (active.Id, "suspend", new { reason }),
                (suspended.Id, "resume", new { reason }),
                (kept.Id, "name", new { name = "Another", reason }),
                (kept.Id, "tier", new { tier = "Verified", reason }),
                (kept.Id, "terms", new { fees = new { fixedFee = 1 }, schedule = new { }, reason }),
                (kept.Id, "invitation", new { reason }),
                (active.Id, "sign-in/remove", new { reason }),
                (kept.Id, $"keys/{kept.KeyId}/revoke", new { reason }),
                (kept.Id, "webhook/remove", new { reason }),
                (kept.Id, "return-url/remove", new { reason }),
            ];
            foreach (var (merchant, change, body) in changes)
            {
                Assert.Equal((change, "REASON_REQUIRED"), (change, await RefusalAsync(reviewer, merchant, change, body)));
            }
        }

        Assert.Equal("INVALID_REQUEST", await RefusalAsync(reviewer, kept.Id, "tier", new { tier = "Gold", reason = Why }));
        Assert.Equal("INVALID_REQUEST", await RefusalAsync(reviewer, kept.Id, "tier", new { reason = Why }));
        Assert.Equal("INVALID_MERCHANT_NAME", await RefusalAsync(reviewer, kept.Id, "name", new { reason = Why }));
        Assert.Equal("INVALID_REQUEST", await RefusalAsync(reviewer, kept.Id, "name", new { name = "Another", reason = Why, tier = "Verified" })); // one thing at a time
        Assert.Equal("INVALID_REQUEST", await RefusalAsync(reviewer, kept.Id, "tier", new { tier = "Verified", reason = Why, name = "Another" }));
        Assert.Equal(["Opened", "KeyCreated", "BusinessSent"], (await GetAsync(reviewer, kept.Id)).History.Select(action => action.Action));
        Assert.Equal(("Active", "Suspended"), ((await GetAsync(reviewer, active.Id)).Status, (await GetAsync(reviewer, suspended.Id)).Status));
    }

    [Fact]
    public async Task AKey_IsToldByItsLastFourCharacters_AndStopsWorkingOnceStaffRevokeIt()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = kept.Client(factory);
        Assert.Null(await QuoteAsync(merchant));

        var text = await reviewer.GetStringAsync(new Uri($"{Path}/{kept.Id}", UriKind.Relative));
        var key = Assert.Single((await GetAsync(reviewer, kept.Id)).Keys);

        Assert.Equal((kept.KeyId, kept.Key[^4..], kept.Id), (key.KeyId, key.EndsWith, key.CreatedBy));
        Assert.NotNull(key.LastUsedAt);
        Assert.Null(key.RevokedAt);
        Assert.DoesNotContain(kept.Key[..^4], text, StringComparison.Ordinal);
        Assert.DoesNotContain(MerchantApiKeys.Hash(kept.Key), text, StringComparison.OrdinalIgnoreCase);

        var revoked = await ChangeAsync(reviewer, kept.Id, $"keys/{kept.KeyId}/revoke", new { reason = "Seen in a public repository." });

        Assert.Equal((factory.Time.GetUtcNow(), TestReviewer.Username), (Assert.Single(revoked.Keys).RevokedAt!.Value, revoked.Keys[0].RevokedBy));
        Assert.Equal(("KeyRevoked", "Seen in a public repository."), (revoked.History[^1].Action, revoked.History[^1].Reason));
        using var refused = await merchant.GetAsync(new Uri("/v1/pricing", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(revoked.History.Count, (await ChangeAsync(reviewer, kept.Id, $"keys/{kept.KeyId}/revoke", new { reason = "Again." })).History.Count);
    }

    [Fact]
    public async Task AMerchantInTheSettings_IsShown_ButNotChangedHere()
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:ApiKeys:Clients:0:DisplayName", "Acme Books");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "2");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:SettlementSchedule:Mode", "Daily");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://acme.example/hooks/only-we-know");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", new string('s', 32));
            builder.UseSetting("Gateway:ApiKeys:Clients:0:CheckoutReturnUrl", "https://acme.example/thanks");
            builder.UseSetting("Gateway:Risk:VerifiedMerchants", "client-a");
        });
        using var reviewer = await host.SignInReviewerAsync();

        var shown = await GetAsync(reviewer, "client-a");

        Assert.Equal(("client-a", "Acme Books", "Settings", "Active", "Verified"), (shown.ClientId, shown.Name, shown.KeptIn, shown.Status, shown.Tier));
        Assert.Equal((new MerchantFeesResponse(null, "2.00", null), "2.00"), (shown.OwnFees, shown.Pricing.FixedFee));
        Assert.Equal((new MerchantScheduleResponse("Daily", null, null), "Daily"), (shown.OwnSchedule, shown.SettlementSchedule.Mode));
        Assert.Null(shown.OpenedAt);
        Assert.Null(shown.Business);
        Assert.Equal((new ReviewMerchantWebhookResponse("https://acme.example", null, null), "https://acme.example/thanks"), (shown.Webhook, shown.ReturnUrl));
        Assert.Equal((null, null), ((await GetAsync(reviewer, "client-b")).Webhook, (await GetAsync(reviewer, "client-b")).ReturnUrl));
        Assert.Empty(shown.Keys);
        Assert.Empty(shown.History);
        foreach (var change in Changes)
        {
            Assert.Equal((change, "MERCHANT_KEPT_IN_SETTINGS"), (change, await RefusalAsync(reviewer, "client-a", change, BodyOf(change))));
        }
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("%20")]
    [InlineData("Client-A")] // an ID is matched exactly
    public async Task AnUnknownMerchantOrKey_IsNotFound(string id)
    {
        using var reviewer = await factory.SignInReviewerAsync();

        using var read = await reviewer.GetAsync(new Uri($"{Path}/{id}", UriKind.Relative));
        Assert.Equal((HttpStatusCode.NotFound, "MERCHANT_NOT_FOUND"), (read.StatusCode, await DisputeFlows.CodeAsync(read)));
        foreach (var change in Changes)
        {
            using var response = await PostAsync(reviewer, $"{Path}/{id}/{change}", BodyOf(change));
            Assert.Equal((change, HttpStatusCode.NotFound, "MERCHANT_NOT_FOUND"), (change, response.StatusCode, await DisputeFlows.CodeAsync(response)));
        }

        var known = await OpenAsync(reviewer);
        using var noKey = await PostAsync(reviewer, $"{Path}/{known}/keys/{Guid.NewGuid()}/revoke", new { reason = Why });
        Assert.Equal((HttpStatusCode.NotFound, "API_KEY_NOT_FOUND"), (noKey.StatusCode, await DisputeFlows.CodeAsync(noKey)));
    }

    [Fact]
    public async Task OnlyReviewers_SeeOrChangeMerchants()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var itself = kept.Client(factory);
        using var other = factory.CreateClientFor(GatewayApiFactory.ClientAKey);
        using var stranger = factory.CreateClient();

        foreach (var (caller, expected) in new[] { (itself, HttpStatusCode.Forbidden), (other, HttpStatusCode.Forbidden), (stranger, HttpStatusCode.Unauthorized) })
        {
            foreach (var path in new[] { Path, $"{Path}/{kept.Id}" })
            {
                using var read = await caller.GetAsync(new Uri(path, UriKind.Relative));
                Assert.Equal((path, expected), (path, read.StatusCode));
            }

            foreach (var path in Changes.Select(change => $"{Path}/{kept.Id}/{change}").Append(Path))
            {
                using var change = await PostAsync(caller, path, new { reason = Why });
                Assert.Equal((path, expected), (path, change.StatusCode));
            }
        }

        using var reviewer = await factory.SignInReviewerAsync();
        Assert.Equal("Onboarding", (await GetAsync(reviewer, kept.Id)).Status);
    }

    private static string NewId() => $"kept-{Guid.NewGuid():N}";

    /// <summary>A request that would change a merchant the reviewer may change.</summary>
    private static object BodyOf(string change) => change switch
    {
        "name" => new { name = "Another", reason = Why },
        "tier" => new { tier = "Verified", reason = Why },
        "terms" => new { fees = new { fixedFee = 1 }, schedule = new { }, reason = Why },
        _ => new { reason = Why },
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body) =>
        client.PostAsJsonAsync(new Uri(path, UriKind.Relative), body);

    private static async Task<string> OpenAsync(HttpClient reviewer)
    {
        var id = NewId();
        using var response = await PostAsync(reviewer, Path, new { clientId = id, name = "Globex Tea", reason = Why });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return id;
    }

    private static async Task<ReviewMerchantResponse> GetAsync(HttpClient reviewer, string id) =>
        (await reviewer.GetFromJsonAsync<ReviewMerchantResponse>(new Uri($"{Path}/{id}", UriKind.Relative)))!;

    private static Task<ReviewMerchantResponse> ChangeAsync(HttpClient reviewer, string id, string change, object body) =>
        ApiFlows.PostAsync<ReviewMerchantResponse>(reviewer, $"{Path}/{id}/{change}", body);

    private static async Task<string> RefusalAsync(HttpClient reviewer, string id, string change, object body)
    {
        using var response = await PostAsync(reviewer, $"{Path}/{id}/{change}", body);
        Assert.Equal((change, HttpStatusCode.UnprocessableEntity), (change, response.StatusCode));
        return await DisputeFlows.CodeAsync(response);
    }

    /// <summary>The code a request for a price is refused with; null when it gets one.</summary>
    private static async Task<string?> QuoteAsync(HttpClient merchant)
    {
        using var response = await PostAsync(merchant, "/v1/quotes", new { sourceCurrency = "INR", sourceAmount = "10000.00", destinationAsset = "USDC@ethereum" });
        return response.IsSuccessStatusCode ? null : await DisputeFlows.CodeAsync(response);
    }
}
