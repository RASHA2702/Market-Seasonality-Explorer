using FiatCryptoGateway.Api;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The merchants written in the gateway's settings, as the rest of the gateway sees them.</summary>
public sealed class ConfiguredMerchantsTests
{
    private const string Secret = "a-signing-secret-of-32-characters";

    [Fact]
    public void AMerchantWithNothingButAnId_IsOnTheStandardRules_UnderItsId()
    {
        var merchants = Merchants(new ApiKeyClient { ClientId = "plain" });

        Assert.Equal(new MerchantProfile("plain", "plain", MerchantTier.Standard, MerchantTerms.Standard), merchants.Find("plain"));
        Assert.Null(merchants.WebhookTarget("plain"));
        Assert.Null(merchants.Find("Plain"));
        Assert.Null(merchants.Find("other"));
        Assert.Null(merchants.WebhookTarget("other"));
    }

    [Fact]
    public void WhatTheSettingsSayAboutAMerchant_IsAllThere_AndOnlyForThatMerchant()
    {
        var acme = new ApiKeyClient
        {
            ClientId = "acme",
            DisplayName = "Acme Books",
            CheckoutReturnUrl = new Uri("https://acme.example/done"),
            WebhookUrl = new Uri("https://acme.example/hook"),
            WebhookSecret = Secret,
            Fees = new MerchantFeeSettings { ServiceFeeBasisPoints = 100, FixedFee = 2m, MinimumFee = 5m },
            SettlementSchedule = new SettlementScheduleSettings { Mode = SettlementMode.Daily, CutOff = "12:30", DelayDays = 1 },
        };
        var merchants = Merchants(new ApiKeyClient { ClientId = "plain" }, acme);

        var found = merchants.Find("acme")!;

        Assert.Equal(("Acme Books", MerchantTier.Verified, acme.CheckoutReturnUrl), (found.Name, found.Tier, found.CheckoutReturnUrl));
        Assert.Equal((100, 2m, 5m), (found.Terms.Fees.ServiceFeeBasisPoints, found.Terms.Fees.FixedFee, found.Terms.Fees.MinimumFee));
        Assert.Equal(new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(12, 30), 1), found.Terms.Schedule);
        Assert.Equal((acme.WebhookUrl, Secret), (merchants.WebhookTarget("acme")!.Url, merchants.WebhookTarget("acme")!.Secret));
        Assert.Equal(MerchantTier.Standard, merchants.Find("plain")!.Tier);
        Assert.Same(MerchantTerms.Standard, merchants.Find("plain")!.Terms);
    }

    [Fact]
    public void AFeeOrAScheduleAlone_LeavesTheOtherToTheGateway()
    {
        var merchants = Merchants(
            new ApiKeyClient { ClientId = "fees", Fees = new MerchantFeeSettings { FixedFee = 1m } },
            new ApiKeyClient { ClientId = "schedule", SettlementSchedule = new SettlementScheduleSettings { DelayDays = 3 } });

        Assert.Equal((true, false), (merchants.Find("fees")!.Terms.Fees.IsCustom, merchants.Find("fees")!.Terms.Schedule.IsCustom));
        Assert.Equal((false, true), (merchants.Find("schedule")!.Terms.Fees.IsCustom, merchants.Find("schedule")!.Terms.Schedule.IsCustom));
    }

    [Fact]
    public void AWebhookAddressWithoutASecret_IsNoWebhook()
    {
        var merchants = Merchants(new ApiKeyClient { ClientId = "half", WebhookUrl = new Uri("https://half.example/hook"), WebhookSecret = string.Empty });

        Assert.Null(merchants.WebhookTarget("half"));
    }

    private static ConfiguredMerchants Merchants(params ApiKeyClient[] clients)
    {
        var options = new ApiKeyOptions();
        foreach (var client in clients)
        {
            options.Clients.Add(client);
        }

        return new ConfiguredMerchants(Options.Create(options), Options.Create(new RiskOptions { VerifiedMerchants = "acme" }));
    }
}
