using FiatCryptoGateway.Application.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// Unsafe or invalid settings must stop the API at startup. These tests register exactly what the API registers
/// (its appsettings.json plus the test clients) and run the checks the host runs when it starts. They do not
/// start a host: a host that fails to start is disposed on another thread, which made such tests flaky.
/// </summary>
public sealed class StartupSettingsTests
{
    private const string WebhookSecret = "test-only-merchant-webhook-secret-0123456789";

    [Fact]
    public void TestSettings_PassEveryStartupCheck()
    {
        Validate();
    }

    [Theory]
    [InlineData("Gateway:Mode", "Production")]
    [InlineData("Gateway:AllowRealFundsMovement", "true")]
    public void ProductionSettings_StopStartup(string key, string value)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate((key, value)));

        Assert.Contains("sandbox-only", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Gateway:Providers:anypartner:Environment", "Live")]
    [InlineData("Gateway:Providers:anypartner:ApiKey", "sk_live_not_a_real_key")]
    public void LiveProviderSettings_StopStartup(string key, string value)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate((key, value)));

        Assert.DoesNotContain("sk_live_not_a_real_key", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedApiKeyHash_StopsStartup()
    {
        Assert.Throws<OptionsValidationException>(() => Validate(("Gateway:ApiKeys:Clients:0:KeySha256", "not-a-hash")));
    }

    [Theory]
    [InlineData("Gateway:Compliance:Countries", "IND")]
    [InlineData("Gateway:Webhooks:LeaseSeconds", "39")] // a notification that times out leaves too little to record it
    [InlineData("Gateway:Reconciliation:TimeZone", "Mars/Olympus_Mons")]
    [InlineData("Gateway:Reconciliation:RunAfterHour", "25")]
    [InlineData("Gateway:Settlement:CoolingOffHours", "-1")]
    [InlineData("Gateway:Checkout:BaseUrl", "http://pay.example.com")]
    [InlineData("Gateway:Checkout:LinkSecret", "too-short")]
    [InlineData("Gateway:ApiKeys:Clients:0:CheckoutReturnUrl", "http://merchant.example/return")]
    [InlineData("Gateway:Review:Reviewers:0:TotpSecret", "ABCDEFGH")]                          // far shorter than 160 bits
    [InlineData("Gateway:Review:SessionIdleMinutes", "0")]
    [InlineData("Gateway:MerchantSignIn:SessionIdleMinutes", "0")]
    [InlineData("Gateway:MerchantSignIn:InvitationDays", "31")]
    [InlineData("Gateway:Alerts:To", "ops@example.com")]                                         // no sender or mail server
    [InlineData("Gateway:Alerts:CheckIntervalMinutes", "0")]
    [InlineData("Gateway:Proxy:TrustedNetworks", "0.0.0.0/0")]                                  // trusting everyone lets anyone spoof
    [InlineData("Gateway:Proxy:TrustedNetworks", "172.30.10.0/24, caddy")]
    [InlineData("Gateway:ApiKeys:Clients:0:DisplayName", " ")]
    [InlineData("Gateway:Settlement:Networks", "polygon,mars")]
    [InlineData("Gateway:Fiat:Provider", "7")]                                                   // a number that is no provider
    [InlineData("Gateway:Processor:AttemptWindowMinutes", "0")]
    [InlineData("Gateway:Processor:TransferWindowMinutes", "0")]
    [InlineData("Gateway:Processor:AuthenticationTries", "11")]
    [InlineData("Gateway:Processor:MaxAttemptsPerOrder", "0")]
    [InlineData("Gateway:Processor:StuckAfterSeconds", "1")]
    [InlineData("Gateway:Processor:AuthorizationLapseHours", "0")]
    [InlineData("Gateway:Processor:SweepBatchSize", "0")]
    [InlineData("Gateway:Risk:AllowedCurrencies", "rupees")]
    [InlineData("Gateway:Risk:MaxPaymentAmount", "0")]
    [InlineData("Gateway:Risk:VerifiedMaxPaymentAmount", "100")]  // lower than the cap for everyone else
    [InlineData("Gateway:Risk:MerchantDailyLimit", "100")]        // lower than one payment may be
    [InlineData("Gateway:Risk:MaxTriesPerInstrument", "0")]
    [InlineData("Gateway:Risk:MerchantWindowMinutes", "1441")]
    [InlineData("Gateway:Risk:AllowedCardIssuerCountries", "in")]
    [InlineData("Gateway:Risk:AllowedCardIssuerCountries", "IND")]
    [InlineData("Gateway:Risk:HoldPaymentsFromAmount", "25000.01")]              // above the cap: nothing could be held for its size
    [InlineData("Gateway:Risk:HoldAfterDeclines", "0")]
    [InlineData("Gateway:Pricing:GstBasisPoints", "-1")]
    [InlineData("Gateway:Pricing:GstBasisPoints", "5001")]
    [InlineData("Gateway:Pricing:FixedServiceFee", "-0.01")]
    [InlineData("Gateway:Pricing:FixedServiceFee", "10000.01")]
    [InlineData("Gateway:Pricing:FixedServiceFee", "2.005")]                                     // smaller than a paisa
    [InlineData("Gateway:Pricing:MinimumServiceFee", "-0.01")]
    [InlineData("Gateway:Pricing:MinimumServiceFee", "10000.01")]
    [InlineData("Gateway:Pricing:MinimumServiceFee", "2.005")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:ServiceFeeBasisPoints", "-1")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:ServiceFeeBasisPoints", "10000")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "-0.01")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "10000.01")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "1.005")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:MinimumFee", "-0.01")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:MinimumFee", "10000.01")]
    [InlineData("Gateway:ApiKeys:Clients:0:Fees:MinimumFee", "1.005")]
    [InlineData("Gateway:Settlement:Schedule:Mode", "7")]                                        // a number that is no mode
    [InlineData("Gateway:Settlement:Schedule:CutOff", "24:00")]
    [InlineData("Gateway:Settlement:Schedule:CutOff", "9:30")]                                   // one digit for the hour
    [InlineData("Gateway:Settlement:Schedule:CutOff", "12:30:15")]                               // seconds
    [InlineData("Gateway:Settlement:Schedule:CutOff", "midday")]
    [InlineData("Gateway:Settlement:Schedule:DelayDays", "-1")]
    [InlineData("Gateway:Settlement:Schedule:DelayDays", "31")]
    [InlineData("Gateway:ApiKeys:Clients:0:SettlementSchedule:Mode", "7")]
    [InlineData("Gateway:ApiKeys:Clients:0:SettlementSchedule:CutOff", "12:60")]
    [InlineData("Gateway:ApiKeys:Clients:0:SettlementSchedule:CutOff", "1230")]
    [InlineData("Gateway:ApiKeys:Clients:0:SettlementSchedule:DelayDays", "-1")]
    [InlineData("Gateway:ApiKeys:Clients:0:SettlementSchedule:DelayDays", "31")]
    [InlineData("Gateway:Alerts:StuckPaymentAfterMinutes", "4")]
    [InlineData("Gateway:Alerts:LapsedApprovalReportDays", "0")]
    [InlineData("Gateway:Alerts:DepositUnconfirmedAfterMinutes", "9")]
    [InlineData("Gateway:Alerts:DepositUnconfirmedAfterMinutes", "1441")]
    [InlineData("Gateway:Alerts:RupeePayoutUnconfirmedAfterMinutes", "9")]
    [InlineData("Gateway:Alerts:RupeePayoutUnconfirmedAfterMinutes", "1441")]
    [InlineData("Gateway:Alerts:DisputeDeadlineWarnHours", "0")]
    [InlineData("Gateway:Alerts:DisputeDeadlineWarnHours", "169")]
    [InlineData("Gateway:Alerts:RefundPendingAfterMinutes", "9")]
    [InlineData("Gateway:Alerts:RefundPendingAfterMinutes", "1441")]
    [InlineData("Gateway:RupeeSettlement:SpreadBasisPoints", "2001")]
    [InlineData("Gateway:RupeeSettlement:Rails", "Upi:1-100000")]                                // no charge given
    [InlineData("Gateway:RupeeSettlement:Rails", "Cheque:1-100000:0")]                           // not a payout network
    [InlineData("Gateway:RupeeSettlement:Rails", "Upi:1-100000.005:0")]                          // smaller than a paisa
    [InlineData("Gateway:RupeeSettlement:PayoutRetryMinutes", "0")]
    [InlineData("Gateway:RupeeSettlement:MaximumPayoutAttempts", "21")]
    [InlineData("Gateway:Refunds:WindowDays", "0")]
    [InlineData("Gateway:Refunds:WindowDays", "541")]
    [InlineData("Gateway:Refunds:MaxOwedByMerchant", "0")]
    [InlineData("Gateway:Refunds:MaxOwedByMerchant", "10000000.01")]
    [InlineData("Gateway:Refunds:MaxOwedByMerchant", "50000.005")]                              // smaller than a paisa
    [InlineData("Gateway:Wallet:AppFolder", "no-such-folder")]
    public void InvalidLimitsOrDeliverySettings_StopStartup(string key, string value)
    {
        Assert.Throws<OptionsValidationException>(() => Validate((key, value)));
    }

    [Theory]
    [InlineData("Gateway:Alerts:DisputeDeadlineWarnHours", "0")]
    [InlineData("Gateway:Alerts:RefundPendingAfterMinutes", "9")]
    public void ACardAlertSettingOutOfRange_StopsStartup_AndTheRefusalNamesTheSettingsAndTheirRanges(string key, string value)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate((key, value)));

        Assert.Contains("DisputeDeadlineWarnHours must be 1 to 168", exception.Message, StringComparison.Ordinal);
        Assert.Contains("RefundPendingAfterMinutes 10 to 1440", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefundSettings_AreAcceptedAtTheirLimits()
    {
        Validate(("Gateway:Refunds:WindowDays", "1"), ("Gateway:Refunds:MaxOwedByMerchant", "0.01"));
        Validate(("Gateway:Refunds:WindowDays", "540"), ("Gateway:Refunds:MaxOwedByMerchant", "10000000"));
    }

    [Fact]
    public void FeeSettings_AreAcceptedAtTheirLimits()
    {
        Validate(
            ("Gateway:Pricing:FixedServiceFee", "10000"), ("Gateway:Pricing:MinimumServiceFee", "0.01"),
            ("Gateway:ApiKeys:Clients:0:Fees:ServiceFeeBasisPoints", "0"),
            ("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "10000"),
            ("Gateway:ApiKeys:Clients:0:Fees:MinimumFee", "0"));
        Validate(("Gateway:ApiKeys:Clients:0:Fees:ServiceFeeBasisPoints", "9999"), ("Gateway:ApiKeys:Clients:0:Fees:FixedFee", "0.01"));
    }

    [Fact]
    public void ScheduleSettings_AreAcceptedAtTheirLimits()
    {
        Validate(
            ("Gateway:Settlement:Schedule:Mode", "Daily"),
            ("Gateway:Settlement:Schedule:CutOff", "23:59"),
            ("Gateway:Settlement:Schedule:DelayDays", "30"),
            ("Gateway:ApiKeys:Clients:0:SettlementSchedule:Mode", "Immediate"),
            ("Gateway:ApiKeys:Clients:0:SettlementSchedule:CutOff", "00:00"),
            ("Gateway:ApiKeys:Clients:0:SettlementSchedule:DelayDays", "0"));
        Validate(("Gateway:ApiKeys:Clients:1:SettlementSchedule:Mode", "daily"), ("Gateway:ApiKeys:Clients:1:SettlementSchedule:DelayDays", "30"));
    }

    [Fact]
    public void ASettlementScheduleThatIsWrong_StopsStartup_AndTheRefusalNamesWhereItIs()
    {
        var gateway = Assert.Throws<OptionsValidationException>(() => Validate(("Gateway:Settlement:Schedule:CutOff", "noon")));
        var merchant = Assert.Throws<OptionsValidationException>(() => Validate(
            ("Gateway:ApiKeys:Clients:1:SettlementSchedule:DelayDays", "40"),
            ("Gateway:ApiKeys:Clients:1:SettlementSchedule:CutOff", "7:00")));

        Assert.Contains("Settlement Schedule: CutOff must be a time of day in UTC written HH:mm", gateway.Message, StringComparison.Ordinal);
        Assert.Contains("'noon'", gateway.Message, StringComparison.Ordinal);
        Assert.Contains("'client-b'", merchant.Message, StringComparison.Ordinal);
        Assert.Contains("SettlementSchedule", merchant.Message, StringComparison.Ordinal);
        Assert.Contains("DelayDays", merchant.Message, StringComparison.Ordinal);
        Assert.Contains("CutOff", merchant.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMerchantsFeeTermsOutOfRange_StopStartup_AndTheRefusalNamesTheMerchantAndTheSetting()
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate(
            ("Gateway:ApiKeys:Clients:1:Fees:ServiceFeeBasisPoints", "10000"),
            ("Gateway:ApiKeys:Clients:1:Fees:MinimumFee", "-5")));

        Assert.Contains("'client-b'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ServiceFeeBasisPoints", exception.Message, StringComparison.Ordinal);
        Assert.Contains("MinimumFee", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RupeeSettlementSettings_AreReadFromConfiguration_AndAcceptedWhenTheyMakeSense()
    {
        Validate(
            ("Gateway:RupeeSettlement:SpreadBasisPoints", "75"),
            ("Gateway:RupeeSettlement:Rails", "Upi:1-100000:0, Imps:1-500000:5"),
            ("Gateway:RupeeSettlement:PayoutRetryMinutes", "30"),
            ("Gateway:RupeeSettlement:MaximumPayoutAttempts", "3"));
    }

    [Fact]
    public void AProviderNameThatIsNone_StopsStartup()
    {
        var exception = Assert.ThrowsAny<Exception>(() => Validate(("Gateway:Fiat:Provider", "Banana")));

        Assert.Contains("Provider", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Processor")]
    [InlineData("SandboxPartner")]
    public void EitherWayOfCollectingRupees_IsAccepted(string provider)
    {
        Validate(("Gateway:Fiat:Provider", provider));
    }

    [Fact]
    public void MerchantWebhook_WithHttpsAndALongSecret_IsAccepted()
    {
        Validate(
            ("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks"),
            ("Gateway:ApiKeys:Clients:0:WebhookSecret", WebhookSecret));
    }

    [Theory]
    [InlineData("http://merchant.example/hooks", WebhookSecret)]            // plain HTTP to another machine
    [InlineData("https://merchant.example/hooks", "too-short")]             // secret under 32 characters
    [InlineData("https://user:password@merchant.example/hooks", WebhookSecret)]
    [InlineData("https://merchant.example/hooks", null)]                    // URL without a secret
    [InlineData(null, WebhookSecret)]                                       // secret without a URL
    public void InvalidWebhookSettings_StopStartup(string? url, string? secret)
    {
        var settings = new List<(string, string)>();
        if (url is not null)
        {
            settings.Add(("Gateway:ApiKeys:Clients:0:WebhookUrl", url));
        }

        if (secret is not null)
        {
            settings.Add(("Gateway:ApiKeys:Clients:0:WebhookSecret", secret));
        }

        var exception = Assert.Throws<OptionsValidationException>(() => Validate([.. settings]));

        Assert.DoesNotContain(WebhookSecret, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalHttpWebhook_IsAcceptedForTesting()
    {
        Validate(
            ("Gateway:ApiKeys:Clients:0:WebhookUrl", "http://localhost:9000/hooks"),
            ("Gateway:ApiKeys:Clients:0:WebhookSecret", WebhookSecret));
    }

    [Fact]
    public void MerchantsOwnLocalUrls_AreOnlyForAGatewayOnOnesOwnMachine()
    {
        Validate(("Gateway:MerchantSettings:AllowLocalUrls", "true"));

        var exception = Assert.Throws<OptionsValidationException>(() => Validate(
            ("Gateway:MerchantSettings:AllowLocalUrls", "true"), ("Gateway:Checkout:BaseUrl", "https://pay.example.com")));

        Assert.Contains("Gateway:MerchantSettings:AllowLocalUrls is only for a gateway on your own machine", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CompleteAlertSettings_PassStartup()
    {
        Validate(
            ("Gateway:Alerts:To", "ops@example.com, compliance@example.com"),
            ("Gateway:Alerts:From", "gateway@example.com"),
            ("Gateway:Alerts:Smtp:Host", "smtp.example.com"),
            ("Gateway:Alerts:Smtp:Username", "gateway@example.com"),
            ("Gateway:Alerts:Smtp:Password", "not a real password"),
            ("Gateway:Alerts:ConsoleUrl", "https://pay.example.com/review"));
    }

    [Fact]
    public void UnencryptedMailToAnotherMachine_StopsStartup()
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate(
            ("Gateway:Alerts:To", "ops@example.com"),
            ("Gateway:Alerts:From", "gateway@example.com"),
            ("Gateway:Alerts:Smtp:Host", "smtp.example.com"),
            ("Gateway:Alerts:Smtp:Username", "gateway@example.com"),
            ("Gateway:Alerts:Smtp:Password", "not a real password"),
            ("Gateway:Alerts:Smtp:Security", "None")));

        Assert.Contains("unencrypted", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not a real password", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewerApiKey_StopsStartup()
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate(
            ("Gateway:ApiKeys:Clients:2:ClientId", "old-reviewer-key"),
            ("Gateway:ApiKeys:Clients:2:KeySha256", GatewayApiFactory.Sha256Hex("test-only-old-reviewer-key")),
            ("Gateway:ApiKeys:Clients:2:Role", "Reviewer")));

        Assert.Contains("reviewer account", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewerNamedLikeAMerchant_StopsStartup()
    {
        Assert.Throws<OptionsValidationException>(() => Validate(("Gateway:Review:Reviewers:0:Username", "client-a")));
    }

    [Fact]
    public void WeakReviewerPasswordHash_StopsStartup()
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validate(
            ("Gateway:Review:Reviewers:0:PasswordHash", PasswordHashing.Hash(TestReviewer.Password, iterations: 100_000))));

        Assert.Contains("PasswordHash", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pbkdf2-sha256:", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Runs every startup check on the API's registrations with these settings.</summary>
    private static void Validate(params (string Key, string Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Gateway:ApiKeys:Clients:0:ClientId"] = "client-a",
            ["Gateway:ApiKeys:Clients:0:KeySha256"] = GatewayApiFactory.Sha256Hex(GatewayApiFactory.ClientAKey),
            ["Gateway:ApiKeys:Clients:1:ClientId"] = "client-b",
            ["Gateway:ApiKeys:Clients:1:KeySha256"] = GatewayApiFactory.Sha256Hex(GatewayApiFactory.ClientBKey),
        };
        foreach (var (key, value) in TestReviewer.Settings)
        {
            settings[key] = value;
        }

        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepositoryRoot(), "src", "FiatCryptoGateway.Api", "appsettings.json"), optional: false, reloadOnChange: false)
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGatewayApi(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FiatCryptoGateway.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
