using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant sets up its sign-in with the link a reviewer made, and signs in, over HTTP.</summary>
public sealed class MerchantAccessApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Why = "Agreement signed on 20 December.";
    private const string Password = KeptMerchantSignIns.Password;
    private const string SignIn = "/v1/account/sign-in";
    private static readonly Uri Account = new("/v1/account", UriKind.Relative);

    [Fact]
    public async Task AReviewerMakesALink_WithWhichTheMerchantSetsUpItsSignIn_AndSeesItsAccount()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var kept = await KeptMerchants.OpenAsync(
            factory, new MerchantFeeTerms(80, 3m), new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(12, 30)));
        var now = factory.Time.GetUtcNow();

        using var inviting = await PostAsync(reviewer, $"/v1/review/merchants/{kept.Id}/invitation", new { reason = Why });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (inviting.StatusCode, inviting.Headers.CacheControl!.ToString()));
        var invited = (await inviting.Content.ReadFromJsonAsync<InviteMerchantResponse>())!;
        Assert.StartsWith("http://127.0.0.1:5080/merchant#invitation=mci_", invited.Link.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal(new ReviewMerchantInvitationResponse(now, TestReviewer.Username, now.AddDays(7)), invited.Merchant.Invitation);
        Assert.Null(invited.Merchant.SignInSetAt);
        var link = KeptMerchantSignIns.TokenIn(invited.Link);
        Assert.DoesNotContain(link, await reviewer.GetStringAsync(new Uri($"/v1/review/merchants/{kept.Id}", UriKind.Relative)), StringComparison.Ordinal);

        using var browser = factory.CreateClient();
        using var opening = await PostAsync(browser, "/v1/account/invitation", new { invitation = link });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (opening.StatusCode, opening.Headers.CacheControl!.ToString()));
        var opened = (await opening.Content.ReadFromJsonAsync<MerchantInvitationResponse>())!;
        Assert.Equal((kept.Id, KeptMerchant.Name, now.AddDays(7), false), (opened.ClientId, opened.Name, opened.ExpiresAt, opened.ReplacesSignIn));
        Assert.StartsWith($"otpauth://totp/Gateway%20sandbox:{kept.Id}?secret={opened.AuthenticatorKey}&", opened.AuthenticatorLink, StringComparison.Ordinal);
        Assert.Equal(QrCodeResponse.For(opened.AuthenticatorLink), opened.AuthenticatorQrCode);

        using var accepting = await PostAsync(browser, "/v1/account/invitation/accept", new
        {
            invitation = link,
            password = Password,
            authenticatorKey = opened.AuthenticatorKey,
            code = CodeFor(opened.AuthenticatorKey),
        });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (accepting.StatusCode, accepting.Headers.CacheControl!.ToString()));
        var accepted = (await accepting.Content.ReadFromJsonAsync<MerchantSignInResponse>())!;
        Assert.Equal(
            (new SignedInMerchantResponse(kept.Id, KeptMerchant.Name), now.AddHours(12), 30, (DateTimeOffset?)null, new FailedSignInsResponse(0, 0)),
            (accepted.Merchant, accepted.ExpiresAt, accepted.IdleMinutes, accepted.PreviousSignInAt, accepted.FailedSincePrevious));

        using var merchant = Client(accepted.Token);
        using var account = await merchant.GetAsync(Account);
        Assert.Equal((HttpStatusCode.OK, "no-store"), (account.StatusCode, account.Headers.CacheControl!.ToString()));
        var own = (await account.Content.ReadFromJsonAsync<OwnMerchantResponse>())!;
        Assert.Equal((kept.Id, KeptMerchant.Name, "Onboarding", "Standard", now), (own.ClientId, own.Name, own.Status, own.Tier, own.OpenedAt));
        Assert.Equal((80, "3.00", true), (own.Pricing.ServiceFeeBasisPoints, own.Pricing.FixedFee, own.Pricing.CustomTerms));
        Assert.Equal(new SettlementScheduleResponse("Daily", "12:30", 0, CustomTerms: true), own.SettlementSchedule);
        var shown = (await reviewer.GetFromJsonAsync<ReviewMerchantResponse>(new Uri($"/v1/review/merchants/{kept.Id}", UriKind.Relative)))!;
        Assert.Equal((now, (ReviewMerchantInvitationResponse?)null), (shown.SignInSetAt, shown.Invitation));

        using var signOut = await merchant.PostAsync(new Uri("/v1/account/sign-out", UriKind.Relative), content: null);
        Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
        using var afterwards = await merchant.GetAsync(Account);
        Assert.Equal(HttpStatusCode.Unauthorized, afterwards.StatusCode);
    }

    [Fact]
    public async Task SigningInAgain_TellsTheMerchantWhatHappenedMeanwhile()
    {
        var (kept, key) = await SignedUpAsync();
        var before = factory.Time.GetUtcNow();
        NextCode();
        using var browser = factory.CreateClient();
        foreach (var attempt in new object[]
        {
            new { clientId = kept.Id, password = "not the password at all", code = CodeFor(key) },
            new { clientId = kept.Id, password = "another wrong one", code = "000000" },
            new { clientId = kept.Id, password = Password, code = "000000" },
        })
        {
            using var failed = await PostAsync(browser, SignIn, attempt);
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        using var response = await PostAsync(browser, SignIn, new { clientId = kept.Id.ToUpperInvariant(), password = Password, code = CodeFor(key) });

        Assert.Equal((HttpStatusCode.OK, "no-store"), (response.StatusCode, response.Headers.CacheControl!.ToString()));
        var signIn = (await response.Content.ReadFromJsonAsync<MerchantSignInResponse>())!;
        Assert.Equal((before, new FailedSignInsResponse(1, 2), 30), (signIn.PreviousSignInAt, signIn.FailedSincePrevious, signIn.IdleMinutes));
    }

    [Fact]
    public async Task AFailedSignIn_SaysTheSame_WhateverWasWrong()
    {
        var (kept, key) = await SignedUpAsync();
        var withoutSignIn = await KeptMerchants.OpenAsync(factory);
        NextCode();
        using var browser = factory.CreateClient();

        var answers = new List<string>();
        foreach (var attempt in new object[]
        {
            new { clientId = kept.Id, password = "not the password at all", code = CodeFor(key) },
            new { clientId = kept.Id, password = Password, code = "000000" },
            new { clientId = withoutSignIn.Id, password = Password, code = CodeFor(key) },
            new { clientId = "client-a", password = Password, code = CodeFor(key) },
            new { clientId = "nobody", password = Password, code = CodeFor(key) },
            new { },
        })
        {
            using var response = await PostAsync(browser, SignIn, attempt);
            Assert.Equal((HttpStatusCode.Unauthorized, "no-store"), (response.StatusCode, response.Headers.CacheControl!.ToString()));
            answers.Add(await response.Content.ReadAsStringAsync());
        }

        Assert.Contains("SIGN_IN_FAILED", Assert.Single(answers.Distinct()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APersonAndAnApiKey_CannotDoEachOthersWork()
    {
        var (kept, key) = await SignedUpAsync();
        NextCode();
        using var person = await SignedInAsync(kept.Id, key);
        using var system = kept.Client(factory);
        using var reviewer = await factory.SignInReviewerAsync();
        using var stranger = factory.CreateClient();
        using var madeUp = Client(MerchantAccessService.TokenPrefix + new string('A', 43));

        foreach (var (who, caller, onTheAccount, onPayments, onReview) in new[]
        {
            ("person", person, HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden),
            ("system", system, HttpStatusCode.Forbidden, HttpStatusCode.OK, HttpStatusCode.Forbidden),
            ("reviewer", reviewer, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK),
            ("stranger", stranger, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),
            ("made up", madeUp, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),
        })
        {
            using var account = await caller.GetAsync(Account);
            using var balance = await caller.GetAsync(new Uri("/v1/balance", UriKind.Relative));
            using var review = await caller.GetAsync(new Uri("/v1/review/merchants", UriKind.Relative));
            Assert.Equal((who, onTheAccount, onPayments, onReview), (who, account.StatusCode, balance.StatusCode, review.StatusCode));
        }

        using var signOut = await system.PostAsync(new Uri("/v1/account/sign-out", UriKind.Relative), content: null);
        Assert.Equal(HttpStatusCode.Forbidden, signOut.StatusCode);
    }

    [Fact]
    public async Task ASuspendedMerchant_SignsIn_AndSeesThatItIs()
    {
        var (kept, key) = await SignedUpAsync();
        await KeptMerchants.VerifyBusinessAsync(factory, kept);
        await KeptMerchants.Registry(factory).ActivateAsync(kept.Id, TestReviewer.Username, Why, CancellationToken.None);
        await KeptMerchants.SuspendAsync(factory, kept);
        NextCode();

        using var merchant = await SignedInAsync(kept.Id, key);

        Assert.Equal("Suspended", (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Status);
    }

    [Fact]
    public async Task AReviewerTakesTheSignInAway_AndTheMerchantIsOutAtOnce()
    {
        using var reviewer = await factory.SignInReviewerAsync();
        var (kept, key) = await SignedUpAsync();
        NextCode();
        using var merchant = await SignedInAsync(kept.Id, key);
        var removing = $"/v1/review/merchants/{kept.Id}/sign-in/remove";

        var shown = await ApiFlows.PostAsync<ReviewMerchantResponse>(reviewer, removing, new { reason = "Left the company." });

        Assert.Null(shown.SignInSetAt);
        Assert.Equal(("SignInRemoved", TestReviewer.Username, "Left the company."), (shown.History[^1].Action, shown.History[^1].Actor, shown.History[^1].Reason));
        using var afterwards = await merchant.GetAsync(Account);
        Assert.Equal(HttpStatusCode.Unauthorized, afterwards.StatusCode);
        using var again = await PostAsync(reviewer, removing, new { reason = Why });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "NO_MERCHANT_SIGN_IN"), (again.StatusCode, await DisputeFlows.CodeAsync(again)));
        using var system = kept.Client(factory);
        using var balance = await system.GetAsync(new Uri("/v1/balance", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, balance.StatusCode); // its API keys go on working
    }

    [Theory]
    [InlineData("invitation")]
    [InlineData("invitation/accept")]
    public async Task ALinkThatDoesNotWork_IsRefused(string path)
    {
        using var browser = factory.CreateClient();
        foreach (var body in new object[] { new { invitation = "mci_" + new string('A', 43) }, new { } })
        {
            using var response = await PostAsync(browser, $"/v1/account/{path}", body);
            Assert.Equal(
                (HttpStatusCode.UnprocessableEntity, "no-store", "INVITATION_NOT_VALID"),
                (response.StatusCode, response.Headers.CacheControl!.ToString(), await DisputeFlows.CodeAsync(response)));
        }
    }

    [Fact]
    public async Task Attempts_AreLimitedPerAddress_AndReviewersAreNotHeldUpByThem()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:MerchantSignIn:SignInAttemptsPerMinute", "3"));
        using var browser = host.CreateClient();
        var wrong = new { clientId = "nobody", password = Password, code = "000000" };

        using var signIn = await PostAsync(browser, SignIn, wrong);
        using var opening = await PostAsync(browser, "/v1/account/invitation", new { });
        using var accepting = await PostAsync(browser, "/v1/account/invitation/accept", new { });
        using var oneMore = await PostAsync(browser, SignIn, wrong);

        Assert.Equal(
            [HttpStatusCode.Unauthorized, HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity, HttpStatusCode.TooManyRequests],
            new[] { signIn.StatusCode, opening.StatusCode, accepting.StatusCode, oneMore.StatusCode });
        Assert.Equal(("60", "TOO_MANY_ATTEMPTS"), (oneMore.Headers.GetValues("Retry-After").Single(), await DisputeFlows.CodeAsync(oneMore)));
        using var reviewer = await host.SignInReviewerAsync();
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync(new Uri("/v1/review/queue", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task OnlyAFewPasswords_AreCheckedAtOnce_TheNextWait_AndTheRestAreSentAway()
    {
        using var checks = new PublicPasswordChecks(atOnce: 1, waiting: 1);
        await using var services = new ServiceCollection().AddSingleton(checks).BuildServiceProvider();
        var beingChecked = new TaskCompletionSource<object?>();

        var first = PublicPasswordChecks.TakeTurnsAsync(Request(services), _ => new ValueTask<object?>(beingChecked.Task)).AsTask();
        var second = PublicPasswordChecks.TakeTurnsAsync(Request(services), _ => ValueTask.FromResult<object?>("the second")).AsTask();
        var third = Request(services);
        var refused = await PublicPasswordChecks.TakeTurnsAsync(third, _ => throw new InvalidOperationException("It was not its turn."));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refused).StatusCode);
        Assert.Equal("SIGN_IN_BUSY", Assert.IsType<ErrorResponse>(Assert.IsAssignableFrom<IValueHttpResult>(refused).Value).Error.Code);
        Assert.Equal("10", third.HttpContext.Response.Headers.RetryAfter);
        Assert.False(first.IsCompleted || second.IsCompleted);

        beingChecked.SetResult("the first");
        Assert.Equal(["the first", "the second"], await Task.WhenAll(first, second));
    }

    [Fact]
    public async Task HalfTheProcessors_CheckPasswords_AndSixteenMoreWait()
    {
        using var host = Host(_ => { }); // its own, so that nobody else is taking turns
        var beingChecked = new TaskCompletionSource<object?>();
        var atOnce = Math.Max(1, Environment.ProcessorCount / 2);
        var begun = 0;

        var requests = Enumerable.Range(0, atOnce + 16 + 1)
            .Select(_ => PublicPasswordChecks.TakeTurnsAsync(
                Request(host.Services),
                _ =>
                {
                    Interlocked.Increment(ref begun);
                    return new ValueTask<object?>(beingChecked.Task);
                }).AsTask())
            .ToList();

        Assert.Equal(atOnce, begun);
        var refused = await Assert.Single(requests, request => request.IsCompleted);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refused).StatusCode);

        beingChecked.SetResult(null);
        await Task.WhenAll(requests);
        Assert.Equal(atOnce + 16, begun);
    }

    [Fact]
    public async Task TheMerchantsSignIn_TakesTurns_AndTheReviewersDoesNot()
    {
        using var host = Host(services => services.AddSingleton(new PublicPasswordChecks(atOnce: 1, waiting: 0)));
        using var browser = host.CreateClient();
        await PostAsync(browser, SignIn, new { clientId = "nobody", password = Password, code = "000000" }); // everything has started

        var merchants = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => PostAsync(browser, SignIn, new { clientId = "nobody", password = Password, code = "000000" })));
        var reviewers = await Task.WhenAll(Enumerable.Range(0, 6).Select(
            _ => PostAsync(browser, "/v1/review/sign-in", new { username = "nobody", password = Password, code = "000000" })));

        Assert.Equal(
            [HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable],
            merchants.Select(response => response.StatusCode).Distinct().Order());
        Assert.All(reviewers, response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
    }

    [Fact]
    public async Task TheKeptSecrets_AreGoneThroughWhenTheGatewayStarts()
    {
        var store = new NotingSecretStore();
        using var host = Host(services => services.AddSingleton<ISecretStore>(store));

        using var client = host.CreateClient();
        await client.GetAsync(new Uri("/health", UriKind.Relative));

        Assert.Equal(1, store.Listed);
    }

    private static EndpointFilterInvocationContext Request(IServiceProvider services) =>
        EndpointFilterInvocationContext.Create(new DefaultHttpContext { RequestServices = services });

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body) =>
        client.PostAsJsonAsync(new Uri(path, UriKind.Relative), body);

    /// <summary>An authenticator code works once, so another sign-in needs the next one.</summary>
    private void NextCode() => factory.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));

    private string CodeFor(string key) => Totp.Code(Base32.TryDecode(key), Totp.StepAt(factory.Time.GetUtcNow()));

    private HttpClient Client(string token) => KeptMerchantSignIns.Browser(factory, token);

    /// <summary>A merchant with an API key and a sign-in, and the key its authenticator app holds.</summary>
    private async Task<(KeptMerchant Merchant, string AuthenticatorKey)> SignedUpAsync()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        return (kept, (await KeptMerchantSignIns.SetUpAsync(factory, kept)).AuthenticatorKey);
    }

    private async Task<HttpClient> SignedInAsync(string clientId, string authenticatorKey)
    {
        using var browser = factory.CreateClient();
        var signIn = await ApiFlows.PostAsync<MerchantSignInResponse>(browser, SignIn, new { clientId, password = Password, code = CodeFor(authenticatorKey) });
        return Client(signIn.Token);
    }

    private WebApplicationFactory<Program> Host(Action<IServiceCollection> services) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services));

    private sealed class NotingSecretStore : ISecretStore
    {
        public int Listed { get; private set; }

        public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken)
        {
            Listed++;
            return Task.FromResult<IReadOnlyList<KeptSecret>>([]);
        }

        public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
