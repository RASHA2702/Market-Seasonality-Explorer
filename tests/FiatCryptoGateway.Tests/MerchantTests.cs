using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>The account of a merchant the gateway keeps: what may be done to it, by whom, and what is remembered.</summary>
public sealed class MerchantTests
{
    private const string Why = "Agreement signed on 20 December.";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ANewAccount_IsOnboarding_OnTheStandardLimits_WithNoKeys_AndSaysWhoOpenedItAndWhy()
    {
        var merchant = Merchant.Open("acme-books", "Acme Books", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Now);

        Assert.Equal(
            new MerchantDetails(
                "acme-books", "Acme Books", MerchantStatus.Onboarding, MerchantTier.Standard, MerchantFeeTerms.None, MerchantScheduleTerms.None, Now),
            merchant.Details);
        Assert.Empty(merchant.Keys);
        Assert.Equal(0, merchant.Version);
        Assert.Equal(
            new MerchantAction(1, MerchantActionKind.Opened, "asha", Why, "Acme Books. Fees: the gateway's. Payouts: the gateway's schedule.", Now),
            Assert.Single(merchant.History));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("a-1")]
    [InlineData("acme-books-2")]
    [InlineData("gatewaybooks")]
    [InlineData("sandboxshop")]
    [InlineData("a123456789012345678901234567890123456789012345678901234567890123")] // 64 characters
    public void AMerchantId_IsLowercaseWordsAndDigitsJoinedByHyphens(string id)
    {
        Assert.Equal(id, Open(id).ClientId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("Acme")]
    [InlineData("1acme")]
    [InlineData("-acme")]
    [InlineData("acme-")]
    [InlineData("acme books")]
    [InlineData("acme.books")]
    [InlineData("acme\n")]
    [InlineData("acmé")]
    [InlineData("a1234567890123456789012345678901234567890123456789012345678901234")] // 65 characters
    public void AnyOtherId_IsRefused(string? id)
    {
        Assert.Equal("INVALID_MERCHANT_ID", Assert.Throws<GatewayRuleException>(() => Open(id)).Code);
    }

    [Theory]
    [InlineData("gateway")]
    [InlineData("gateway-processor")]
    [InlineData("sandbox-custody")]
    [InlineData("system")]
    [InlineData("owing")]
    public void ANameTheGatewayUsesItself_IsNotGivenToAMerchant(string id)
    {
        Assert.Equal("MERCHANT_ID_TAKEN", Assert.Throws<GatewayRuleException>(() => Open(id)).Code);
    }

    [Theory]
    [InlineData("Acme Books")]
    [InlineData("आचार्य पुस्तकालय")]
    [InlineData("ന്\u200Dമ ബുക്സ്")] // written with one of the two joiners
    [InlineData("ಸಾಫ್ಟ್\u200Cವೇರ್")] // written with the other
    [InlineData("Café & Co. #1 (Pune)")]
    [InlineData("🙂")]
    public void AName_IsAnythingAPersonCanRead(string name)
    {
        Assert.True(MerchantIds.IsValidName(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Acme")]
    [InlineData("Acme ")]
    [InlineData("Acme\nBooks")]
    [InlineData("Acme\u202Eskoob")] // turns the rest of the text around
    [InlineData("Acme\u200BBooks")] // a space nobody can see
    [InlineData("Acme\u2028Books")] // a new line
    [InlineData("Acme\u2029Books")] // a new paragraph
    [InlineData("Acme\uE000")]
    [InlineData("Acme\uFFFD")]
    [InlineData("Acme\u0378")] // no such character
    public void ANameThatHidesSomething_IsRefused(string? name)
    {
        Assert.False(MerchantIds.IsValidName(name));
        Assert.Equal(
            "INVALID_MERCHANT_NAME",
            Refused(() => Merchant.Open("acme", name, MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Now)));
        var merchant = Open();
        Assert.Equal("INVALID_MERCHANT_NAME", Refused(() => merchant.Rename(name, "asha", Why, Now)));
        Assert.Equal("Acme", merchant.Details.Name);
        Assert.Single(merchant.History);
    }

    [Fact]
    public void AName_HasAtMostAHundredCharacters_AndNoHalfCharacter()
    {
        Assert.True(MerchantIds.IsValidName(new string('a', 100)));
        Assert.False(MerchantIds.IsValidName(new string('a', 101)));
        Assert.False(MerchantIds.IsValidName("Acme \ud83d"));
    }

    [Fact]
    public void TheStatus_MovesOneStepAtATime()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        Assert.Equal("MERCHANT_NOT_ACTIVE", Refused(() => merchant.Suspend("asha", Why, Now)));
        Assert.Equal("MERCHANT_NOT_SUSPENDED", Refused(() => merchant.Resume("asha", Why, Now)));

        merchant.Activate("asha", Why, Now);
        Assert.Equal(MerchantStatus.Active, merchant.Status);
        Assert.Equal("MERCHANT_NOT_ONBOARDING", Refused(() => merchant.Activate("asha", Why, Now)));
        Assert.Equal("MERCHANT_NOT_SUSPENDED", Refused(() => merchant.Resume("asha", Why, Now)));

        merchant.Suspend("ravi", "Complaints from customers.", Now.AddDays(1));
        Assert.Equal(MerchantStatus.Suspended, merchant.Status);
        Assert.Equal("MERCHANT_NOT_ONBOARDING", Refused(() => merchant.Activate("asha", Why, Now)));
        Assert.Equal("MERCHANT_NOT_ACTIVE", Refused(() => merchant.Suspend("asha", Why, Now)));

        merchant.Resume("asha", "Settled with the customers.", Now.AddDays(2));
        Assert.Equal(MerchantStatus.Active, merchant.Status);
        Assert.Equal(
            [
                (3, MerchantActionKind.Activated, "asha", Why, Now),
                (4, MerchantActionKind.Suspended, "ravi", "Complaints from customers.", Now.AddDays(1)),
                (5, MerchantActionKind.Resumed, "asha", "Settled with the customers.", Now.AddDays(2)),
            ],
            merchant.History.Skip(2).Select(action => (action.Sequence, action.Kind, action.Actor, action.Reason!, action.OccurredAt)));
    }

    [Fact]
    public void EveryChangeByStaff_NeedsAReason_AndChangesNothingWithoutOne()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        var before = merchant.Details;
        string?[] missing = [null, "", "  ", new string('x', Merchant.MaxReasonLength + 1)];
        foreach (var reason in missing)
        {
            Assert.Equal(
                "REASON_REQUIRED",
                Refused(() => Merchant.Open("acme", "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", reason, Now)));
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.Activate("asha", reason, Now)));
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.Rename("Other", "asha", reason, Now)));
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.SetTier(MerchantTier.Verified, "asha", reason, Now)));
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.SetTier(MerchantTier.Standard, "asha", reason, Now))); // even when it changes nothing
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.SetTerms(new(100), MerchantScheduleTerms.None, "asha", reason, Now)));
        }

        Assert.Equal(before, merchant.Details);
        Assert.Equal(2, merchant.History.Count);

        merchant.Activate("asha", new string('x', Merchant.MaxReasonLength), Now);
        foreach (var reason in missing)
        {
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.Suspend("asha", reason, Now)));
        }

        merchant.Suspend("asha", Why, Now);
        foreach (var reason in missing)
        {
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.Resume("asha", reason, Now)));
        }

        Assert.Equal(MerchantStatus.Suspended, merchant.Status);
        Assert.Equal(4, merchant.History.Count);
    }

    [Fact]
    public void TheNameTheLimitsAndTheTerms_AreSetByStaff_AndTheHistorySaysToWhat()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        var fees = new MerchantFeeTerms(150, 2m, 5.5m);
        var schedule = new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(12, 30), 1);

        Assert.True(merchant.Rename("Acme Books and Music", "asha", "Corrected.", Now));
        Assert.True(merchant.SetTier(MerchantTier.Verified, "asha", "Full checks passed.", Now));
        Assert.True(merchant.SetTerms(fees, schedule, "asha", "Agreed on 21 December.", Now));

        Assert.Equal(
            new MerchantDetails("acme", "Acme Books and Music", MerchantStatus.Onboarding, MerchantTier.Verified, fees, schedule, Now), merchant.Details);
        Assert.Equal(
            [
                (MerchantActionKind.Renamed, "Acme Books and Music"),
                (MerchantActionKind.TierChanged, "Verified"),
                (MerchantActionKind.TermsChanged, "Fees: 1.50%, fixed fee ₹2.00, minimum fee ₹5.50. Payouts: daily, cut-off 12:30 UTC, 1 day after the cut-off."),
            ],
            merchant.History.Skip(2).Select(action => (action.Kind, action.Detail!)));
    }

    [Fact]
    public void ATermThatIsLeftOut_BecomesTheGatewaysRule_AndTheWordsSayWhatIsLeft()
    {
        var merchant = Merchant.Open(
            "acme", "Acme", new MerchantFeeTerms(0), new MerchantScheduleTerms(SettlementMode.Immediate, DelayDays: 2), "asha", Why, Now);
        Assert.Equal("Acme. Fees: 0.00%. Payouts: at once, 2 days after the cut-off.", merchant.History[0].Detail);

        Assert.True(merchant.SetTerms(MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", "Back to standard.", Now));

        Assert.False(merchant.Details.Fees.IsCustom || merchant.Details.Schedule.IsCustom);
        Assert.Equal("Fees: the gateway's. Payouts: the gateway's schedule.", merchant.History[1].Detail);
    }

    [Fact]
    public void SettingWhatIsAlreadySo_RecordsNothing()
    {
        var merchant = Open();

        Assert.False(merchant.Rename("Acme", "asha", Why, Now));
        Assert.False(merchant.SetTier(MerchantTier.Standard, "asha", Why, Now));
        Assert.False(merchant.SetTerms(new MerchantFeeTerms(), new MerchantScheduleTerms(), "asha", Why, Now));
        Assert.Single(merchant.History);
    }

    [Fact]
    public void TermsTheGatewayCannotUse_AreRefusedWithEveryProblem()
    {
        var merchant = Open();

        var refusal = Assert.Throws<GatewayRuleException>(
            () => merchant.SetTerms(new MerchantFeeTerms(10_000, 1.234m), new MerchantScheduleTerms(DelayDays: 31), "asha", Why, Now));

        Assert.Equal("INVALID_MERCHANT_TERMS", refusal.Code);
        Assert.Contains("ServiceFeeBasisPoints", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("FixedFee", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("DelayDays", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(
            "INVALID_MERCHANT_TERMS",
            Refused(() => Merchant.Open("acme", "Acme", new MerchantFeeTerms(-1), MerchantScheduleTerms.None, "asha", Why, Now)));
        Assert.False(merchant.Details.Fees.IsCustom);
        Assert.Throws<ArgumentOutOfRangeException>(() => merchant.SetTier((MerchantTier)9, "asha", Why, Now));
    }

    [Fact]
    public void AKey_IsKeptAsItsHash_WithItsLastCharactersAndWhoMadeIt()
    {
        var merchant = Open();
        var id = Guid.NewGuid();

        var key = merchant.AddKey(id, Hash('a'), "x9Zk", "Website", Now);

        Assert.Equal(new MerchantApiKey(id, Hash('a'), "x9Zk", "Website", Now, "acme"), key);
        Assert.True(key.IsActive);
        Assert.Same(key, Assert.Single(merchant.Keys));
        Assert.Equal(new MerchantAction(2, MerchantActionKind.KeyCreated, "acme", null, "Key ending x9Zk (Website)", Now), merchant.History[1]);
    }

    [Fact]
    public void ARevokedKey_StaysOnRecord_AndRevokingItAgainChangesNothing()
    {
        var merchant = Open();
        var id = merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk", null, Now).KeyId;
        var other = merchant.AddKey(Guid.NewGuid(), Hash('b'), "b7Qp", null, Now);

        var revoked = merchant.RevokeKey(id, "asha", "Seen in a public place.", Now.AddHours(1));
        var again = merchant.RevokeKey(id, "acme", null, Now.AddHours(2));

        Assert.False(revoked.IsActive);
        Assert.Equal((Now.AddHours(1), "asha"), (revoked.RevokedAt!.Value, revoked.RevokedBy));
        Assert.Same(revoked, again);
        Assert.Equal([revoked, other], merchant.Keys);
        Assert.Equal(
            new MerchantAction(4, MerchantActionKind.KeyRevoked, "asha", "Seen in a public place.", "Key ending x9Zk", Now.AddHours(1)), merchant.History[^1]);
        Assert.Equal("API_KEY_NOT_FOUND", Refused(() => merchant.RevokeKey(Guid.NewGuid(), "acme", null, Now)));
    }

    [Fact]
    public void AReasonGivenForRevokingAKey_IsOneThatCanBeKept_OrTheKeyStaysInUse()
    {
        var merchant = Open();
        var id = merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk", null, Now).KeyId;

        foreach (var reason in new[] { "", "  ", new string('x', Merchant.MaxReasonLength + 1) })
        {
            Assert.Equal("REASON_REQUIRED", Refused(() => merchant.RevokeKey(id, "asha", reason, Now)));
        }

        Assert.True(Assert.Single(merchant.Keys).IsActive);
        Assert.Equal(2, merchant.History.Count);
    }

    [Fact]
    public void FiveKeysCanBeInUse_AndARevokedOneMakesRoom()
    {
        var merchant = Open();
        var first = merchant.AddKey(Guid.NewGuid(), Hash('0'), "0000", null, Now).KeyId;
        foreach (var digit in "1234")
        {
            merchant.AddKey(Guid.NewGuid(), Hash(digit), "0000", null, Now);
        }

        Assert.Equal("TOO_MANY_API_KEYS", Refused(() => merchant.AddKey(Guid.NewGuid(), Hash('5'), "0000", null, Now)));
        Assert.Equal(6, merchant.History.Count);

        merchant.RevokeKey(first, "acme", null, Now);
        merchant.AddKey(Guid.NewGuid(), Hash('5'), "0000", null, Now);

        Assert.Equal((6, 5), (merchant.Keys.Count, merchant.Keys.Count(key => key.IsActive)));
    }

    [Fact]
    public void ASuspendedMerchant_MakesNoKeys_ButOneCanStillBeRevoked()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        var key = merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk", null, Now).KeyId;
        merchant.Activate("asha", Why, Now);
        merchant.Suspend("asha", Why, Now);

        Assert.Equal("MERCHANT_SUSPENDED", Refused(() => merchant.AddKey(Guid.NewGuid(), Hash('b'), "b7Qp", null, Now)));
        Assert.False(merchant.RevokeKey(key, "acme", null, Now).IsActive);
        Assert.Single(merchant.Keys);
    }

    [Fact]
    public void AKeyThatIsNotAHash_OrALabelNobodyCanRead_IsRefused()
    {
        var merchant = Open();

        Assert.Throws<ArgumentException>(() => merchant.AddKey(Guid.NewGuid(), "gwk_test_the-key-itself", "self", null, Now));
        Assert.Throws<ArgumentException>(() => merchant.AddKey(Guid.NewGuid(), Hash('a').ToUpperInvariant(), "x9Zk", null, Now));
        Assert.Throws<ArgumentException>(() => merchant.AddKey(Guid.NewGuid(), Hash('a')[1..], "x9Zk", null, Now));
        Assert.Throws<ArgumentException>(() => merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk7", null, Now));
        foreach (var label in new[] { "", " ", "two\nlines", "Web\u202Eetis", new string('l', Merchant.MaxLabelLength + 1) })
        {
            Assert.Equal("INVALID_REQUEST", Refused(() => merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk", label, Now)));
        }

        Assert.Empty(merchant.Keys);
        Assert.Single(merchant.History);
    }

    [Fact]
    public void AWebhook_NeedsASecretTheFirstTime_AndAnyLaterOneIsLeftAside()
    {
        var merchant = Open();

        Assert.Throws<ArgumentNullException>(() => merchant.SetWebhook(Guid.NewGuid(), "https://acme.example/hooks", null, Now));
        Assert.Null(merchant.Webhook);
        Assert.Single(merchant.History);

        Assert.True(merchant.SetWebhook(Guid.NewGuid(), "https://acme.example/hooks", "first", Now));
        Assert.True(merchant.SetWebhook(Guid.NewGuid(), "https://acme.example/other", "second", Now.AddDays(1)));
        Assert.Equal(("first", Now.AddDays(1), Now), (merchant.Webhook!.Secret, merchant.Webhook.SetAt, merchant.Webhook.SecretSetAt));
    }

    [Fact]
    public void OnlyWhatAMerchantDoesItself_CanGoWithoutAReason()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        merchant.SetWebhook(Guid.NewGuid(), "https://acme.example/hooks", "secret", Now);
        merchant.SetReturnUrl("https://acme.example/thanks", Now);
        var key = merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk", null, Now).KeyId;
        merchant.Invite(Guid.NewGuid(), Hash('c'), Now.AddDays(1), "asha", Why, Now); // a link, so that there is something to take back

        // Nobody on the staff has the merchant's name, and it would not help them.
        foreach (var change in new Action[]
        {
            () => merchant.Activate("acme", null, Now),
            () => merchant.Rename("Another", "acme", null, Now),
            () => merchant.SetTier(MerchantTier.Verified, "acme", null, Now),
            () => merchant.SetTerms(new MerchantFeeTerms(0), MerchantScheduleTerms.None, "acme", null, Now),
            () => merchant.Invite(Guid.NewGuid(), Hash('b'), Now.AddDays(1), "acme", null, Now),
            () => merchant.RemoveSignIn("acme", null, Now),
            () => merchant.RevokeKey(key, "asha", null, Now),
            () => merchant.RemoveWebhook("asha", null, Now),
            () => merchant.RemoveReturnUrl("asha", null, Now),
        })
        {
            Assert.Equal("REASON_REQUIRED", Refused(change));
        }

        Assert.Equal(6, merchant.History.Count);
        merchant.RevokeKey(key, "acme", null, Now);
        Assert.True(merchant.RemoveWebhook("acme", null, Now));
        Assert.True(merchant.RemoveReturnUrl("acme", null, Now));
        Assert.Equal(9, merchant.History.Count);

        // Staff say why even when there turns out to be nothing left to take away.
        foreach (var change in new Action[]
        {
            () => merchant.RevokeKey(key, "asha", null, Now),
            () => merchant.RemoveWebhook("asha", null, Now),
            () => merchant.RemoveReturnUrl("asha", null, Now),
        })
        {
            Assert.Equal("REASON_REQUIRED", Refused(change));
        }
    }

    [Fact]
    public void ACopy_DoesNotChangeWithTheOriginal()
    {
        var merchant = Open().WithVerifiedBusiness(Now);
        merchant.SetWebhook(Guid.NewGuid(), "https://acme.example/hooks", "secret", Now);
        var copy = merchant.Copy();

        merchant.Activate("asha", Why, Now);
        merchant.AddKey(Guid.NewGuid(), Hash('a'), "x9Zk", null, Now);
        merchant.RemoveWebhook("acme", null, Now);

        Assert.Equal(MerchantStatus.Onboarding, copy.Status);
        Assert.Equal("https://acme.example/hooks", copy.Webhook!.Url);
        Assert.Empty(copy.Keys);
        Assert.Equal(3, copy.History.Count);
    }

    private static Merchant Open(string? id = "acme") =>
        Merchant.Open(id, "Acme", MerchantFeeTerms.None, MerchantScheduleTerms.None, "asha", Why, Now);

    private static string Hash(char digit) => new(digit, 64);

    private static string Refused(Action change) => Assert.Throws<GatewayRuleException>(change).Code;
}
