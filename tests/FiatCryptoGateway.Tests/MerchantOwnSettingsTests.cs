using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>What a merchant sets itself: where its notifications go, what they are signed with, and where its customers return to.</summary>
public sealed class MerchantOwnSettingsTests
{
    private const string Acme = "acme-books";
    private const string Why = "Agreement signed on 20 December.";
    private const string Hooks = "https://shop.example.com/hooks";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly InMemoryMerchantStore _store = new();
    private readonly SecretProtector _protector = new(Options.Create(new SecretsOptions()), [new TemporarySecretsKey()]);

    [Fact]
    public async Task TheFirstWebhook_GetsASecret_ShownOnce_AndKeptEncryptedForThisMerchantOnly()
    {
        var settings = await OpenAcmeAsync();

        var (merchant, secret) = await settings.SetWebhookAsync(Acme, " https://Shop.example.com/hooks ", None);

        Assert.Matches("^gws_test_[A-Za-z0-9_-]{43}$", secret);
        Assert.Equal((Hooks, Start, Start), (merchant.Webhook!.Url, merchant.Webhook.SetAt, merchant.Webhook.SecretSetAt));
        var kept = await _store.FindWebhookAsync(Acme, None);
        Assert.Equal(merchant.Webhook, kept);
        Assert.DoesNotContain(secret!, kept!.Secret, StringComparison.Ordinal);
        Assert.Equal(secret, _protector.Reveal(kept.Secret, MerchantSecrets.Webhook(Acme)));
        Assert.Throws<SecretUnreadableException>(() => _protector.Reveal(kept.Secret, MerchantSecrets.Webhook("globex-tea")));
        Assert.Throws<SecretUnreadableException>(() => _protector.Reveal(kept.Secret, MerchantSecrets.Authenticator(Acme)));
        Assert.Equal(
            new MerchantAction(2, MerchantActionKind.WebhookSet, Acme, null, "https://shop.example.com", Start), (await GetAsync()).History[^1]);
    }

    [Fact]
    public async Task ANewUrl_KeepsTheSecret_AndTheSameUrlAgainChangesNothing()
    {
        var settings = await OpenAcmeAsync();
        var (first, secret) = await settings.SetWebhookAsync(Acme, Hooks, None);
        _time.Advance(TimeSpan.FromHours(1));

        var (moved, again) = await settings.SetWebhookAsync(Acme, "https://new.example.com/hooks", None);

        Assert.Null(again); // the merchant has it already
        Assert.Equal(("https://new.example.com/hooks", Start.AddHours(1), Start), (moved.Webhook!.Url, moved.Webhook.SetAt, moved.Webhook.SecretSetAt));
        Assert.NotEqual(first.Webhook!.WebhookId, moved.Webhook.WebhookId);
        Assert.Equal(secret, _protector.Reveal(moved.Webhook.Secret, MerchantSecrets.Webhook(Acme)));

        _time.Advance(TimeSpan.FromHours(1));
        var (same, none) = await settings.SetWebhookAsync(Acme, "https://NEW.example.com/hooks", None);

        Assert.Null(none);
        Assert.Equal(moved.Webhook, same.Webhook);
        Assert.Equal((3, moved.Version), (same.History.Count, same.Version));
    }

    [Fact]
    public async Task AnotherSecret_ReplacesTheOneInUseAtOnce_AndLeavesTheUrl()
    {
        var settings = await OpenAcmeAsync();
        var (_, first) = await settings.SetWebhookAsync(Acme, Hooks, None);
        _time.Advance(TimeSpan.FromHours(1));

        var (merchant, second) = await settings.ReplaceWebhookSecretAsync(Acme, None);

        Assert.Matches("^gws_test_[A-Za-z0-9_-]{43}$", second);
        Assert.NotEqual(first, second);
        Assert.Equal((Hooks, Start.AddHours(1), Start.AddHours(1)), (merchant.Webhook!.Url, merchant.Webhook.SetAt, merchant.Webhook.SecretSetAt));
        Assert.Equal(second, _protector.Reveal(merchant.Webhook.Secret, MerchantSecrets.Webhook(Acme)));
        Assert.Equal(new MerchantAction(3, MerchantActionKind.WebhookSecretReplaced, Acme, null, null, Start.AddHours(1)), merchant.History[^1]);
    }

