using System.Net;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Api.Tests.WalletFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Choosing a PIN over HTTP, and opening the wallet with it on a phone that is remembered.</summary>
public sealed class WalletPinApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string WrongPin = "271809";

    [Fact]
    public async Task APersonChoosesAPin_AndTheirPhoneOpensTheWalletWithIt()
    {
        var signedIn = await gateway.Host.SignUpForAWalletAsync(NewEmail());
        Assert.Equal("NotChosen", signedIn.Wallet.Person.Pin);
        using var app = gateway.Host.ClientWith(signedIn.Token);

        using var choosing = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (choosing.StatusCode, choosing.Headers.CacheControl!.ToString()));
        Assert.Equal(signedIn.Wallet.Person with { Pin = "Chosen" }, await choosing.Content.ReadFromJsonAsync<WalletPersonResponse>());
        using var remembering = await app.PostAsync(At(Phones), content: null);
        Assert.Equal((HttpStatusCode.Created, "no-store"), (remembering.StatusCode, remembering.Headers.CacheControl!.ToString()));
        var phone = (await remembering.Content.ReadFromJsonAsync<WalletPhoneResponse>())!;
        Assert.Matches("^whp_[A-Za-z0-9_-]{43}$", phone.Secret);

        // The app was closed for a month. Nobody is signed in any more.
        gateway.Time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(At(Wallet))).StatusCode);
        using var closed = gateway.Host.CreateClient();
        using var opening = await closed.PostAsJsonAsync(At(OnPhone), new { secret = phone.Secret, pin = Pin });
        Assert.Equal((HttpStatusCode.Created, "no-store"), (opening.StatusCode, opening.Headers.CacheControl!.ToString()));
        var opened = (await opening.Content.ReadFromJsonAsync<WalletSignedInResponse>())!;
        Assert.Equal(
            (signedIn.Wallet.WalletId, "Chosen", 30, gateway.Time.GetUtcNow().AddHours(12)),
            (opened.Wallet.WalletId, opened.Wallet.Person.Pin, opened.IdleMinutes, opened.ExpiresAt));
        using var again = gateway.Host.ClientWith(opened.Token);
        Assert.Equivalent(opened.Wallet, await again.GetFromJsonAsync<WalletResponse>(At(Wallet)), strict: true);

        // Signing out on the phone makes the gateway forget it. Asking twice does no harm.
        for (var time = 1; time <= 2; time++)
        {
            using var forgetting = await again.DeleteAsync(At($"{Phones}/{phone.PhoneId}"));
            Assert.Equal((HttpStatusCode.NoContent, "no-store"), (forgetting.StatusCode, forgetting.Headers.CacheControl!.ToString()));
        }

        await AssertPhoneIsNotKnownAsync(phone.Secret);
    }

    [Fact]
    public async Task WrongPins_AreCounted_AndStaffSeeWhenTheyBlockedThePin()
    {
        var (walletId, app, phone) = await PersonWithAPhoneAsync();
        using (app)
        {
            var chosenAt = gateway.Time.GetUtcNow();
            gateway.Time.Advance(TimeSpan.FromMinutes(1));
            using var closed = gateway.Host.CreateClient();
            for (var wrong = 1; wrong <= 5; wrong++)
            {
                using var refused = await closed.PostAsJsonAsync(At(OnPhone), new { secret = phone.Secret, pin = WrongPin });
                Assert.Equal(
                    (HttpStatusCode.UnprocessableEntity, wrong < 5 ? "WRONG_PIN" : "PIN_BLOCKED"), (refused.StatusCode, await DisputeFlows.CodeAsync(refused)));
            }

            using var right = await closed.PostAsJsonAsync(At(OnPhone), new { secret = phone.Secret, pin = Pin });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "PIN_BLOCKED"), (right.StatusCode, await DisputeFlows.CodeAsync(right)));
            Assert.Equal("Blocked", (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!.Person.Pin);

            using var staff = await gateway.Host.SignInReviewerAsync();
            using var page = await staff.GetAsync(At(Person(walletId)));
            var seen = (await page.Content.ReadFromJsonAsync<ReviewWalletPersonResponse>())!;
            Assert.Equal((chosenAt, chosenAt.AddMinutes(1), 1), (seen.PinChosenAt, seen.PinBlockedAt, seen.RememberedPhones));
            Assert.Equal(["SignedUp", "PinChosen", "PhoneRemembered", "PinBlocked"], seen.History.Select(action => action.Action));
            Assert.All(seen.History, action => Assert.Null(action.Reviewer));
            var said = await page.Content.ReadAsStringAsync();
            foreach (var secret in new[] { Pin, WrongPin, phone.Secret, phone.PhoneId.ToString(), "v1.", "pbkdf2" })
            {
                Assert.DoesNotContain(secret, said, StringComparison.Ordinal);
            }

            await ChoosePinAsync(app, "314628");
            Assert.Equal("Chosen", (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!.Person.Pin);
            using var opening = await closed.PostAsJsonAsync(At(OnPhone), new { secret = phone.Secret, pin = "314628" });
            Assert.Equal(HttpStatusCode.Created, opening.StatusCode);
        }
    }

    [Fact]
    public async Task AFrozenWallet_HasForgottenEveryPhone()
    {
        var (walletId, app, phone) = await PersonWithAPhoneAsync();
        using (app)
        {
            using var freezing = await app.PostAsync(At("/v1/wallet/freeze"), content: null);
            Assert.Equal(HttpStatusCode.NoContent, freezing.StatusCode);
        }

        await AssertPhoneIsNotKnownAsync(phone.Secret);
        using var staff = await gateway.Host.SignInReviewerAsync();
        var seen = (await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(walletId))))!;
        Assert.Equal((0, "Frozen"), (seen.RememberedPhones, seen.History[^1].Action));
    }

    [Theory]
    [InlineData("""{ "password": "monsoon in the western ghats" }""", "INVALID_PIN")]
    [InlineData("""{ "password": "monsoon in the western ghats", "pin": "90817" }""", "INVALID_PIN")]
    [InlineData("""{ "password": "monsoon in the western ghats", "pin": "123456" }""", "PIN_TOO_EASY")]
    [InlineData("""{ "password": "not the password at all", "pin": "908172" }""", "WRONG_PASSWORD")]
    [InlineData("""{ "pin": "908172" }""", "WRONG_PASSWORD")]
    [InlineData("""{ "password": "monsoon in the western ghats", "pin": 908172 }""", "INVALID_REQUEST")]
    [InlineData("""{ "password": "monsoon in the western ghats", "pin": "908172", "oldPin": "314628" }""", "INVALID_REQUEST")]
    [InlineData("", "INVALID_REQUEST")]
    public async Task WhatIsWrongWithAChoice_IsSaid_AndThePersonStaysSignedIn(string body, string code)
    {
        using var app = gateway.Host.ClientWith((await gateway.Host.SignUpForAWalletAsync(NewEmail())).Token);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await app.PutAsync(At(ThePin), content);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
        Assert.Equal("NotChosen", (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!.Person.Pin);
        using var remembering = await app.PostAsync(At(Phones), content: null);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PIN_NOT_CHOSEN"), (remembering.StatusCode, await DisputeFlows.CodeAsync(remembering)));
    }

    [Theory]
    [InlineData("{}", HttpStatusCode.Unauthorized, "PHONE_NOT_KNOWN")]
    [InlineData("""{ "secret": "whp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "pin": "9" }""", HttpStatusCode.Unauthorized, "PHONE_NOT_KNOWN")]
    [InlineData("""{ "secret": "whp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "pin": "908172", "email": "maya@example.com" }""", HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST")]
    [InlineData("", HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST")]
    public async Task WhatOpensNoWallet_IsRefused(string body, HttpStatusCode status, string code)
    {
        using var closed = gateway.Host.CreateClient();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await closed.PostAsync(At(OnPhone), content);
        Assert.Equal((status, "no-store", code), (response.StatusCode, response.Headers.CacheControl!.ToString(), await DisputeFlows.CodeAsync(response)));
    }

    [Fact]
    public async Task OnlyWhoeverIsSignedIn_ChoosesAPinAndHasPhones()
    {
        using var nobody = gateway.Host.CreateClient();
        using var staff = await gateway.Host.SignInReviewerAsync();
        foreach (var (client, status) in new[] { (nobody, HttpStatusCode.Unauthorized), (staff, HttpStatusCode.Forbidden) })
        {
            using var choosing = await client.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });
            using var remembering = await client.PostAsync(At(Phones), content: null);
            using var forgetting = await client.DeleteAsync(At($"{Phones}/{Guid.NewGuid()}"));
            Assert.Equal([status, status, status], new[] { choosing.StatusCode, remembering.StatusCode, forgetting.StatusCode });
        }
    }

    [Fact]
    public async Task Attempts_AreLimitedPerAddress()
    {
        using var host = gateway.With(signInsPerMinute: "4");
        using var app = host.ClientWith((await host.SignUpForAWalletAsync(NewEmail())).Token); // two of the four
        using var choosing = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });
        using var opening = await app.PostAsJsonAsync(At(OnPhone), new { });
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized), (choosing.StatusCode, opening.StatusCode));

        using var choosingAgain = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });
        using var openingAgain = await app.PostAsJsonAsync(At(OnPhone), new { });
        Assert.Equal((HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests), (choosingAgain.StatusCode, openingAgain.StatusCode));
        using var remembering = await app.PostAsync(At(Phones), content: null);
        Assert.Equal(HttpStatusCode.Created, remembering.StatusCode); // whoever is signed in goes on
    }

    [Fact]
    public async Task ThePasswordForAPin_IsCheckedInTurnsWithTheOthers()
    {
        using var host = gateway.With(services: services => services.AddSingleton(new PublicPasswordChecks(atOnce: 1, waiting: 0)));
        using var app = host.ClientWith((await host.SignUpForAWalletAsync(NewEmail())).Token);
        await using (new PasswordBeingChecked(host.Services))
        {
            using var busy = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "SIGN_IN_BUSY"), (busy.StatusCode, await DisputeFlows.CodeAsync(busy)));
        }

        using var choosing = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });
        Assert.Equal(HttpStatusCode.OK, choosing.StatusCode);
    }

    [Fact]
    public async Task AGatewayWithoutAKeyForSecrets_TakesNoPin_AndSaysToTryLater()
    {
        using var host = gateway.With(
            services: services => services.AddSingleton(new SecretProtector(Options.Create(new SecretsOptions()), [])));
        using var app = host.ClientWith((await host.SignUpForAWalletAsync(NewEmail())).Token);

        using var choosing = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin = Pin });

        Assert.Equal(
            (HttpStatusCode.ServiceUnavailable, "30", "PIN_UNAVAILABLE"),
            (choosing.StatusCode, choosing.Headers.GetValues("Retry-After").Single(), await DisputeFlows.CodeAsync(choosing)));
    }

    /// <summary>Somebody who chose <see cref="Pin"/> and whose phone is remembered.</summary>
    private async Task<(Guid WalletId, HttpClient App, WalletPhoneResponse Phone)> PersonWithAPhoneAsync()
    {
        var signedIn = await gateway.Host.SignUpForAWalletAsync(NewEmail());
        var app = gateway.Host.ClientWith(signedIn.Token);
        await ChoosePinAsync(app);
        return (signedIn.Wallet.WalletId, app, await RememberPhoneAsync(app));
    }

    private async Task AssertPhoneIsNotKnownAsync(string secret)
    {
        using var closed = gateway.Host.CreateClient();
        using var response = await closed.PostAsJsonAsync(At(OnPhone), new { secret, pin = Pin });
        var error = (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        Assert.Equal(
            (HttpStatusCode.Unauthorized, "PHONE_NOT_KNOWN", "This phone no longer opens the wallet. Sign in with your password."),
            (response.StatusCode, error.Code, error.Message));
    }
}
