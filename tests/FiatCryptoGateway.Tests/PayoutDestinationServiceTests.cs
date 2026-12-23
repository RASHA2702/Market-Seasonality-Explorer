using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiatCryptoGateway.Tests;

/// <summary>Registering, checking, reviewing and withdrawing the bank accounts and UPI addresses a merchant is paid into.</summary>
public sealed class PayoutDestinationServiceTests
{
    private const string Merchant = "Acme Foods Private Limited";
    private const string Ifsc = SandboxBeneficiaries.TestIfsc;
    private static readonly CancellationToken None = CancellationToken.None;

    public static TheoryData<string, PayoutDestinationStatus, NameMatch, DestinationRisk> BankOutcomes => new()
    {
        { SandboxBeneficiaries.BankMatching, PayoutDestinationStatus.Approved, NameMatch.Matched, DestinationRisk.Low },
        { SandboxBeneficiaries.BankSimilar, PayoutDestinationStatus.UnderReview, NameMatch.Similar, DestinationRisk.Low },
        { SandboxBeneficiaries.BankDifferent, PayoutDestinationStatus.UnderReview, NameMatch.Different, DestinationRisk.Low },
        { SandboxBeneficiaries.BankBlocked, PayoutDestinationStatus.UnderReview, NameMatch.Different, DestinationRisk.Blocked },
    };

    public static TheoryData<string, PayoutDestinationStatus, NameMatch, DestinationRisk> UpiOutcomes => new()
    {
        { SandboxBeneficiaries.UpiMatching, PayoutDestinationStatus.Approved, NameMatch.Matched, DestinationRisk.Low },
        { SandboxBeneficiaries.UpiSimilar, PayoutDestinationStatus.UnderReview, NameMatch.Similar, DestinationRisk.Low },
        { SandboxBeneficiaries.UpiDifferent, PayoutDestinationStatus.UnderReview, NameMatch.Different, DestinationRisk.Low },
        { SandboxBeneficiaries.UpiBlocked, PayoutDestinationStatus.UnderReview, NameMatch.Different, DestinationRisk.Blocked },
    };

    [Fact]
    public async Task ABankAccountInTheMerchantsName_IsApproved_AndPaidIntoAfterTheCoolingOffPeriod()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var (destination, created) = await payouts.RegisterBankAccountAsync(
            Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, "  Main account  ", None);