    [Fact]
    public async Task ARemovedWebhook_IsGone_AndTheNextOneGetsAnotherSecret()
    {
        var settings = await OpenAcmeAsync();
        var (_, first) = await settings.SetWebhookAsync(Acme, Hooks, None);

        var removed = await settings.RemoveWebhookAsync(Acme, None);
        var again = await settings.RemoveWebhookAsync(Acme, None);

        Assert.Null(removed.Webhook);
        Assert.Equal(new MerchantAction(3, MerchantActionKind.WebhookRemoved, Acme, null, "https://shop.example.com", Start), removed.History[^1]);
        Assert.Equal(3, again.History.Count);
        Assert.Equal("NO_WEBHOOK", await RefusalAsync(() => settings.ReplaceWebhookSecretAsync(Acme, None)));

        var (_, second) = await settings.SetWebhookAsync(Acme, Hooks, None);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task WhereCustomersReturnTo_IsSetAndRemoved()
    {
        var settings = await OpenAcmeAsync();

        var set = await settings.SetReturnUrlAsync(Acme, "https://Shop.example.com/thanks?from=pay", None);
        var same = await settings.SetReturnUrlAsync(Acme, "https://shop.example.com/thanks?from=pay", None);
        Assert.Equal("https://shop.example.com/thanks?from=pay", (await GetAsync()).Details.ReturnUrl);
        Assert.Equal(new MerchantAction(2, MerchantActionKind.ReturnUrlSet, Acme, null, "https://shop.example.com/thanks?from=pay", Start), set.History[^1]);
        Assert.Equal(2, same.History.Count);

        var removed = await settings.RemoveReturnUrlAsync(Acme, None);
        var again = await settings.RemoveReturnUrlAsync(Acme, None);
        Assert.Null((await GetAsync()).Details.ReturnUrl);
        Assert.Equal(new MerchantAction(3, MerchantActionKind.ReturnUrlRemoved, Acme, null, "https://shop.example.com/thanks?from=pay", Start), removed.History[^1]);
        Assert.Equal(3, again.History.Count);
    }

    [Fact]
    public async Task AUrlOnOnesOwnMachine_IsTakenOnlyWhereTheSettingsAllowIt()
    {
        var settings = await OpenAcmeAsync();

        Assert.Equal("INVALID_URL", await RefusalAsync(() => settings.SetWebhookAsync(Acme, "http://localhost:9000/hooks", None)));
        Assert.Equal("INVALID_URL", await RefusalAsync(() => settings.SetReturnUrlAsync(Acme, "http://localhost:9000/thanks", None)));
        Assert.Single((await GetAsync()).History);

        var local = Settings(new MerchantSettingsOptions { AllowLocalUrls = true });
        Assert.Equal("http://localhost:9000/hooks", (await local.SetWebhookAsync(Acme, "http://localhost:9000/hooks", None)).Merchant.Webhook!.Url);
        Assert.Equal("http://localhost:9000/thanks", (await local.SetReturnUrlAsync(Acme, "http://localhost:9000/thanks", None)).Details.ReturnUrl);
    }

    [Fact]
    public async Task ASuspendedMerchant_MakesThingsSafer_AndOpensNothingNew()
    {
        var settings = await OpenAcmeAsync();
        var (_, first) = await settings.SetWebhookAsync(Acme, Hooks, None);
        await settings.SetReturnUrlAsync(Acme, "https://shop.example.com/thanks", None);
        await _store.VerifyBusinessAsync(Acme, _time.GetUtcNow());
        await Registry().ActivateAsync(Acme, "asha", Why, None);
        await Registry().SuspendAsync(Acme, "asha", "Under investigation.", None);

        Assert.Equal("MERCHANT_SUSPENDED", await RefusalAsync(() => settings.SetWebhookAsync(Acme, "https://elsewhere.example.com/", None)));
        Assert.Equal("MERCHANT_SUSPENDED", await RefusalAsync(() => settings.SetReturnUrlAsync(Acme, "https://elsewhere.example.com/", None)));

        var (_, second) = await settings.ReplaceWebhookSecretAsync(Acme, None); // one that got out must not stay in use
        Assert.NotEqual(first, second);
        Assert.Null((await settings.RemoveWebhookAsync(Acme, None)).Webhook);
        Assert.Null((await settings.RemoveReturnUrlAsync(Acme, None)).Details.ReturnUrl);
    }

    [Fact]
    public async Task StaffTakeAwayWhatAMerchantSet_AndSayWhy()
    {
        var settings = await OpenAcmeAsync();
        var registry = Registry();
        await settings.SetWebhookAsync(Acme, Hooks, None);
        await settings.SetReturnUrlAsync(Acme, "https://shop.example.com/thanks", None);

        foreach (var reason in new[] { null, " " })
        {
            Assert.Equal("REASON_REQUIRED", await RefusalAsync(() => registry.RemoveWebhookByReviewerAsync(Acme, "asha", reason, None)));
            Assert.Equal("REASON_REQUIRED", await RefusalAsync(() => registry.RemoveReturnUrlByReviewerAsync(Acme, "asha", reason, None)));
        }

        Assert.Equal(3, (await GetAsync()).History.Count);

        var stopped = await registry.RemoveWebhookByReviewerAsync(Acme, "asha", "Not the merchant's site.", None);
        var cut = await registry.RemoveReturnUrlByReviewerAsync(Acme, "ravi", "Leads somewhere else.", None);

        Assert.Null(cut.Webhook);
        Assert.Null(cut.Details.ReturnUrl);
        Assert.Equal(new MerchantAction(4, MerchantActionKind.WebhookRemoved, "asha", "Not the merchant's site.", "https://shop.example.com", Start), stopped.History[^1]);
        Assert.Equal(new MerchantAction(5, MerchantActionKind.ReturnUrlRemoved, "ravi", "Leads somewhere else.", "https://shop.example.com/thanks", Start), cut.History[^1]);
        Assert.Equal("REASON_REQUIRED", await RefusalAsync(() => registry.RemoveWebhookByReviewerAsync(Acme, "asha", null, None))); // also when there is none
        Assert.Equal(5, (await registry.RemoveWebhookByReviewerAsync(Acme, "asha", "Again.", None)).History.Count);
    }

    [Fact]
    public async Task TheKeptSecrets_AreListedByWhatTheyAreFor_AndReplacedOneByOne()
    {
        var settings = await OpenAcmeAsync();
        await settings.SetWebhookAsync(Acme, Hooks, None);
        var merchant = await GetAsync();
        merchant.Invite(Guid.NewGuid(), new string('a', 64), Start.AddDays(1), "asha", Why, Start);
        merchant.SetSignIn(new string('a', 64), Guid.NewGuid(), "a password's hash", "an authenticator's key", Start);
        await _store.SaveAsync(merchant, None);

        var listed = await _store.ListSecretsAsync(None);

        Assert.Equal(
            [
                new KeptSecret(MerchantSecrets.Authenticator(Acme), merchant.SignIn!.SignInId, "an authenticator's key"),
                new KeptSecret(MerchantSecrets.Webhook(Acme), merchant.Webhook!.WebhookId, merchant.Webhook.Secret),
            ],
            listed);
        Assert.True(await _store.ReplaceSecretAsync(listed[1], "the same secret, under another key", None));
        Assert.False(await _store.ReplaceSecretAsync(listed[1], "too late", None)); // it holds other text now
        var after = await GetAsync();
        Assert.Equal(
            ("an authenticator's key", "the same secret, under another key", merchant.Version),
            (after.SignIn!.AuthenticatorKey, after.Webhook!.Secret, after.Version));
        Assert.True(await _store.ReplaceSecretAsync(listed[0], "the same key, under another", None));
        Assert.False(await _store.ReplaceSecretAsync(listed[0], "too late", None));
        Assert.Equal("the same key, under another", (await GetAsync()).SignIn!.AuthenticatorKey);
    }

    [Fact]
    public async Task ThereIsNothingToSet_ForAMerchantTheGatewayDoesNotKeep()
    {
        var settings = await OpenAcmeAsync();

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => settings.SetWebhookAsync("globex-tea", Hooks, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => settings.SetReturnUrlAsync("globex-tea", Hooks, None));
    }

    [Theory]
    [InlineData(false, "http://127.0.0.1:5080", true)]
    [InlineData(false, "https://pay.example.com", true)]
    [InlineData(true, "http://127.0.0.1:5080", true)]
    [InlineData(true, "http://localhost:5080", true)]
    [InlineData(true, "https://pay.example.com", false)]
    public void LocalUrls_AreForAGatewayOnOnesOwnMachine(bool allowed, string baseUrl, bool starts)
    {
        var validator = new MerchantSettingsOptionsValidator(Options.Create(new CheckoutOptions { BaseUrl = new Uri(baseUrl) }));

        var result = validator.Validate(null, new MerchantSettingsOptions { AllowLocalUrls = allowed });

        Assert.Equal(starts, result.Succeeded);
        Assert.Equal(!starts, result.FailureMessage?.Contains("Gateway:MerchantSettings:AllowLocalUrls", StringComparison.Ordinal) ?? false);
    }

    [Fact]
    public void AGatewayAddressThatWillNotDo_IsReportedByTheCheckoutAlone()
    {
        var validator = new MerchantSettingsOptionsValidator(new RefusedCheckoutOptions());

        Assert.True(validator.Validate(null, new MerchantSettingsOptions { AllowLocalUrls = true }).Succeeded);
    }

    private async Task<MerchantOwnSettings> OpenAcmeAsync()
    {
        await Registry().OpenAsync(Acme, "Acme Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, None);
        return Settings(new MerchantSettingsOptions());
    }

    private MerchantOwnSettings Settings(MerchantSettingsOptions options) => new(Registry(), _protector, Options.Create(options));

    private MerchantRegistry Registry() =>
        new(_store, new AnyMerchant(Options.Create(new RiskOptions())), Options.Create(new ReviewerAccessOptions()), new InMemoryOrderLocks(), _time);

    private async Task<Merchant> GetAsync() => (await _store.FindAsync(Acme, None))!;

    private static async Task<string> RefusalAsync(Func<Task> change) => (await Assert.ThrowsAsync<GatewayRuleException>(change)).Code;

    /// <summary>The checkout's settings when its own check has refused them, which reading them then says each time.</summary>
    private sealed class RefusedCheckoutOptions : IOptions<CheckoutOptions>
    {
        public CheckoutOptions Value => throw new OptionsValidationException(CheckoutOptions.SectionName, typeof(CheckoutOptions), ["BaseUrl must be an address."]);
    }
}
