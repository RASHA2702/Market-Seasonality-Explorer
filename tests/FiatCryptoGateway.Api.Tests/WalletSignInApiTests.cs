using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Signing up for a wallet, signing in and signing out over HTTP, as the app does it.</summary>
public sealed partial class WalletSignInApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string SignUp = "/v1/wallet/sign-up";
    private const string SignIn = "/v1/wallet/sign-in";
    private const string Session = "/v1/wallet/session";
    private const string Wallet = "/v1/wallet";
    private const string Password = "monsoon in the western ghats";

    [Fact]
    public async Task APersonSignsUp_AndHasAWalletToUse()
    {
        var email = NewEmail();
        var now = gateway.Time.GetUtcNow();
        using var browser = gateway.Host.CreateClient();

        using var asking = await PostAsync(browser, SignUp, new { email = " " + email.ToUpperInvariant(), password = Password });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (asking.StatusCode, asking.Headers.CacheControl!.ToString()));
        var sent = (await asking.Content.ReadFromJsonAsync<WalletCodeSentResponse>())!;
        Assert.Equal((email, now.AddMinutes(10)), (sent.SentTo, sent.ExpiresAt));
        Assert.Equal((email, "Your code to open a wallet"), (sent.TestMail!.To, sent.TestMail.Subject));

        using var entering = await PostAsync(browser, Session, new { ticket = sent.Ticket, code = CodeIn(sent) });
        Assert.Equal((HttpStatusCode.Created, "no-store"), (entering.StatusCode, entering.Headers.CacheControl!.ToString()));
        var signedIn = (await entering.Content.ReadFromJsonAsync<WalletSignedInResponse>())!;
        Assert.StartsWith("whs_", signedIn.Token, StringComparison.Ordinal);
        Assert.Equal((now.AddHours(12), 30), (signedIn.ExpiresAt, signedIn.IdleMinutes));
        Assert.Equal((null, now), (signedIn.Wallet.HolderName, signedIn.Wallet.OpenedAt));
        Assert.Equal([new AmountResponse("INR", "0.00")], signedIn.Wallet.Balances);

        using var app = Client(signedIn.Token);
        Assert.Equivalent(signedIn.Wallet, await app.GetFromJsonAsync<WalletResponse>(At(Wallet)), strict: true);
        using var adding = await SendMoneyAsync(app, "/v1/sandbox/wallet/money", new { amount = "500.00" });
        using var paying = await SendMoneyAsync(app, "/v1/sandbox/wallet/payments", new { shop = "Asha's Tea", amount = "80.00" });
        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (adding.StatusCode, paying.StatusCode));
        Assert.Equal(2, (await app.GetFromJsonAsync<WalletMovementsResponse>(At("/v1/wallet/movements")))!.Movements.Count);
    }

    [Fact]
    public async Task ThePersonSignsInAgain_AndEachDeviceSignsOutForItself()
    {
        var email = NewEmail();
        var first = await SignUpAsync(email);
        using var browser = gateway.Host.CreateClient();
        using var asking = await PostAsync(browser, SignIn, new { email, password = Password });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (asking.StatusCode, asking.Headers.CacheControl!.ToString()));
        var sent = (await asking.Content.ReadFromJsonAsync<WalletCodeSentResponse>())!;
        Assert.Equal((email, "Your code to sign in to your wallet"), (sent.SentTo, sent.TestMail!.Subject));
        using var entering = await PostAsync(browser, Session, new { ticket = sent.Ticket, code = CodeIn(sent) });
        var second = (await entering.Content.ReadFromJsonAsync<WalletSignedInResponse>())!;
        Assert.Equal(first.Wallet.WalletId, second.Wallet.WalletId);

        using var phone = Client(first.Token);
        using var laptop = Client(second.Token);
        using var leaving = await phone.DeleteAsync(At(Session));
        Assert.Equal((HttpStatusCode.NoContent, "no-store"), (leaving.StatusCode, leaving.Headers.CacheControl!.ToString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync(At(Wallet))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.DeleteAsync(At(Session))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await laptop.GetAsync(At(Wallet))).StatusCode);
    }

    [Fact]
    public async Task AStranger_CannotTellWhichAddressesHaveAWallet()
    {
        var email = NewEmail();
        await SignUpAsync(email);
        using var browser = gateway.Host.CreateClient();

        using var wrongPassword = await PostAsync(browser, SignIn, new { email, password = "not the password at all" });
        using var unknownAddress = await PostAsync(browser, SignIn, new { email = NewEmail(), password = Password });
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (wrongPassword.StatusCode, unknownAddress.StatusCode));
        var said = await wrongPassword.Content.ReadAsStringAsync();
        Assert.Equal(said, await unknownAddress.Content.ReadAsStringAsync());
        Assert.Contains("\"SIGN_IN_FAILED\"", said, StringComparison.Ordinal);
        Assert.Contains("That email address and password do not belong together. Check both.", said, StringComparison.Ordinal);

        using var taken = await PostAsync(browser, SignUp, new { email, password = Password });
        using var free = await PostAsync(browser, SignUp, new { email = NewEmail(), password = Password });
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (taken.StatusCode, free.StatusCode));
        var (one, other) = (await FieldsAsync(taken), await FieldsAsync(free));
        Assert.Equal(["expiresAt", "sentTo", "testMail", "ticket"], one.Keys.Order());
        Assert.Equal(one.Keys.Order(), other.Keys.Order());
        Assert.Equal(one["expiresAt"].ToString(), other["expiresAt"].ToString());
        Assert.Equal(one["ticket"].ToString().Length, other["ticket"].ToString().Length);
        Assert.Contains("You already have a wallet", one["testMail"].ToString(), StringComparison.Ordinal); // only the mail says so
    }

    [Theory]
    [InlineData(SignUp, """{ "email": "maya", "password": "monsoon in the western ghats" }""", "INVALID_EMAIL")]
    [InlineData(SignUp, """{ "password": "monsoon in the western ghats" }""", "INVALID_EMAIL")]
    [InlineData(SignUp, """{ "email": "maya@gmail.com", "password": "monsoon in the western ghats" }""", "TEST_EMAILS_ONLY")]
    [InlineData(SignUp, """{ "email": "maya@example.com", "password": "short" }""", "PASSWORD_NOT_ALLOWED")]
    [InlineData(SignUp, """{ "email": "maya@example.com", "password": "monsoon in the western ghats", "name": "Maya" }""", "INVALID_REQUEST")]
    [InlineData(SignUp, "", "INVALID_REQUEST")]
    [InlineData(SignIn, "null", "INVALID_REQUEST")]
    [InlineData(SignIn, """{ "email": 5 }""", "INVALID_REQUEST")]
    [InlineData(SignIn, """{ "user": "maya@example.com", "password": "monsoon in the western ghats" }""", "INVALID_REQUEST")]
    [InlineData(Session, """{ "code": "123456" }""", "CODE_NO_LONGER_WORKS")]
    [InlineData(Session, """{ "ticket": "wct_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "code": "123456" }""", "CODE_NO_LONGER_WORKS")]
    [InlineData(Session, """{ "ticket": "wct_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "code": "12345" }""", "CODE_NOT_VALID")]
    [InlineData(Session, """{ "ticket": "wct_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "code": "123456", "email": "maya@example.com" }""", "INVALID_REQUEST")]
    public async Task WhatIsWrongWithARequest_IsSaid(string path, string body, string code)
    {
        using var browser = gateway.Host.CreateClient();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await browser.PostAsync(At(path), content);

        Assert.Equal(
            (HttpStatusCode.UnprocessableEntity, "no-store", code),
            (response.StatusCode, response.Headers.CacheControl!.ToString(), await DisputeFlows.CodeAsync(response)));
    }

    [Fact]
    public async Task AWrongCode_CanBeCorrected_AndARightOneWorksOnce()
    {
        using var browser = gateway.Host.CreateClient();
        using var asking = await PostAsync(browser, SignUp, new { email = NewEmail(), password = Password });
        var sent = (await asking.Content.ReadFromJsonAsync<WalletCodeSentResponse>())!;
        var code = CodeIn(sent);

        using var wrong = await PostAsync(browser, Session, new { ticket = sent.Ticket, code = code == "000000" ? "000001" : "000000" });
        using var right = await PostAsync(browser, Session, new { ticket = sent.Ticket, code });
        using var again = await PostAsync(browser, Session, new { ticket = sent.Ticket, code });

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "CODE_NOT_VALID"), (wrong.StatusCode, await DisputeFlows.CodeAsync(wrong)));
        Assert.Equal(HttpStatusCode.Created, right.StatusCode);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "CODE_NO_LONGER_WORKS"), (again.StatusCode, await DisputeFlows.CodeAsync(again)));
    }

    [Fact]
    public async Task ASignedInPerson_AMerchantAndAReviewer_CannotDoEachOthersWork()
    {
        using var app = Client((await SignUpAsync(NewEmail())).Token);
        foreach (var path in new[] { "/v1/balance", "/v1/account", "/v1/review/queue", "/v1/review/ledger/balances" })
        {
            using var response = await app.GetAsync(At(path));
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path} answers a person with a wallet with {response.StatusCode}.");
        }

        using var madeUp = Client("whs_" + new string('A', 43));
        Assert.Equal(HttpStatusCode.Unauthorized, (await madeUp.GetAsync(At(Wallet))).StatusCode);
    }

    [Fact]
    public async Task ASession_EndsWhenItIsNotUsed()
    {
        using var app = Client((await SignUpAsync(NewEmail())).Token);
        gateway.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync(At(Wallet))).StatusCode);

        gateway.Time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(At(Wallet))).StatusCode);
    }

    [Fact]
    public async Task Attempts_AreLimitedPerAddress_AndNobodyElseIsHeldUpByThem()
    {
        using var host = gateway.With(requestsPerMinute: "3");
        using var browser = host.CreateClient();
        var body = new { email = NewEmail(), password = Password };

        using var signUp = await PostAsync(browser, SignUp, body);
        using var signIn = await PostAsync(browser, SignIn, body);
        using var entering = await PostAsync(browser, Session, new { });
        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.UnprocessableEntity],
            new[] { signUp.StatusCode, signIn.StatusCode, entering.StatusCode });
        foreach (var path in new[] { SignUp, SignIn, Session })
        {
            using var oneMore = await PostAsync(browser, path, body);
            var error = (await oneMore.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
            Assert.Equal(
                (HttpStatusCode.TooManyRequests, "60", "TOO_MANY_REQUESTS", "Too many requests from this address. Wait a minute and try again."),
                (oneMore.StatusCode, oneMore.Headers.GetValues("Retry-After").Single(), error.Code, error.Message));
        }

        using var opening = await browser.PostAsync(At("/v1/sandbox/wallets"), content: null); // counted by itself
        Assert.Equal(HttpStatusCode.Created, opening.StatusCode);
        using var reviewer = await host.SignInReviewerAsync();
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync(At("/v1/review/queue"))).StatusCode);
    }

    [Fact]
    public async Task ItsPasswords_AreCheckedInTurnsWithTheMerchants()
    {
        using var host = gateway.With("1000", services => services.AddSingleton(new PublicPasswordChecks(atOnce: 1, waiting: 0)));
        using var browser = host.CreateClient();
        await PostAsync(browser, SignIn, new { email = NewEmail(), password = Password }); // everything has started

        foreach (var path in new[] { SignIn, SignUp })
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PostAsync(browser, path, new { email = NewEmail(), password = Password })));
            Assert.Equal(
                [path == SignIn ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable],
                answers.Select(answer => answer.StatusCode).Distinct().Order());
        }
    }

    [Fact]
    public void TheSettings_AreRead_AndWrongOnesStopTheGateway()
    {
        using var host = Host("Gateway:Wallet:SignIn:CodeMinutes", "7");
        Assert.Equal(7, host.Services.GetRequiredService<IOptions<WalletAccessOptions>>().Value.CodeMinutes);

        using var wrong = Host("Gateway:Wallet:SignIn:CodesPerHour", "0");
        var problem = Assert.Throws<OptionsValidationException>(() => wrong.Services);
        Assert.Contains("Gateway:Wallet:SignIn CodesPerHour must be between 1 and 100.", problem.Message, StringComparison.Ordinal);

        WebApplicationFactory<Program> Host(string setting, string value) => gateway.Host.WithWebHostBuilder(builder => builder.UseSetting(setting, value));
    }

    private static Uri At(string path) => new(path, UriKind.Relative);

    private static string NewEmail() => $"visitor-{Guid.NewGuid():N}@example.com";

    private static string CodeIn(WalletCodeSentResponse sent) => SixDigits().Match(sent.TestMail!.Text).Value;

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex SixDigits();

    private static Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, object body) => browser.PostAsJsonAsync(At(path), body);

    private static async Task<HttpResponseMessage> SendMoneyAsync(HttpClient app, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, At(path)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await app.SendAsync(request);
    }

    private static async Task<Dictionary<string, JsonElement>> FieldsAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>())!;

    private async Task<WalletSignedInResponse> SignUpAsync(string email)
    {
        using var browser = gateway.Host.CreateClient();
        using var asking = await PostAsync(browser, SignUp, new { email, password = Password });
        var sent = (await asking.Content.ReadFromJsonAsync<WalletCodeSentResponse>())!;
        using var entering = await PostAsync(browser, Session, new { ticket = sent.Ticket, code = CodeIn(sent) });
        return (await entering.Content.ReadFromJsonAsync<WalletSignedInResponse>())!;
    }

    private HttpClient Client(string token)
    {
        var client = gateway.Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