        Assert.True(created);
        Assert.Equal(
            (PayoutDestinationStatus.Approved, NameMatch.Matched, DestinationRisk.Low, PayoutDestinationKind.BankAccount, "Main account", "Test Bank XXXX0001"),
            (destination.Status, destination.NameMatch, destination.Risk, destination.Kind, destination.Label, destination.Display));
        Assert.Equal((Merchant, SandboxBeneficiaries.Provider, Fixtures.ClientId), (destination.HolderName, destination.Provider, destination.ClientId));
        Assert.Null(await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None));
        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(destination.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None))!.DestinationId);
        Assert.Null(await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.UpiAddress, None));
    }

    [Fact]
    public async Task ADestination_IsFoundInAnyState_ButOnlyAmongItsOwnMerchants()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (mine, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);
        var (theirs, _) = await payouts.RegisterUpiAddressAsync("client-b", Merchant, SandboxBeneficiaries.UpiMatching, null, None);
        await payouts.DisableByMerchantAsync(Fixtures.ClientId, mine.DestinationId, None);

        Assert.Equal(PayoutDestinationStatus.Disabled, (await payouts.FindAsync(Fixtures.ClientId, mine.DestinationId, None))!.Status);
        Assert.Null(await payouts.FindAsync(Fixtures.ClientId, theirs.DestinationId, None));            // another merchant's
        Assert.Null(await payouts.FindAsync(Fixtures.ClientId, Guid.NewGuid(), None));
        Assert.Equal(theirs.DestinationId, (await payouts.FindAsync("client-b", theirs.DestinationId, None))!.DestinationId);
    }

    [Theory]
    [MemberData(nameof(BankOutcomes))]
    public async Task ThePartnersAnswer_DecidesWhetherABankAccountNeedsAReviewer(string account, PayoutDestinationStatus status, NameMatch match, DestinationRisk risk)
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));

        var (destination, _) = await services.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(Fixtures.ClientId, Merchant, account, Ifsc, null, None);

        Assert.Equal((status, match, risk), (destination.Status, destination.NameMatch, destination.Risk));
    }

    [Theory]
    [MemberData(nameof(UpiOutcomes))]
    public async Task ThePartnersAnswer_DecidesWhetherAUpiAddressNeedsAReviewer(string address, PayoutDestinationStatus status, NameMatch match, DestinationRisk risk)
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));

        var (destination, _) = await services.GetRequiredService<PayoutDestinationService>().RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, address, null, None);

        Assert.Equal((status, match, risk, PayoutDestinationKind.UpiAddress), (destination.Status, destination.NameMatch, destination.Risk, destination.Kind));
        Assert.Equal(PayoutDestinationFormats.MaskUpi(address), destination.Display);
    }

    [Fact]
    public async Task ATrimmedAndLowercasedUpiAddress_IsWhatIsAsked()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));

        var (destination, _) = await services.GetRequiredService<PayoutDestinationService>()
            .RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, "  Test.Merchant@TestBank ", null, None);

        Assert.Equal((PayoutDestinationStatus.Approved, "t***@testbank"), (destination.Status, destination.Display));
    }

    [Fact]
    public async Task OnlyAMaskedFormIsKept_NeverTheAccountNumberOrTheUpiAddress()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var (bank, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);
        var (upi, _) = await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatching, null, None);

        foreach (var kept in new[] { bank.Display, bank.Reference, bank.Label ?? string.Empty, bank.HolderName })
        {
            Assert.DoesNotContain(SandboxBeneficiaries.BankMatching, kept, StringComparison.Ordinal);
        }

        foreach (var kept in new[] { upi.Display, upi.Reference, upi.Label ?? string.Empty, upi.HolderName })
        {
            Assert.DoesNotContain("test.merchant", kept, StringComparison.Ordinal);
        }

        Assert.StartsWith("bnf_", bank.Reference, StringComparison.Ordinal);
        Assert.NotEqual(bank.Reference, upi.Reference);
    }

    [Fact]
    public void TheAccountNumberInTheRequest_IsNeverPrintedWhole()
    {
        var bank = BeneficiaryDetails.Bank("123456789012", Ifsc);
        var upi = BeneficiaryDetails.Upi("secret.name@testbank");

        Assert.Equal("BankAccount XXXX9012", bank.ToString());
        Assert.Equal("UpiAddress s***@testbank", upi.ToString());
        Assert.Throws<ArgumentException>(() => BeneficiaryDetails.Bank(" ", Ifsc));
        Assert.Throws<ArgumentException>(() => BeneficiaryDetails.Bank("123456789012", " "));
        Assert.Throws<ArgumentException>(() => BeneficiaryDetails.Upi(" "));
    }

    [Fact]
    public async Task RegisteringTheSameAccountAgain_ReturnsTheSameDestination()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (first, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, "One", None);

        var (again, created) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "1000 0000 0001", Ifsc.ToLowerInvariant(), "Two", None);

        Assert.False(created);
        Assert.Equal((first.DestinationId, "One"), (again.DestinationId, again.Label));
        Assert.Single(await payouts.ListAsync(Fixtures.ClientId, None));
        Assert.Equal(1, (await services.GetRequiredService<IPayoutDestinationStore>().GetAsync(Fixtures.ClientId, None)).Version);       // nothing was saved again
    }

    [Fact]
    public async Task SimultaneousRegistrations_AreHandledOneAtATime()
    {
        var slow = new SlowStore(new InMemoryPayoutDestinationStore(new InMemoryOutbox()));
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), store: slow);
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None))));

        Assert.Equal(1, results.Count(result => result.Created));
        Assert.Single(results.Select(result => result.Destination.DestinationId).Distinct());
        Assert.Single(await payouts.ListAsync(Fixtures.ClientId, None));
    }

    [Fact]
    public async Task SimultaneousChanges_ToTheSameDestination_AreHandledOneAtATime()
    {
        var slow = new SlowStore(new InMemoryPayoutDestinationStore(new InMemoryOutbox()));
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), store: slow);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);

        var outcomes = await Task.WhenAll(
            Task.Run(async () => await Record(() => payouts.ApproveAsync(destination.DestinationId, "officer-a", "Verified.", None))),
            Task.Run(async () => await Record(() => payouts.RejectAsync(destination.DestinationId, "officer-b", "Not verified.", None))));

        Assert.Equal(1, outcomes.Count(outcome => outcome is null));                                  // one decision is taken
        Assert.Equal("PAYOUT_DESTINATION_NOT_UNDER_REVIEW", Assert.Single(outcomes, outcome => outcome is not null));      // the other finds it already decided
    }

    private static async Task<string?> Record(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (GatewayRuleException exception)
        {
            return exception.Code;
        }
    }

    [Fact]
    public async Task AnAccountThePartnerDoesNotKnow_IsRefused_AndNothingIsRegistered()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var bank = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankClosed, Ifsc, null, None));
        var upi = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiClosed, null, None));

        Assert.Equal(("PAYOUT_DESTINATION_NOT_VERIFIED", "PAYOUT_DESTINATION_NOT_VERIFIED"), (bank.Code, upi.Code));
        Assert.Empty(await payouts.ListAsync(Fixtures.ClientId, None));
    }

    [Fact]
    public async Task WhenThePartnerCannotBeReached_NothingIsRegistered_AndTheMerchantIsToldToTryAgain()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var bank = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankOutage, Ifsc, null, None));
        var upi = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiOutage, null, None));

        Assert.Equal(("PAYOUT_VERIFICATION_UNAVAILABLE", "PAYOUT_VERIFICATION_UNAVAILABLE"), (bank.Code, upi.Code));
        Assert.Empty(await payouts.ListAsync(Fixtures.ClientId, None));
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TaskCanceledException))] // how an HTTP client reports its own timeout
    public async Task EveryFailureOfThePartner_IsTreatedAsUnavailable(Type error)
    {
        var failure = Failures.Of(error);
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), new StubDirectory((_, _) => throw failure()));

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            services.GetRequiredService<PayoutDestinationService>().RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatching, null, None));

        Assert.Equal("PAYOUT_VERIFICATION_UNAVAILABLE", refusal.Code);
    }

    [Fact]
    public async Task ACancelledRequestAndARefusal_AreNotTreatedAsUnavailable()
    {
        using var merchant = new CancellationTokenSource();
        var givenUp = Failures.GivenUpBy(merchant);
        var cancelling = new StubDirectory((_, _) => throw givenUp());
        await using (var services = BuildServices(new ManualTimeProvider(Fixtures.Start), cancelling))
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                services.GetRequiredService<PayoutDestinationService>().RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatching, null, merchant.Token));
        }

        var refusing = new StubDirectory((_, _) => throw new GatewayRuleException("PARTNER_SAYS_NO", "No."));
        await using (var services = BuildServices(new ManualTimeProvider(Fixtures.Start), refusing))
        {
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() =>
                services.GetRequiredService<PayoutDestinationService>().RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatching, null, None));
            Assert.Equal("PARTNER_SAYS_NO", refusal.Code);
        }
    }

    [Fact]
    public async Task OnlyTheTestAccounts_AreAccepted_InTheSandbox()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var attempts = new Func<Task>[]
        {
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "123456789012", "HDFC0001234", null, None),       // a real-looking account
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, "HDFC0001234", null, None),  // a test account at another bank
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "123456789012", Ifsc, null, None),               // another account at the test bank
            () => payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, "someone@okhdfcbank", null, None),
        };
        foreach (var attempt in attempts)
        {
            Assert.Equal("TEST_ACCOUNTS_ONLY", (await Assert.ThrowsAsync<GatewayRuleException>(attempt)).Code);
        }

        Assert.Empty(await payouts.ListAsync(Fixtures.ClientId, None));
    }

    [Fact]
    public async Task ADetailThatCannotBeAnAccount_IsRefusedBeforeThePartnerIsAsked()
    {
        var partner = new StubDirectory((_, _) => null);
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), partner);
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var attempts = new Func<Task>[]
        {
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "12345", Ifsc, null, None),
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, null, Ifsc, null, None),
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "123456789012", "NOPE", null, None),
            () => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "123456789012", null, null, None),
            () => payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, "not an address", null, None),
            () => payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, null, null, None),
        };
        foreach (var attempt in attempts)
        {
            Assert.Equal("INVALID_PAYOUT_DESTINATION", (await Assert.ThrowsAsync<GatewayRuleException>(attempt)).Code);
        }

        Assert.Equal(0, partner.Calls);
    }

    [Fact]
    public async Task ThePartnerIsAskedWithTheMerchantsName_AndTheDetailsAsNormalised()
    {
        var partner = new StubDirectory((details, name) => new BeneficiaryCheck("stub", "ref_1", details.Kind, "Stub XXXX9012", name, DestinationRisk.Low));
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), partner);

        await services.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "1234 5678-9012", " hdfc0001234 ", null, None);

        var asked = Assert.Single(partner.Asked);
        Assert.Equal((PayoutDestinationKind.BankAccount, "123456789012", "HDFC0001234", Merchant), (asked.Details.Kind, asked.Details.AccountNumber, asked.Details.Ifsc, asked.Name));
    }

    [Fact]
    public async Task AnAnswerForAnotherKindOfDestination_IsAPartnerFault()
    {
        var partner = new StubDirectory((_, name) => new BeneficiaryCheck("stub", "ref_1", PayoutDestinationKind.UpiAddress, "s***@stub", name, DestinationRisk.Low));
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), partner);
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "123456789012", Ifsc, null, None));

        Assert.Empty(await payouts.ListAsync(Fixtures.ClientId, None));
    }

    [Fact]
    public async Task APartnerThatLeaksAnAccountNumberInTheDisplay_IsRefused()
    {
        var partner = new StubDirectory((details, name) => new BeneficiaryCheck("stub", "ref_1", details.Kind, "Stub 123456789012", name, DestinationRisk.Low));
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start), partner);
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, "123456789012", Ifsc, null, None));

        Assert.Equal("INVALID_BENEFICIARY", refusal.Code);
        Assert.Empty(await payouts.ListAsync(Fixtures.ClientId, None));
    }

    [Fact]
    public async Task ARegistrationNeedsAClientAndAMerchantName()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();

        await Assert.ThrowsAsync<ArgumentException>(() => payouts.RegisterUpiAddressAsync(" ", Merchant, SandboxBeneficiaries.UpiMatching, null, None));
        await Assert.ThrowsAsync<ArgumentException>(() => payouts.RegisterUpiAddressAsync(Fixtures.ClientId, " ", SandboxBeneficiaries.UpiMatching, null, None));
    }

    [Fact]
    public async Task AReplacementTakesOverOnlyAfterItsOwnCoolingOffPeriod()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (first, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);

        var pending = await Assert.ThrowsAsync<GatewayRuleException>(() =>
            payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatchingOther, Ifsc, null, None));
        time.Advance(TimeSpan.FromHours(24));
        var (second, created) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatchingOther, Ifsc, null, None);

        Assert.Equal("PAYOUT_DESTINATION_CHANGE_PENDING", pending.Code);
        Assert.True(created);
        Assert.Equal(first.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None))!.DestinationId);
        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(second.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None))!.DestinationId);
        Assert.Equal(
            [second.DestinationId, first.DestinationId],
            (await payouts.ListAsync(Fixtures.ClientId, None)).Select(destination => destination.DestinationId));       // newest first
    }

    [Fact]
    public async Task ANewUpiAddress_ReplacesTheOneInUse_AfterItsOwnCoolingOffPeriod()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (first, _) = await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatching, null, None);
        time.Advance(TimeSpan.FromHours(24));

        var (second, created) = await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatchingOther, null, None);

        Assert.True(created);
        Assert.Equal(first.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.UpiAddress, None))!.DestinationId);
        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(second.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.UpiAddress, None))!.DestinationId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankLabel_IsNoLabel(string? label)
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));

        var (destination, _) = await services.GetRequiredService<PayoutDestinationService>()
            .RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, label, None);

        Assert.Null(destination.Label);
    }

    [Fact]
    public async Task ABankAccountAndAUpiAddress_AreBothInUseAtOnce()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (bank, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);
        var (upi, _) = await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiMatching, null, None);

        time.Advance(TimeSpan.FromHours(24));

        Assert.Equal(bank.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None))!.DestinationId);
        Assert.Equal(upi.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.UpiAddress, None))!.DestinationId);
    }

    [Fact]
    public async Task AReviewerApproval_MakesARiskyDestinationUsableAfterItsCoolingOffPeriod()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);

        Assert.Equal(destination.DestinationId, Assert.Single(await payouts.ListForReviewAsync(None)).DestinationId);
        Assert.Equal("Unrelated Holder Traders", (await payouts.GetForReviewAsync(destination.DestinationId, None)).HolderName);
        await payouts.ApproveAsync(destination.DestinationId, "officer", "The proprietor's own account, confirmed by phone.", None);

        Assert.Empty(await payouts.ListForReviewAsync(None));
        Assert.Null(await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None));
        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(destination.DestinationId, (await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None))!.DestinationId);
    }

    [Fact]
    public async Task AReviewerRejection_LeavesTheDestinationUnusable_AndTheDecisionsNeedAReason()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankSimilar, Ifsc, null, None);

        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.ApproveAsync(destination.DestinationId, "officer", null, None))).Code);
        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.RejectAsync(destination.DestinationId, "officer", " ", None))).Code);
        var rejected = await payouts.RejectAsync(destination.DestinationId, "officer", "The name does not match any group company.", None);

        Assert.Equal(PayoutDestinationStatus.Rejected, rejected.Status);
        Assert.Equal(("officer", "The name does not match any group company."), (rejected.History[^1].Actor, rejected.History[^1].Reason));
        Assert.Empty(await payouts.ListForReviewAsync(None));
    }

    [Fact]
    public async Task ABlockedDestination_CannotBeApprovedByAnyone()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiBlocked, null, None);

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.ApproveAsync(destination.DestinationId, "officer", "Looks fine to me.", None));

        Assert.Equal("PAYOUT_DESTINATION_BLOCKED", refusal.Code);
    }

    [Fact]
    public async Task AReviewerDisablingADestination_NeedsAReason_AndStopsItBeingUsed()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);
        time.Advance(TimeSpan.FromHours(25));

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => payouts.DisableByReviewerAsync(destination.DestinationId, "officer", " ", None));
        var disabled = await payouts.DisableByReviewerAsync(destination.DestinationId, "officer", "Linked to a fraud report.", None);

        Assert.Equal("REASON_REQUIRED", refusal.Code);
        Assert.Equal(("officer", "Linked to a fraud report."), (disabled.History[^1].Actor, disabled.History[^1].Reason));
        Assert.Null(await payouts.CurrentAsync(Fixtures.ClientId, PayoutDestinationKind.BankAccount, None));
    }

    [Fact]
    public async Task AMerchantCanWithdrawItsOwnDestination_ButNotAnotherMerchantsOrAnUnknownOne()
    {
        await using var services = BuildServices(new ManualTimeProvider(Fixtures.Start));
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => payouts.DisableByMerchantAsync("client-b", destination.DestinationId, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => payouts.DisableByMerchantAsync(Fixtures.ClientId, Guid.NewGuid(), None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => payouts.GetForReviewAsync(Guid.NewGuid(), None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => payouts.ApproveAsync(Guid.NewGuid(), "officer", "Fine.", None));

        Assert.Empty(await payouts.ListAsync("client-b", None));
        Assert.Equal(PayoutDestinationStatus.Approved, Assert.Single(await payouts.ListAsync(Fixtures.ClientId, None)).Status);
        var disabled = await payouts.DisableByMerchantAsync(Fixtures.ClientId, destination.DestinationId, None);
        Assert.Equal((PayoutDestinationStatus.Disabled, Fixtures.ClientId, (string?)null), (disabled.Status, disabled.History[^1].Actor, disabled.History[^1].Reason));
    }

    [Fact]
    public async Task TheReviewList_IsLongestWaitingFirst_AcrossMerchants()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (older, _) = await payouts.RegisterBankAccountAsync("client-b", Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);
        time.Advance(TimeSpan.FromHours(1));
        var (newer, _) = await payouts.RegisterUpiAddressAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.UpiSimilar, null, None);
        time.Advance(TimeSpan.FromHours(1));
        await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);      // clean: not listed

        var waiting = await payouts.ListForReviewAsync(None);

        Assert.Equal([older.DestinationId, newer.DestinationId], waiting.Select(destination => destination.DestinationId));
    }

    [Fact]
    public async Task AStaleCopy_CannotOverwriteNewerDestinations()
    {
        var store = new InMemoryPayoutDestinationStore(new InMemoryOutbox());
        var first = await store.GetAsync(Fixtures.ClientId, None);
        var second = await store.GetAsync(Fixtures.ClientId, None);
        first.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, Fixtures.ClientId, Fixtures.Start, TimeSpan.Zero, out _);
        await store.SaveAsync(first, None);
        second.Register(Guid.NewGuid(), Check("bnf_2"), Merchant, null, Fixtures.ClientId, Fixtures.Start, TimeSpan.Zero, out _);

        await Assert.ThrowsAsync<PayoutDestinationConcurrencyException>(() => store.SaveAsync(second, None));

        Assert.Single((await store.GetAsync(Fixtures.ClientId, None)).Destinations);
    }

    [Fact]
    public async Task TheStore_FindsTheOwner_AndKeepsOnlyCopies()
    {
        var store = new InMemoryPayoutDestinationStore(new InMemoryOutbox());
        var payouts = await store.GetAsync(Fixtures.ClientId, None);
        var destination = payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, Fixtures.ClientId, Fixtures.Start, TimeSpan.Zero, out _);
        await store.SaveAsync(payouts, None);

        payouts.Disable(destination.DestinationId, Fixtures.ClientId, null, Fixtures.Start.AddDays(1));          // changing what was saved changes nothing stored

        Assert.Equal(Fixtures.ClientId, await store.FindOwnerAsync(destination.DestinationId, None));
        Assert.Null(await store.FindOwnerAsync(Guid.NewGuid(), None));
        Assert.Equal(PayoutDestinationStatus.Approved, (await store.GetAsync(Fixtures.ClientId, None)).Destinations[0].Status);
        Assert.Equal(1, (await store.GetAsync(Fixtures.ClientId, None)).Version);
        Assert.Empty((await store.GetAsync("someone-else", None)).Destinations);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(24, true)]
    [InlineData(720, true)]
    [InlineData(721, false)]
    public void TheCoolingOffPeriod_MustBeBetweenNoneAndThirtyDays(int hours, bool valid)
    {
        var options = new PayoutOptions { CoolingOffHours = hours };

        Assert.Equal(valid, new PayoutOptionsValidator().Validate(null, options).Succeeded);
        Assert.Equal(24, new PayoutOptions().CoolingOffHours);
    }

    [Fact]
    public async Task TheCoolingOffPeriod_IsTheOneThatIsConfigured()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        await using var services = BuildServices(time, settings: new Dictionary<string, string?> { ["Gateway:Payouts:CoolingOffHours"] = "2" });
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);

        Assert.Equal(Fixtures.Start.AddHours(2), destination.UsableFrom);
    }

    private static BeneficiaryCheck Check(string reference) =>
        new("test-partner", reference, PayoutDestinationKind.BankAccount, "Test Bank XXXX0001", Merchant, DestinationRisk.Low);

    private static ServiceProvider BuildServices(
        TimeProvider time, IBeneficiaryDirectory? directory = null, Dictionary<string, string?>? settings = null, IPayoutDestinationStore? store = null)
    {
        var values = new Dictionary<string, string?> { ["Gateway:Fiat:Provider"] = "SandboxPartner" };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton(time);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        if (directory is not null)
        {
            services.AddSingleton(directory);
        }

        if (store is not null)
        {
            services.AddSingleton(store);
        }

        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Reads slowly, so that two changes made without taking turns would both start from the same copy.</summary>
    private sealed class SlowStore(IPayoutDestinationStore inner) : IPayoutDestinationStore
    {
        public async Task<MerchantPayouts> GetAsync(string clientId, CancellationToken cancellationToken)
        {
            var payouts = await inner.GetAsync(clientId, cancellationToken);
            await Task.Delay(40, cancellationToken);
            return payouts;
        }

        public Task SaveAsync(MerchantPayouts payouts, CancellationToken cancellationToken) => inner.SaveAsync(payouts, cancellationToken);

        public Task<string?> FindOwnerAsync(Guid destinationId, CancellationToken cancellationToken) => inner.FindOwnerAsync(destinationId, cancellationToken);

        public Task<IReadOnlyList<PayoutDestination>> ListUnderReviewAsync(CancellationToken cancellationToken) => inner.ListUnderReviewAsync(cancellationToken);
    }

    private sealed class StubDirectory(Func<BeneficiaryDetails, string, BeneficiaryCheck?> answer) : IBeneficiaryDirectory
    {
        public int Calls { get; private set; }

        public List<(BeneficiaryDetails Details, string Name)> Asked { get; } = [];

        public Task<BeneficiaryCheck?> CheckAsync(BeneficiaryDetails details, string expectedName, CancellationToken cancellationToken)
        {
            Calls++;
            Asked.Add((details, expectedName));
            return Task.FromResult(answer(details, expectedName));
        }
    }
}

