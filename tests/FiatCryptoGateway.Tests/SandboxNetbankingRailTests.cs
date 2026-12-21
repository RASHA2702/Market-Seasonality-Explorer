using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The sandbox's simulated netbanking: only its listed test banks, an approval given at the bank, and nothing the customer
/// would type (there is no bank login in it, so none can reach the gateway).
/// </summary>
public sealed class SandboxNetbankingRailTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Now = Fixtures.Start;

    private readonly ManualTimeProvider _time = new(Fixtures.Start);

    [Fact]
    public void TheCatalogue_HasUniqueCodesAndNames_AndTheRailOffersExactlyThose()
    {
        var banks = SandboxTestInstruments.Banks;

        Assert.Equal(banks.Count, banks.Select(bank => bank.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(banks.Count, banks.Select(bank => bank.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(banks.Select(bank => (bank.Code, bank.Name)), Rail().Banks.Select(bank => (bank.Code, bank.Name)));
        Assert.All(banks, bank => Assert.StartsWith("Sandbox Bank", bank.Name, StringComparison.Ordinal)); // none can be taken for a real bank
        Assert.Equal(
            [BankScenario.Approves, BankScenario.InsufficientFunds, BankScenario.NeverAnswers, BankScenario.Offline],
            banks.Select(bank => bank.Scenario));
    }

    [Fact]
    public void EachTestBank_IsAccepted_AndIsDescribedByItsNameAlone()
    {
        foreach (var bank in SandboxTestInstruments.Banks)
        {
            var check = Rail().Check(new NetbankingInput(bank.Code), Now);

            Assert.True(check.Accepted);
            var instrument = check.Instrument!;
            Assert.Equal((PaymentMethod.Netbanking, bank.Name, null, null, null), (instrument.Method, instrument.Label, instrument.Brand, instrument.Last4, instrument.IssuerCountry));
        }
    }

    [Theory]
    [InlineData("hdfc")]               // the short name of a real bank
    [InlineData("SANDBOX-BANK")]       // codes are exact: a bank is picked from the list, never typed
    [InlineData(" sandbox-bank")]
    [InlineData("")]
    [InlineData("4111111111111111")]   // a card number typed where a bank belongs is refused, and not echoed
    public void AnythingNotInTheList_IsRefused_AndNeverEchoed(string code)
    {
        var check = Rail().Check(new NetbankingInput(code), Now);

        Assert.False(check.Accepted);
        Assert.Equal("TEST_BANK_ONLY", check.RefusalCode);
        if (code.Length > 0)
        {
            Assert.DoesNotContain(code, check.RefusalMessage!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheNetbankingRail_RefusesAnotherKindOfInput()
    {
        var check = Rail().Check(new UpiInput("success@sandbox"), Now);

        Assert.False(check.Accepted);
        Assert.Equal("INVALID_INSTRUMENT", check.RefusalCode);
    }

    [Theory]
    [InlineData("sandbox-bank", true, RailOutcome.Approved, null)]
    [InlineData("sandbox-bank", false, RailOutcome.Declined, DeclineCodes.CustomerDeclined)]
    [InlineData("sandbox-bank-low", true, RailOutcome.Declined, DeclineCodes.InsufficientFunds)]
    [InlineData("sandbox-bank-silent", true, RailOutcome.Declined, DeclineCodes.TimedOut)]
    public async Task APayment_IsApprovedOrDeclinedByTheCustomerAtTheBank_ThenTheBankDecides(string bank, bool approves, RailOutcome outcome, string? code)
    {
        var rail = Rail();
        var started = await rail.StartAsync(Request(new NetbankingInput(bank)), None);

        Assert.Equal((RailOutcome.ChallengeRequired, ChallengeKind.BankApproval), (started.Outcome, started.Challenge!.Value));
        var finished = await rail.CompleteAuthenticationAsync(started.RailReference!, new ApprovalResponse(approves), None);

        Assert.Equal((outcome, code), (finished.Outcome, finished.Code));
    }

    [Fact]
    public async Task ABankThatIsOffline_IsAnsweredAtOnce_AsANetworkFailure()
    {
        var response = await Rail().StartAsync(Request(new NetbankingInput("sandbox-bank-offline")), None);

        Assert.Equal((RailOutcome.Failed, DeclineCodes.RailUnavailable), (response.Outcome, response.Code));
    }

    [Fact]
    public async Task AnUnlistedBank_OrAnotherKindOfInput_IsNeverStarted()
    {
        var rail = Rail();

        Assert.Equal(RailOutcome.Declined, (await rail.StartAsync(Request(new NetbankingInput("hdfc")), None)).Outcome);
        Assert.Equal(RailOutcome.Declined, (await rail.StartAsync(Request(new UpiInput("success@sandbox")), None)).Outcome);
    }

    [Fact]
    public async Task AnUnknownPayment_OrTheWrongKindOfAnswer_IsANetworkFailure()
    {
        var rail = Rail();
        var reference = (await rail.StartAsync(Request(new NetbankingInput("sandbox-bank")), None)).RailReference!;

        Assert.Equal(RailOutcome.Failed, (await rail.CompleteAuthenticationAsync("nb_unknown", new ApprovalResponse(true), None)).Outcome);
        Assert.Equal(RailOutcome.Failed, (await rail.CompleteAuthenticationAsync(reference, new OtpResponse(SandboxTestInstruments.Otp), None)).Outcome);
    }

    [Fact]
    public async Task CapturingAndRefunding_AreIdempotent_AndNeverGiveBackMoreThanWasTaken()
    {
        var rail = Rail();
        var reference = (await rail.StartAsync(Request(new NetbankingInput("sandbox-bank")), None)).RailReference!;
        var amount = new Money(10_000m, Fixtures.Inr);

        var taken = await rail.CaptureAsync(reference, amount, None);
        Assert.Equal(taken, await rail.CaptureAsync(reference, amount, None));

        var first = await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "refund-1", None);
        Assert.Equal(first, await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "refund-1", None)); // asked again: the same refund
        await rail.RefundAsync(reference, new Money(6_000m, Fixtures.Inr), "refund-2", None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(0.01m, Fixtures.Inr), "refund-3", None));
    }

    [Fact]
    public async Task ACaptureAndARefund_AreStampedWithTheTimeEachIsMade()
    {
        var rail = Rail();
        var reference = (await rail.StartAsync(Request(new NetbankingInput("sandbox-bank")), None)).RailReference!;

        _time.Advance(TimeSpan.FromMinutes(3));
        var taken = await rail.CaptureAsync(reference, new Money(10_000m, Fixtures.Inr), None);
        _time.Advance(TimeSpan.FromMinutes(5));
        var refunded = await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "refund-1", None);

        Assert.Equal((Now.AddMinutes(3), Now.AddMinutes(8)), (taken, refunded));
    }

    [Fact]
    public async Task APaymentTheNetworkKnowsNothingOf_IsNeitherCapturedNorRefunded()
    {
        var rail = Rail();
        var amount = new Money(10_000m, Fixtures.Inr);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.CaptureAsync("nb_unknown", amount, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync("nb_unknown", amount, "refund-1", None));
    }

    [Fact]
    public void WhatTheCustomerChose_NeverPrints()
    {
        var input = new NetbankingInput("sandbox-bank");
        var request = Request(input);

        Assert.DoesNotContain("sandbox-bank", input.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sandbox-bank", request.ToString(), StringComparison.Ordinal);
    }

    private SandboxNetbankingRail Rail() => new(_time);

    private static RailPaymentRequest Request(PaymentInstrumentInput input) =>
        new(Guid.NewGuid(), Guid.NewGuid(), new Money(10_000m, Fixtures.Inr), input);
}
