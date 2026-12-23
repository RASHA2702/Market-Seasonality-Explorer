using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Merchants signing in: the link staff make, setting up the password and the authenticator, and signing in with them.</summary>
public sealed class MerchantAccessTests
{
    private const string Acme = "acme-books";
    private const string Why = "Agreement signed on 20 December.";
    private const string Password = "correct horse battery staple";
    private const string Wrong = "not the password at all";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 22, 9, 30, 0, TimeSpan.Zero));
    private readonly InMemoryMerchantStore _merchants = new();
    private readonly InMemoryMerchantAccessStore _store = new();
    private readonly MerchantAccessOptions _options = new();
    private readonly SecretsOptions _secrets = new() { Key = SomeKey(1) };
    private readonly LogSink _log = new();

    [Fact]
    public async Task TheLink_SetsUpTheSignIn_AndSignsTheMerchantIn()
    {
        var access = await OpenAcmeAsync();

        var (invited, link) = await access.InviteAsync(Acme, "asha", "Asked by phone.", None);
        Assert.Equal("http://127.0.0.1:5080/merchant", link.GetLeftPart(UriPartial.Path));
        Assert.Matches("^#invitation=mci_[A-Za-z0-9_-]{43}$", link.Fragment); // which a browser keeps to itself
        Assert.Equal((MerchantApiKeys.Hash(TokenIn(link)), _time.GetUtcNow().AddDays(7)), (invited.Invitation!.TokenSha256, invited.Invitation.ExpiresAt));

        var opened = await access.OpenInvitationAsync(TokenIn(link), None);
        Assert.Equal((Acme, "Acme Books", _time.GetUtcNow().AddDays(7), false), (opened.ClientId, opened.Name, opened.ExpiresAt, opened.ReplacesSignIn));
        Assert.Matches("^[A-Z2-7]{32}$", opened.AuthenticatorKey);
        Assert.StartsWith($"otpauth://totp/Gateway%20sandbox:acme-books?secret={opened.AuthenticatorKey}&", opened.AuthenticatorLink, StringComparison.Ordinal);

        var signIn = await access.AcceptInvitationAsync(TokenIn(link), Password, opened.AuthenticatorKey, CodeFor(opened.AuthenticatorKey), None);
        Assert.Matches("^mcs_[A-Za-z0-9_-]{43}$", signIn.Token);
        Assert.Equal((Acme, "Acme Books", _time.GetUtcNow().AddHours(12)), (signIn.Identity.Account, signIn.Identity.DisplayName, signIn.Identity.ExpiresAt));
        Assert.Equal(new AccessHistory(null, 0, 0), signIn.History);
        Assert.Equal(signIn.Identity, await access.AuthenticateAsync(signIn.Token, None));

        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var next = await access.SignInAsync("  ACME-books ", Password, CodeFor(opened.AuthenticatorKey), None);
        Assert.Equal(_time.GetUtcNow().AddSeconds(-Totp.StepSeconds), next!.History.PreviousSignInAt);
        Assert.NotEqual(signIn.Token, next.Token);
    }

    [Fact]
    public async Task ThePasswordIsKeptAsAHash_AndTheAuthenticatorKeyEncryptedForThisMerchantOnly()
    {
        var access = await OpenAcmeAsync();
        var key = await SetUpAsync(access);

        var kept = (await _merchants.FindAsync(Acme, None))!.SignIn!;

        Assert.True(PasswordHashing.IsAcceptable(kept.PasswordHash) && PasswordHashing.Verify(Password, kept.PasswordHash));
        Assert.DoesNotContain(key, kept.AuthenticatorKey, StringComparison.Ordinal);
        Assert.Equal(key, Protector().Reveal(kept.AuthenticatorKey, MerchantSecrets.Authenticator(Acme)));
        Assert.Throws<SecretUnreadableException>(() => Protector().Reveal(kept.AuthenticatorKey, MerchantSecrets.Authenticator("globex-tea")));
        Assert.DoesNotContain(_log.Lines, line => line.Contains(key, StringComparison.Ordinal) || line.Contains(Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALinkThatDoesNotWork_SaysTheSame_WhateverIsWrongWithIt()
    {
        var access = await OpenAcmeAsync();
        var (_, replaced) = await access.InviteAsync(Acme, "asha", Why, None);
        var (_, used) = await access.InviteAsync(Acme, "asha", Why, None);
        var key = (await access.OpenInvitationAsync(TokenIn(used), None)).AuthenticatorKey;
        await access.AcceptInvitationAsync(TokenIn(used), Password, key, CodeFor(key), None);
        var (_, expired) = await access.InviteAsync(Acme, "asha", Why, None);
        _time.Advance(TimeSpan.FromDays(7));

        var said = new List<string>();
        foreach (var token in new[]
        {
            TokenIn(replaced), TokenIn(used), TokenIn(expired), null, string.Empty, "mci_", "mci_" + new string('A', 43), TokenIn(expired)[4..],
            "mcs_" + TokenIn(expired)[4..], TokenIn(expired) + "A", TokenIn(expired).ToUpperInvariant(),
        })
        {
            var opening = await Assert.ThrowsAsync<GatewayRuleException>(() => access.OpenInvitationAsync(token, None));
            var accepting = await Assert.ThrowsAsync<GatewayRuleException>(() => access.AcceptInvitationAsync(token, Password, key, CodeFor(key), None));
            said.AddRange([$"{opening.Code} {opening.Message}", $"{accepting.Code} {accepting.Message}"]);
        }

        Assert.StartsWith("INVITATION_NOT_VALID ", Assert.Single(said.Distinct()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachOpening_MakesAnotherAuthenticatorKey_SoWhoeverOnlyLookedKnowsNothing()
    {
        var access = await OpenAcmeAsync();
        var (_, link) = await access.InviteAsync(Acme, "asha", Why, None);

        var looked = await access.OpenInvitationAsync(TokenIn(link), None);
        var merchants = await access.OpenInvitationAsync(TokenIn(link), None);
        await access.AcceptInvitationAsync(TokenIn(link), Password, merchants.AuthenticatorKey, CodeFor(merchants.AuthenticatorKey), None);

        Assert.NotEqual(looked.AuthenticatorKey, merchants.AuthenticatorKey);
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Null(await access.SignInAsync(Acme, Password, CodeFor(looked.AuthenticatorKey), None));
        Assert.NotNull(await access.SignInAsync(Acme, Password, CodeFor(merchants.AuthenticatorKey), None));
    }

    [Fact]
    public async Task WhatCannotBeUsed_IsRefused_AndTheLinkStillWorks()
    {
        var access = await OpenAcmeAsync();
        var (_, link) = await access.InviteAsync(Acme, "asha", Why, None);
        var token = TokenIn(link);
        var key = (await access.OpenInvitationAsync(token, None)).AuthenticatorKey;
        var otherKey = Totp.NewSecret();

        foreach (var (code, password, authenticatorKey, answer) in new[]
        {
            ("PASSWORD_NOT_ALLOWED", null, key, CodeFor(key)),
            ("PASSWORD_NOT_ALLOWED", "eleven char", key, CodeFor(key)),
            ("PASSWORD_NOT_ALLOWED", new string('x', 129), key, CodeFor(key)),
            ("INVALID_REQUEST", Password, null, CodeFor(key)),
            ("INVALID_REQUEST", Password, "not base32!", CodeFor(key)),
            ("INVALID_REQUEST", Password, key[..16], CodeFor(key[..16])),
            ("CODE_NOT_VALID", Password, key, null),
            ("CODE_NOT_VALID", Password, key, CodeFor(otherKey)),
            ("CODE_NOT_VALID", Password, key, Totp.Code(Base32.TryDecode(key), Totp.StepAt(_time.GetUtcNow()) + 5)),
        })
        {
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(
                () => access.AcceptInvitationAsync(token, password, authenticatorKey, answer, None));
            Assert.Equal(code, refusal.Code);
        }

        Assert.Null((await _merchants.FindAsync(Acme, None))!.SignIn);
        Assert.NotNull(await access.AcceptInvitationAsync(token, Password, key, CodeFor(key), None));
    }

    [Fact]
    public async Task SettingItUpAgain_EndsTheSignInBeforeAndItsSessions()
    {
        var access = await OpenAcmeAsync();
        var (_, firstLink) = await access.InviteAsync(Acme, "asha", Why, None);
        var oldKey = (await access.OpenInvitationAsync(TokenIn(firstLink), None)).AuthenticatorKey;
        var oldSession = await access.AcceptInvitationAsync(TokenIn(firstLink), Password, oldKey, CodeFor(oldKey), None);

        var (_, link) = await access.InviteAsync(Acme, "asha", "Lost the phone.", None);
        var opened = await access.OpenInvitationAsync(TokenIn(link), None);
        Assert.True(opened.ReplacesSignIn);
        Assert.NotNull(await access.AuthenticateAsync(oldSession.Token, None)); // until the link is used

        // In the same half minute as the last sign-in: the codes of the new key have not been used.
        var session = await access.AcceptInvitationAsync(
            TokenIn(link), "another long password", opened.AuthenticatorKey, CodeFor(opened.AuthenticatorKey), None);

        Assert.Null(await access.AuthenticateAsync(oldSession.Token, None));
        Assert.NotNull(await access.AuthenticateAsync(session.Token, None));
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Null(await access.SignInAsync(Acme, Password, CodeFor(oldKey), None));
        Assert.NotNull(await access.SignInAsync(Acme, "another long password", CodeFor(opened.AuthenticatorKey), None));
    }

    [Fact]
    public async Task WrongPasswords_NeverKeepTheMerchantOut_AndItIsToldHowManyThereWere()
    {
        var access = await OpenAcmeAsync();
        var key = await SetUpAsync(access);
        for (var guess = 0; guess < 7; guess++)
        {
            Assert.Null(await access.SignInAsync(Acme, Wrong, CodeFor(key), None));
        }

        var signIn = await access.SignInAsync(Acme, Password, CodeFor(key), None);

        Assert.Equal((0, 7), (signIn!.History.FailedAttempts, signIn.History.WrongPasswords));
        Assert.All(await EventsAsync(), entry => Assert.Equal(AccessEventKind.SignedIn, entry.Kind)); // guesses do not fill the log
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(0, (await access.SignInAsync(Acme, Password, CodeFor(key), None))!.History.WrongPasswords);
    }

    [Fact]
    public async Task WrongCodesAfterTheRightPassword_PauseSignIn_AndTheMerchantIsTold()
    {
        var access = await OpenAcmeAsync();
        var key = await SetUpAsync(access);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.Null(await access.SignInAsync(Acme, Password, "000000", None));
        }

        Assert.Null(await access.SignInAsync(Acme, Password, CodeFor(key), None)); // paused
        Assert.Null(await access.SignInAsync(Acme, Wrong, CodeFor(key), None)); // counted, and no longer pause for it
        Assert.Equal(_time.GetUtcNow().AddMinutes(15), (await _store.GetGuardAsync(Acme, None)).LockedUntil);

        _time.Advance(TimeSpan.FromMinutes(15));
        var signIn = await access.SignInAsync(Acme, Password, CodeFor(key), None);

        Assert.Equal((6, 1), (signIn!.History.FailedAttempts, signIn.History.WrongPasswords));
    }

    [Fact]
    public async Task ANewLink_LetsAPausedMerchantInAtOnce()
    {
        var access = await OpenAcmeAsync();
        await SetUpAsync(access);
        Assert.Null(await access.SignInAsync(Acme, Wrong, "000000", None));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.Null(await access.SignInAsync(Acme, Password, "000000", None));
        }

        var (_, link) = await access.InviteAsync(Acme, "asha", "Someone knows the password.", None);
        var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        var signIn = await access.AcceptInvitationAsync(TokenIn(link), "another long password", key, CodeFor(key), None);

        Assert.Equal((5, 1), (signIn.History.FailedAttempts, signIn.History.WrongPasswords)); // still told what happened
        Assert.Equal(AccessGuard.Fresh with { LastTotpStep = Totp.StepAt(_time.GetUtcNow()) }, await _store.GetGuardAsync(Acme, None));
    }

    [Fact]
    public async Task RemovingTheSignIn_EndsItsSessionsAtOnce()
    {
        var access = await OpenAcmeAsync();
        var (_, link) = await access.InviteAsync(Acme, "asha", Why, None);
        var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        var session = await access.AcceptInvitationAsync(TokenIn(link), Password, key, CodeFor(key), None);

        await Registry().RemoveSignInAsync(Acme, "asha", "Left the company.", None);

        var last = (await _merchants.FindAsync(Acme, None))!.History[^1];
        Assert.Equal((MerchantActionKind.SignInRemoved, "asha", "Left the company."), (last.Kind, last.Actor, last.Reason));
        Assert.Null(await access.AuthenticateAsync(session.Token, None));
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Null(await access.SignInAsync(Acme, Password, CodeFor(key), None));
    }

    [Fact]
    public async Task ASuspendedMerchant_CanSignIn()
    {
        var access = await OpenAcmeAsync();
        var key = await SetUpAsync(access);
        await _merchants.VerifyBusinessAsync(Acme, _time.GetUtcNow());
        await Registry().ActivateAsync(Acme, "asha", Why, None);
        await Registry().SuspendAsync(Acme, "asha", "Complaints.", None);

        Assert.NotNull(await access.SignInAsync(Acme, Password, CodeFor(key), None));
    }

    [Fact]
    public async Task OnlyMerchantsTheGatewayKeeps_AreInvited()
    {
        var access = await OpenAcmeAsync();

        Assert.Equal("MERCHANT_KEPT_IN_SETTINGS", (await Assert.ThrowsAsync<GatewayRuleException>(() => access.InviteAsync("from-settings", "asha", Why, None))).Code);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => access.InviteAsync("nobody", "asha", Why, None));
        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<GatewayRuleException>(() => access.InviteAsync(Acme, "asha", " ", None))).Code);
    }

    [Fact]
    public async Task WithNoKeyToKeepSecretsWith_NobodyIsInvited()
    {
        await OpenAcmeAsync();
        _secrets.Key = string.Empty;
        var access = Access();

        Assert.Equal("SECRETS_KEY_NOT_SET", (await Assert.ThrowsAsync<GatewayRuleException>(() => access.InviteAsync(Acme, "asha", Why, None))).Code);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => access.InviteAsync("nobody", "asha", Why, None));
        Assert.Null((await _merchants.FindAsync(Acme, None))!.Invitation);
    }

    [Fact]
    public async Task WhenItsKeyIsGone_SignInFailsLikeAnyOther_AndTheLogSaysWhichKeyIsMissing()
    {
        var before = await OpenAcmeAsync();
        var (_, link) = await before.InviteAsync(Acme, "asha", Why, None);
        var key = (await before.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        var session = await before.AcceptInvitationAsync(TokenIn(link), Password, key, CodeFor(key), None);
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));

        _secrets.Key = SomeKey(101);
        Assert.Null(await Access().SignInAsync(Acme, Password, CodeFor(key), None));
        Assert.Null(await Access().AuthenticateAsync(session.Token, None));
        Assert.Contains(_log.Lines, line => line.StartsWith("Error: Merchant acme-books cannot sign in. A kept secret cannot be read: it needs the key", StringComparison.Ordinal));

        _secrets.PreviousKeys.Add(SomeKey(1));
        Assert.NotNull(await Access().AuthenticateAsync(session.Token, None));
        Assert.NotNull(await Access().SignInAsync(Acme, Password, CodeFor(key), None));
    }

    [Theory]
    [InlineData("globex-tea")] // a merchant without a sign-in
    [InlineData("from-settings")]
    [InlineData("nobody")]
    [InlineData("Robert'); DROP TABLE")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task WhoeverHasNoSignIn_IsRefused_AndWhatWasTypedIsNotWrittenDown(string? name)
    {
        var access = await OpenAcmeAsync();
        var key = await SetUpAsync(access);
        await Registry().OpenAsync("globex-tea", "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);

        Assert.Null(await access.SignInAsync(name, Password, CodeFor(key), None));

        Assert.EndsWith("Merchant sign-in failed: nobody signs in with that name. ", _log.Lines[^1], StringComparison.Ordinal);
        Assert.Empty(await _store.ListEventsAsync("globex-tea", 10, None));
    }

    [Theory]
    [InlineData("mcs_" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("rvs_" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("gwk_test_AAAA", false)]
    [InlineData(null, false)]
    public async Task OnlyAMerchantsOwnKindOfToken_IsTakenForASession(string? token, bool looksLikeOne)
    {
        Assert.Equal(looksLikeOne, MerchantAccessService.IsSessionToken(token));
        Assert.Null(await Access().AuthenticateAsync(token, None));
    }

    [Fact]
    public async Task TheLinkWorksForAsLongAsTheSettingSays()
    {
        var access = await OpenAcmeAsync();
        _options.InvitationDays = 2;
        var (_, link) = await access.InviteAsync(Acme, "asha", Why, None);

        _time.Advance(TimeSpan.FromDays(2) - TimeSpan.FromSeconds(1));
        Assert.Equal(_time.GetUtcNow().AddSeconds(1), (await access.OpenInvitationAsync(TokenIn(link), None)).ExpiresAt);
        _time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<GatewayRuleException>(() => access.OpenInvitationAsync(TokenIn(link), None));
    }

    [Fact]
    public void TheSettings_AreChecked()
    {
        var validator = new MerchantAccessOptionsValidator();
        Assert.True(validator.Validate(null, new MerchantAccessOptions()).Succeeded);
        Assert.True(validator.Validate(null, new MerchantAccessOptions { InvitationDays = 1 }).Succeeded);
        Assert.True(validator.Validate(null, new MerchantAccessOptions { InvitationDays = 30 }).Succeeded);

        foreach (var (options, problem) in new[]
        {
            (new MerchantAccessOptions { InvitationDays = 0 }, "MerchantSignIn InvitationDays must be between 1 and 30."),
            (new MerchantAccessOptions { InvitationDays = 31 }, "MerchantSignIn InvitationDays must be between 1 and 30."),
            (new MerchantAccessOptions { SessionIdleMinutes = 0 }, "MerchantSignIn SessionIdleMinutes must be between 1 and 240."),
            (new MerchantAccessOptions { SignInAttemptsPerMinute = 0 }, "MerchantSignIn SignInAttemptsPerMinute must be between 1 and 1000."),
        })
        {
            Assert.Equal(problem, Assert.Single(validator.Validate(null, options).Failures!));
        }
    }

    private static string SomeKey(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    private static string TokenIn(Uri link) => link.Fragment["#invitation=".Length..];

    private string CodeFor(string key) => Totp.Code(Base32.TryDecode(key), Totp.StepAt(_time.GetUtcNow()));

    private Task<IReadOnlyList<AccessEvent>> EventsAsync() => _store.ListEventsAsync(Acme, 100, None);

    private SecretProtector Protector() => new(Options.Create(_secrets), []);

    private MerchantRegistry Registry()
    {
        var reviewers = new ReviewerAccessOptions();
        reviewers.Reviewers.Add(new ReviewerAccount { Username = "asha" });
        return new MerchantRegistry(_merchants, new Settings(), Options.Create(reviewers), new InMemoryOrderLocks(), _time);
    }

    private MerchantAccessService Access() =>
        new(
            _store,
            _merchants,
            Registry(),
            Protector(),
            Options.Create(_options),
            Options.Create(new CheckoutOptions()),
            _time,
            new CapturingLogger<MerchantAccessService>(_log));

    /// <summary>Acme has an account and no sign-in.</summary>
    private async Task<MerchantAccessService> OpenAcmeAsync()
    {
        await Registry().OpenAsync(Acme, "Acme Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        return Access();
    }

    /// <summary>Gives Acme a sign-in and returns its authenticator key. Half a minute has passed, so the next code can be used.</summary>
    private async Task<string> SetUpAsync(MerchantAccessService access)
    {
        var (_, link) = await access.InviteAsync(Acme, "asha", Why, None);
        var key = (await access.OpenInvitationAsync(TokenIn(link), None)).AuthenticatorKey;
        await access.AcceptInvitationAsync(TokenIn(link), Password, key, CodeFor(key), None);
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        return key;
    }

    private sealed class Settings : IConfiguredMerchants
    {
        public IReadOnlyList<MerchantProfile> All => [new("from-settings", "From the settings", MerchantTier.Standard, MerchantTerms.Standard)];

        public MerchantProfile? Find(string clientId) => All.FirstOrDefault(merchant => merchant.ClientId == clientId);

        public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
    }
}