public sealed class PayoutDestinationNotificationTests
{
    private const string Merchant = "Acme Foods Private Limited";
    private static readonly DateTimeOffset T0 = Fixtures.Start;

    [Fact]
    public void EachChange_IsDescribedInTheMerchantsTermsOnly()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var destination = payouts.Register(
            Guid.NewGuid(), Check("Unrelated Holder Traders", DestinationRisk.High), Merchant, "Main account", Fixtures.ClientId, T0, TimeSpan.FromHours(24), out _);
        var registered = PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int>());
        payouts.Approve(destination.DestinationId, "officer", "Verified the owner's identity documents.", T0.AddHours(1));
        var approved = PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int> { [destination.DestinationId] = 1 });
        payouts.Disable(destination.DestinationId, Fixtures.ClientId, null, T0.AddHours(30));
        var disabled = PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int> { [destination.DestinationId] = 2 });

        var all = registered.Concat(approved).Concat(disabled).ToList();
        Assert.Equal([("UnderReview", 1), ("CoolingOff", 2), ("Disabled", 3)], all.Select(message => (Data(message).Status, message.Sequence)));
        Assert.All(all, message =>
        {
            Assert.Equal(
                ("payout_destination", destination.DestinationId, "payout_destination.status_changed", Fixtures.ClientId),
                (message.AggregateType, message.AggregateId, message.EventType, message.ClientId));
            foreach (var word in new[] { "High", "Unrelated", "Holder", "chain-screener", "officer", "identity", "bnf_", "Different", "Matched" })
            {
                Assert.DoesNotContain(word, message.Payload, StringComparison.Ordinal);
            }
        });
        var first = Data(registered[0]);
        Assert.Equal((destination.DestinationId, "BankAccount", "Test Bank XXXX0001", "Main account", T0.AddHours(24)), (first.DestinationId, first.Kind, first.Display, first.Label, first.UsableFrom));
    }

    [Theory]
    [InlineData(24, "CoolingOff")]
    [InlineData(0, "Active")]
    public void ACleanRegistration_SaysWhenTheDestinationCanBePaidInto(int coolingOffHours, string status)
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        payouts.Register(Guid.NewGuid(), Check(Merchant, DestinationRisk.Low), Merchant, null, Fixtures.ClientId, T0, TimeSpan.FromHours(coolingOffHours), out _);

        var message = Assert.Single(PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int>()));

        Assert.Equal(status, Data(message).Status);
    }

    [Theory]
    [InlineData("Unrelated Holder Traders", DestinationRisk.Low)]      // the account is in another name, though the holder is clean
    [InlineData(Merchant, DestinationRisk.High)]                       // the account is the merchant's, though the holder looks risky
    [InlineData(Merchant, DestinationRisk.Blocked)]
    public void ADestinationThatIsNotClearlyTheMerchantsOwn_IsSaidToBeUnderReview(string holder, DestinationRisk risk)
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        payouts.Register(Guid.NewGuid(), Check(holder, risk), Merchant, null, Fixtures.ClientId, T0, TimeSpan.Zero, out _);

        var message = Assert.Single(PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int>()));

        Assert.Equal("UnderReview", Data(message).Status);
    }

    [Fact]
    public void ARejection_IsSaidAsNotAccepted_NeverAsARejection()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var destination = payouts.Register(Guid.NewGuid(), Check("Unrelated Holder Traders", DestinationRisk.Low), Merchant, null, Fixtures.ClientId, T0, TimeSpan.FromHours(24), out _);
        payouts.Reject(destination.DestinationId, "officer", "Not the merchant's.", T0.AddHours(1));

        var messages = PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int> { [destination.DestinationId] = 1 });

        Assert.Equal("NotAccepted", Data(Assert.Single(messages)).Status);
    }

    [Fact]
    public void OnlyTheNewEntries_AreNotified()
    {
        var payouts = MerchantPayouts.Empty(Fixtures.ClientId);
        var destination = payouts.Register(Guid.NewGuid(), Check(Merchant, DestinationRisk.Low), Merchant, null, Fixtures.ClientId, T0, TimeSpan.Zero, out _);

        Assert.Empty(PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int> { [destination.DestinationId] = 1 }));
        Assert.Single(PayoutDestinationNotifications.ForNewActions(payouts, new Dictionary<Guid, int>()));
        Assert.Throws<ArgumentNullException>(() => PayoutDestinationNotifications.ForNewActions(null!, new Dictionary<Guid, int>()));
        Assert.Throws<ArgumentNullException>(() => PayoutDestinationNotifications.ForNewActions(payouts, null!));
    }

    [Fact]
    public async Task SavingDestinations_QueuesTheirNotifications()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Gateway:Fiat:Provider"] = "SandboxPartner" })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new ManualTimeProvider(T0));
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var payouts = provider.GetRequiredService<FiatCryptoGateway.Application.Payouts.PayoutDestinationService>();

        var (destination, _) = await payouts.RegisterBankAccountAsync(
            Fixtures.ClientId, Merchant, SandboxBeneficiaries.BankDifferent, SandboxBeneficiaries.TestIfsc, null, CancellationToken.None);
        await payouts.ApproveAsync(destination.DestinationId, "officer", "Checked.", CancellationToken.None);

        var queued = await provider.GetRequiredService<IOutbox>().ListForAggregateAsync(destination.DestinationId, CancellationToken.None);
        Assert.Equal([1, 2], queued.Select(status => status.Sequence));
    }

    private static BeneficiaryCheck Check(string holder, DestinationRisk risk) =>
        new("chain-screener", "bnf_secret_1", PayoutDestinationKind.BankAccount, "Test Bank XXXX0001", holder, risk);

    private static (Guid DestinationId, string Kind, string Display, string? Label, string Status, DateTimeOffset UsableFrom, int Sequence) Data(OutboxMessage message)
    {
        using var json = System.Text.Json.JsonDocument.Parse(message.Payload);
        var data = json.RootElement.GetProperty("data");
        return (
            data.GetProperty("destinationId").GetGuid(),
            data.GetProperty("kind").GetString()!,
            data.GetProperty("display").GetString()!,
            data.GetProperty("label").GetString(),
            data.GetProperty("status").GetString()!,
            data.GetProperty("usableFrom").GetDateTimeOffset(),
            data.GetProperty("sequence").GetInt32());
    }
}
