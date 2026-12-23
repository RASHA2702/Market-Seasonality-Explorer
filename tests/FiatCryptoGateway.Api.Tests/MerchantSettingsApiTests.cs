using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant that has signed in makes its API keys, and says where its notifications go and its customers return to, over HTTP.</summary>
public sealed class MerchantSettingsApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Account = "/v1/account";
    private const string Keys = "/v1/account/keys";
    private const string Webhook = "/v1/account/webhook";
    private const string WebhookSecret = "/v1/account/webhook/secret";
    private const string ReturnUrl = "/v1/account/return-url";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task AKeyTheMerchantMakes_IsShownOnce_AndTakesPayments()
    {
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        var now = factory.Time.GetUtcNow();

        using var making = await SendAsync(merchant, HttpMethod.Post, Keys, new { label = "Website" });

        Assert.Equal((HttpStatusCode.Created, "no-store"), (making.StatusCode, making.Headers.CacheControl!.ToString()));
        var made = (await making.Content.ReadFromJsonAsync<CreatedMerchantKeyResponse>())!;
        Assert.Matches("^gwk_test_[A-Za-z0-9_-]{43}$", made.ApiKey);
        Assert.Equal(new MerchantKeyResponse(made.Key.KeyId, made.ApiKey[^4..], "Website", now, LastUsedAt: null, RevokedAt: null, RevokedBy: null), made.Key);

        using var system = factory.CreateClientFor(made.ApiKey);
        Assert.Equal("AwaitingFiatPayment", (await ApiFlows.CreateOrderAsync(system, wallet: kept.Wallet)).Status);

        var listed = await ListKeysAsync(merchant);
        Assert.Equal([(kept.KeyId, null), (made.Key.KeyId, now)], listed.Select(key => (key.KeyId, key.LastUsedAt)));
        Assert.DoesNotContain(made.ApiKey[..^4], await merchant.GetStringAsync(Keys), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARevokedKey_StopsWorkingAtOnce_AndStaysInTheList_WithWhoRevokedIt()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var system = kept.Client(factory);
        var second = await ApiFlows.PostAsync<CreatedMerchantKeyResponse>(merchant, Keys, new { });
        await KeptMerchants.Registry(factory).RevokeKeyByReviewerAsync(kept.Id, second.Key.KeyId, TestReviewer.Username, "Seen in a public place.", None);

        var revoked = await ApiFlows.PostAsync<MerchantKeyResponse>(merchant, $"{Keys}/{kept.KeyId}/revoke", new { });

        Assert.Equal((factory.Time.GetUtcNow(), "Merchant"), (revoked.RevokedAt!.Value, revoked.RevokedBy));
        using var refused = await system.GetAsync(new Uri("/v1/pricing", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(revoked, await ApiFlows.PostAsync<MerchantKeyResponse>(merchant, $"{Keys}/{kept.KeyId}/revoke", new { }));
        Assert.Equal(["Merchant", "Gateway"], (await ListKeysAsync(merchant)).Select(key => key.RevokedBy));
        var text = await merchant.GetStringAsync(Keys);
        Assert.DoesNotContain(TestReviewer.Username, text, StringComparison.Ordinal); // who on the staff, and why, is not for the merchant
        Assert.DoesNotContain("public place", text, StringComparison.Ordinal);

        foreach (var other in new[] { Guid.NewGuid(), (await KeptMerchants.OpenAsync(factory)).KeyId }) // nobody's, and another merchant's
        {
            using var response = await SendAsync(merchant, HttpMethod.Post, $"{Keys}/{other}/revoke", new { });
            Assert.Equal((HttpStatusCode.NotFound, "API_KEY_NOT_FOUND"), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
        }
    }

    [Fact]
    public async Task Notifications_GoWhereTheMerchantSays_SignedWithTheSecretItWasShownOnce()
    {
        var sender = new RecordingWebhookSender();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender)));
        var kept = await KeptMerchants.ActiveAsync(host);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(host, kept);
        using var system = kept.Client(host);
        var now = factory.Time.GetUtcNow();
        Assert.Empty(await NotificationsAsync());

        using var setting = await SendAsync(merchant, HttpMethod.Put, Webhook, new { url = "https://Shop.example.com/hooks?token=abc" });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (setting.StatusCode, setting.Headers.CacheControl!.ToString()));
        var set = (await setting.Content.ReadFromJsonAsync<MerchantWebhookSetResponse>())!;
        Assert.Equal(new MerchantWebhookResponse("https://shop.example.com/hooks?token=abc", now, now), set.Webhook);
        Assert.Matches("^gws_test_[A-Za-z0-9_-]{43}$", set.Secret);
        await AssertNotifiedAsync("https://shop.example.com/hooks?token=abc", set.Secret!);
        Assert.Equal(set.Webhook, (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Webhook);
        Assert.DoesNotContain(set.Secret!, await merchant.GetStringAsync(Account), StringComparison.Ordinal);

        var moved = await PutAsync<MerchantWebhookSetResponse>(merchant, Webhook, new { url = "https://new.example.com/hooks" });
        Assert.Null(moved.Secret); // the one the merchant has goes on
        await AssertNotifiedAsync("https://new.example.com/hooks", set.Secret!);

        var renewed = await ApiFlows.PostAsync<MerchantWebhookSetResponse>(merchant, WebhookSecret, new { });
        Assert.NotEqual(set.Secret, renewed.Secret);
        Assert.Equal("https://new.example.com/hooks", renewed.Webhook.Url);
        await AssertNotifiedAsync("https://new.example.com/hooks", renewed.Secret!);

        using var removing = await SendAsync(merchant, HttpMethod.Delete, Webhook);
        Assert.Equal(HttpStatusCode.NoContent, removing.StatusCode);
        Assert.Empty(await NotificationsAsync());
        Assert.Null((await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Webhook);

        async Task AssertNotifiedAsync(string url, string secret)
        {
            var sent = await NotificationsAsync();
            Assert.NotEmpty(sent);
            Assert.All(sent, notification =>
            {
                Assert.Equal((new Uri(url), true), (notification.Url, notification.OnTheInternetOnly));
                Assert.True(WebhookSignature.Verify(secret, notification.Signature, notification.Body, now, TimeSpan.FromMinutes(5)));
            });
        }

        // What is sent for one more order.
        async Task<IReadOnlyList<(Uri Url, Guid EventId, string Body, string Signature, bool OnTheInternetOnly)>> NotificationsAsync()
        {
            var before = sender.Sent.Count;
            await ApiFlows.CreateOrderAsync(system, wallet: kept.Wallet);
            var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
            while (await dispatcher.DispatchDueAsync(None) > 0)
            {
            }

            return [.. sender.Sent.Skip(before)];
        }
    }

    [Fact]
    public async Task Customers_AreSentBackToWhereTheMerchantSays()
    {
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var system = kept.Client(factory);
        using var customer = CheckoutHosts.Browser(factory);
        var order = await ApiFlows.CreateOrderAsync(system, wallet: kept.Wallet);
        var checkout = order.CheckoutUrl!.AbsolutePath;
        Assert.DoesNotContain("return to Globex Tea", await customer.GetStringAsync(checkout), StringComparison.Ordinal);

        var set = await PutAsync<MerchantReturnUrlResponse>(merchant, ReturnUrl, new { url = "https://Shop.example.com/thanks?from=pay" });

        Assert.Equal("https://shop.example.com/thanks?from=pay", set.ReturnUrl);
        Assert.Equal(set.ReturnUrl, (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.ReturnUrl);
        Assert.Contains(
            $"href=\"https://shop.example.com/thanks?from=pay&amp;order={order.OrderId}\">Cancel and return to Globex Tea</a>",
            await customer.GetStringAsync(checkout),
            StringComparison.Ordinal);

        using var removing = await SendAsync(merchant, HttpMethod.Delete, ReturnUrl);
        Assert.Equal(HttpStatusCode.NoContent, removing.StatusCode);
        Assert.Null((await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.ReturnUrl);
        Assert.DoesNotContain("return to Globex Tea", await customer.GetStringAsync(checkout), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatCannotBeSet_IsRefused_AndChangesNothing()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);

        foreach (var path in new[] { Webhook, ReturnUrl })
        {
            foreach (var url in new[] { null, "", "shop.example.com", "http://shop.example.com/", "https://localhost/", "https://127.0.0.1/", "https://10.0.0.8:8443/", "https://a:b@shop.example.com/" })
            {
                Assert.Equal((url, "INVALID_URL"), (url, await RefusalAsync(merchant, HttpMethod.Put, path, new { url })));
            }

            Assert.Equal("INVALID_REQUEST", await RefusalAsync(merchant, HttpMethod.Put, path, new { address = "https://shop.example.com/" }));
        }

        Assert.Equal("NO_WEBHOOK", await RefusalAsync(merchant, HttpMethod.Post, WebhookSecret, new { }));
        Assert.Equal("INVALID_REQUEST", await RefusalAsync(merchant, HttpMethod.Post, Keys, new { label = "two\nlines" }));
        Assert.Equal("INVALID_REQUEST", await RefusalAsync(merchant, HttpMethod.Post, Keys, new { name = "Website" }));
        Assert.Equal(["Opened", "KeyCreated", "Invited", "SignInSet"], await HistoryAsync(kept));

        for (var key = 0; key < 4; key++)
        {
            await ApiFlows.PostAsync<CreatedMerchantKeyResponse>(merchant, Keys, new { });
        }

        Assert.Equal("TOO_MANY_API_KEYS", await RefusalAsync(merchant, HttpMethod.Post, Keys, new { }));
    }

    [Fact]
    public async Task ASuspendedMerchant_OnlyTakesThingsAway()
    {
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        var before = await PutAsync<MerchantWebhookSetResponse>(merchant, Webhook, new { url = "https://shop.example.com/hooks" });
        await PutAsync<MerchantReturnUrlResponse>(merchant, ReturnUrl, new { url = "https://shop.example.com/thanks" });
        await KeptMerchants.SuspendAsync(factory, kept);

        Assert.Equal("MERCHANT_SUSPENDED", await RefusalAsync(merchant, HttpMethod.Post, Keys, new { }));
        Assert.Equal("MERCHANT_SUSPENDED", await RefusalAsync(merchant, HttpMethod.Put, Webhook, new { url = "https://elsewhere.example.com/" }));
        Assert.Equal("MERCHANT_SUSPENDED", await RefusalAsync(merchant, HttpMethod.Put, ReturnUrl, new { url = "https://elsewhere.example.com/" }));

        Assert.NotEqual(before.Secret, (await ApiFlows.PostAsync<MerchantWebhookSetResponse>(merchant, WebhookSecret, new { })).Secret);
        Assert.Equal("Merchant", (await ApiFlows.PostAsync<MerchantKeyResponse>(merchant, $"{Keys}/{kept.KeyId}/revoke", new { })).RevokedBy);
        foreach (var path in new[] { Webhook, ReturnUrl })
        {
            using var removing = await SendAsync(merchant, HttpMethod.Delete, path);
            Assert.Equal((path, HttpStatusCode.NoContent), (path, removing.StatusCode));
        }
    }

    [Fact]
    public async Task OnlyWhoeverSignedInForTheMerchant_ComesHere()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var system = kept.Client(factory);
        using var reviewer = await factory.SignInReviewerAsync();
        using var stranger = factory.CreateClient();

        foreach (var (who, caller, expected) in new[]
        {
            ("system", system, HttpStatusCode.Forbidden), // a key that got out must not make others, nor move the notifications
            ("reviewer", reviewer, HttpStatusCode.Forbidden),
            ("stranger", stranger, HttpStatusCode.Unauthorized),
        })
        {
            foreach (var (method, path) in new[]
            {
                (HttpMethod.Post, "/v1/account/business"),
                (HttpMethod.Get, Keys), (HttpMethod.Post, Keys), (HttpMethod.Post, $"{Keys}/{kept.KeyId}/revoke"),
                (HttpMethod.Put, Webhook), (HttpMethod.Delete, Webhook), (HttpMethod.Post, WebhookSecret),
                (HttpMethod.Put, ReturnUrl), (HttpMethod.Delete, ReturnUrl),
            })
            {
                using var response = await SendAsync(caller, method, path, new { url = "https://shop.example.com/" });
                Assert.Equal((who, method, path, expected), (who, method, path, response.StatusCode));
            }
        }

        Assert.Equal(["Opened", "KeyCreated"], await HistoryAsync(kept));
    }

    [Fact]
    public async Task AReviewer_SeesTheSiteAndNotTheRest_AndCanTakeBothAway()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var reviewer = await factory.SignInReviewerAsync();
        var now = factory.Time.GetUtcNow();
        var set = await PutAsync<MerchantWebhookSetResponse>(merchant, Webhook, new { url = "https://shop.example.com:8443/hooks/only-we-know?token=x" });
        await PutAsync<MerchantReturnUrlResponse>(merchant, ReturnUrl, new { url = "https://shop.example.com/thanks" });
        var path = $"/v1/review/merchants/{kept.Id}";

        var shown = (await reviewer.GetFromJsonAsync<ReviewMerchantResponse>(path))!;

        Assert.Equal(new ReviewMerchantWebhookResponse("https://shop.example.com:8443", now, now), shown.Webhook);
        Assert.Equal("https://shop.example.com/thanks", shown.ReturnUrl);
        var text = await reviewer.GetStringAsync(path);
        Assert.DoesNotContain("only-we-know", text, StringComparison.Ordinal);
        Assert.DoesNotContain(set.Secret!, text, StringComparison.Ordinal);

        var stopped = await ApiFlows.PostAsync<ReviewMerchantResponse>(reviewer, $"{path}/webhook/remove", new { reason = "Not the merchant's site." });
        Assert.Null(stopped.Webhook);
        Assert.Equal(
            ("WebhookRemoved", TestReviewer.Username, "Not the merchant's site.", "https://shop.example.com:8443"),
            (stopped.History[^1].Action, stopped.History[^1].Actor, stopped.History[^1].Reason, stopped.History[^1].Detail));

        var cut = await ApiFlows.PostAsync<ReviewMerchantResponse>(reviewer, $"{path}/return-url/remove", new { reason = "Leads somewhere else." });
        Assert.Null(cut.ReturnUrl);
        Assert.Equal(
            ("ReturnUrlRemoved", TestReviewer.Username, "Leads somewhere else.", "https://shop.example.com/thanks"),
            (cut.History[^1].Action, cut.History[^1].Actor, cut.History[^1].Reason, cut.History[^1].Detail));
        var own = (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!;
        Assert.Equal((null, null), (own.Webhook, own.ReturnUrl));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        return await client.SendAsync(request);
    }

    private static async Task<T> PutAsync<T>(HttpClient client, string path, object body)
    {
        using var response = await SendAsync(client, HttpMethod.Put, path, body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<string> RefusalAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var response = await SendAsync(client, method, path, body);
        Assert.Equal((path, HttpStatusCode.UnprocessableEntity), (path, response.StatusCode));
        return await DisputeFlows.CodeAsync(response);
    }

    private static async Task<List<MerchantKeyResponse>> ListKeysAsync(HttpClient merchant) =>
        (await merchant.GetFromJsonAsync<List<MerchantKeyResponse>>(new Uri(Keys, UriKind.Relative)))!;

    private async Task<IEnumerable<string>> HistoryAsync(KeptMerchant merchant) =>
        (await KeptMerchants.Registry(factory).GetAsync(merchant.Id, None)).History.Select(action => action.Kind.ToString());
}
