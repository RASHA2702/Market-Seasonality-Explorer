using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

public sealed class SandboxPaymentRailTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Now = Fixtures.Start; // 24 November 2026

    private readonly ManualTimeProvider _time = new(Fixtures.Start);

    public static TheoryData<string> TestCardNumbers => [.. SandboxTestInstruments.Cards.Select(card => card.Number)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCatalogue_HoldsUniqueChecksumValidNumbers_AndEveryOneIsAccepted(bool forWallets)
    {
        var rail = Card();
        var cards = forWallets ? SandboxTestInstruments.WalletCards : SandboxTestInstruments.Cards;

        Assert.Equal(cards.Count, cards.Select(card => card.Number).Distinct().Count());
        foreach (var card in cards)
        {
            Assert.True(CardNumbers.PassesLuhn(card.Number), card.Number);
            var check = rail.Check(Typed(card.Display, new string('1', card.SecurityCodeLength)), Now);

            Assert.True(check.Accepted, card.Number);
            var instrument = check.Instrument!;
            Assert.Equal((PaymentMethod.Card, card.Brand, card.Number[^4..], $"{card.Brand} ····{card.Number[^4..]}"), (instrument.Method, instrument.Brand, instrument.Last4, instrument.Label));
            Assert.DoesNotContain(card.Number, instrument.Label, StringComparison.Ordinal);
            Assert.Equal(card.IssuerCountry, instrument.IssuerCountry);
        }
    }

    [Fact]
    public void TheCardsForWallets_AreFromAbroad_ButForOne_AndDoTheSameInBothLists()
    {
        Assert.Equal(["GB", "US", "AU", "DE", "GB", "IN"], SandboxTestInstruments.WalletCards.Select(card => card.IssuerCountry));
        foreach (var card in SandboxTestInstruments.WalletCards)
        {
            var checkout = SandboxTestInstruments.Cards.SingleOrDefault(other => other.Number == card.Number);
            Assert.Equal(checkout ?? card, card with { Meaning = (checkout ?? card).Meaning });
        }
    }

    /// <summary>Whoever tries a card in the app goes by what the list says about it.</summary>
    [Fact]
    public async Task EveryCardForWallets_DoesWhatIsSaidAboutIt()
    {
        var rail = Card();
        foreach (var card in SandboxTestInstruments.WalletCards)
        {
            var answer = await rail.StartAsync(Request(Guid.NewGuid(), Typed(card.Number, "123")), None);

            var asks = card.Meaning.Contains("the bank asks for a code", StringComparison.Ordinal);
            Assert.Equal((card.Number, asks ? RailOutcome.ChallengeRequired : RailOutcome.Approved), (card.Number, answer.Outcome));
        }
    }

    [Theory]
    [InlineData("4012888888881881", "TEST_CARDS_ONLY")]   // a real-looking number that passes the checksum: not a listed test card
    [InlineData("5200 8282 8282 8210", "TEST_CARDS_ONLY")]
    [InlineData("4111 1111 1111 1112", "INVALID_CARD_NUMBER")] // fails the checksum
    [InlineData("4111 1111 1111 111x", "INVALID_CARD_NUMBER")]
    [InlineData("4111", "INVALID_CARD_NUMBER")]
    [InlineData("", "INVALID_CARD_NUMBER")]
    public void ANumberThatIsNotATestCard_IsRefused_AndNeverEchoed(string typed, string code)
    {
        var check = Card().Check(Typed(typed, "123"), Now);

        Assert.False(check.Accepted);
        Assert.Equal(code, check.RefusalCode);
        var compact = typed.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (compact.Length > 0)
        {
            Assert.DoesNotContain(compact, check.RefusalMessage!.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheNumberIsCheckedFirst_SoAnUnlistedCardIsRefusedWhateverElseIsWrong()
    {
        var check = Card().Check(new CardInput("4012888888881881", 13, 1999, "x", "T"), Now);

        Assert.Equal("TEST_CARDS_ONLY", check.RefusalCode);
    }

    [Theory]
    [InlineData(12, 2030, "123", null)]
    [InlineData(11, 2026, "123", null)]                   // this month is still valid
    [InlineData(10, 2026, "123", "INVALID_EXPIRY")]       // last month
    [InlineData(13, 2030, "123", "INVALID_EXPIRY")]
    [InlineData(0, 2030, "123", "INVALID_EXPIRY")]
    [InlineData(1, 2047, "123", "INVALID_EXPIRY")]        // more than twenty years away
    [InlineData(12, 2030, "12", "INVALID_SECURITY_CODE")]
    [InlineData(12, 2030, "1234", "INVALID_SECURITY_CODE")]
    [InlineData(12, 2030, "12a", "INVALID_SECURITY_CODE")]
    public void ExpiryAndSecurityCode_AreChecked_ForAListedCard(int month, int year, string securityCode, string? refusal)
    {
        var check = Card().Check(new CardInput("4111111111111111", month, year, securityCode, "T"), Now);

        Assert.Equal(refusal, check.RefusalCode);
        Assert.Equal(refusal is null, check.Accepted);
    }

    [Fact]
    public void AmericanExpress_NeedsAFourDigitSecurityCode()
    {
        var rail = Card();

        Assert.Equal("INVALID_SECURITY_CODE", rail.Check(Typed("378282246310005", "123"), Now).RefusalCode);
        Assert.True(rail.Check(Typed("378282246310005", "1234"), Now).Accepted);
    }

    [Fact]
    public void TheCardRail_RefusesAUpiInput()
    {
        Assert.Equal("INVALID_INSTRUMENT", Card().Check(new UpiInput("success@sandbox"), Now).RefusalCode);
        Assert.Equal("INVALID_INSTRUMENT", Upi().Check(Typed("4111111111111111", "123"), Now).RefusalCode);
    }

    [Theory]
    [InlineData("4111111111111111", RailOutcome.Approved, null)]
    [InlineData("378282246310005", RailOutcome.Approved, null)]
    [InlineData("4242424242424242", RailOutcome.ChallengeRequired, null)]
    [InlineData("5555555555554444", RailOutcome.ChallengeRequired, null)]
    [InlineData("4000000000003220", RailOutcome.ChallengeRequired, null)]
    [InlineData("4000000000000002", RailOutcome.Declined, DeclineCodes.DoNotHonor)]
    [InlineData("4000000000009995", RailOutcome.Declined, DeclineCodes.InsufficientFunds)]
    [InlineData("4000000000000069", RailOutcome.Declined, DeclineCodes.ExpiredCard)]
    [InlineData("4000000000000127", RailOutcome.Declined, DeclineCodes.IncorrectSecurityCode)]
    [InlineData("4000000000000259", RailOutcome.Failed, DeclineCodes.RailUnavailable)]
    public async Task EachTestCard_BehavesAsItIsListed(string number, RailOutcome outcome, string? code)
    {
        var attemptId = Guid.NewGuid();

        var response = await Card().StartAsync(Request(attemptId, Typed(number, number.StartsWith('3') ? "1234" : "123")), None);

        Assert.Equal((outcome, code), (response.Outcome, response.Code));
        if (outcome is RailOutcome.Approved or RailOutcome.ChallengeRequired)
        {
            Assert.Equal($"card_{attemptId:N}", response.RailReference);
        }

        if (outcome == RailOutcome.ChallengeRequired)
        {
            Assert.Equal(ChallengeKind.Otp, response.Challenge);
        }
    }

    [Fact]
    public async Task TheOneTimePassword_IsAcceptedOnlyForACardThatAllowsIt()
    {
        var rail = Card();
        var accepted = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4242424242424242", "123")), None)).RailReference!;
        var wrongThenRight = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("5555555555554444", "123")), None)).RailReference!;
        var neverAccepted = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4000000000003220", "123")), None)).RailReference!;
        var empty = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4000008260003178", "123")), None)).RailReference!;

        Assert.Equal(RailOutcome.Approved, (await rail.CompleteAuthenticationAsync(accepted, new OtpResponse(SandboxTestInstruments.Otp), None)).Outcome);
        Assert.Equal(RailOutcome.AuthenticationRejected, (await rail.CompleteAuthenticationAsync(wrongThenRight, new OtpResponse("000000"), None)).Outcome);
        Assert.Equal(RailOutcome.Approved, (await rail.CompleteAuthenticationAsync(wrongThenRight, new OtpResponse(SandboxTestInstruments.Otp), None)).Outcome);
        Assert.Equal(RailOutcome.AuthenticationRejected, (await rail.CompleteAuthenticationAsync(neverAccepted, new OtpResponse(SandboxTestInstruments.Otp), None)).Outcome);
        Assert.Equal(RailOutcome.AuthenticationRejected, (await rail.CompleteAuthenticationAsync(empty, new OtpResponse("000000"), None)).Outcome);
        Assert.Equal(RailResponse.Declined(DeclineCodes.InsufficientFunds), await rail.CompleteAuthenticationAsync(empty, new OtpResponse(SandboxTestInstruments.Otp), None));
    }

    [Fact]
    public async Task AnUnknownPayment_OrTheWrongKindOfAnswer_IsANetworkFailure()
    {
        var rail = Card();
        var reference = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4242424242424242", "123")), None)).RailReference!;

        Assert.Equal(RailOutcome.Failed, (await rail.CompleteAuthenticationAsync("card_unknown", new OtpResponse(SandboxTestInstruments.Otp), None)).Outcome);
        Assert.Equal(RailOutcome.Failed, (await rail.CompleteAuthenticationAsync(reference, new ApprovalResponse(true), None)).Outcome);
    }

    [Fact]
    public async Task CapturingAndRefunding_AreIdempotent()
    {
        var rail = Card();
        var reference = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4111111111111111", "123")), None)).RailReference!;
        var amount = new Money(10_000m, Fixtures.Inr);

        var captured = await rail.CaptureAsync(reference, amount, None);
        _time.Advance(TimeSpan.FromMinutes(5));
        var capturedAgain = await rail.CaptureAsync(reference, amount, None);
        var refunded = await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "refund-1", None);
        _time.Advance(TimeSpan.FromMinutes(5));
        var refundedAgain = await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "refund-1", None);
        var another = await rail.RefundAsync(reference, new Money(6_000m, Fixtures.Inr), "refund-2", None);

        Assert.Equal(Fixtures.Start, captured);
        Assert.Equal(captured, capturedAgain);
        Assert.Equal(refunded, refundedAgain); // the same refund asked for again is the same refund, not a second one
        Assert.True(another > refunded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.CaptureAsync("card_unknown", amount, None));
    }

    [Fact]
    public async Task APaymentFromBeforeARestart_IsTakenAndGivenBack_AsTheGatewaySays()
    {
        var before = Card();
        var taken = await CapturedCardAsync(before);
        var approved = (await before.StartAsync(Request(Guid.NewGuid(), Typed("4111111111111111", "123")), None)).RailReference!;
        var rail = Card(); // the API started again
        _time.Advance(TimeSpan.FromMinutes(5));

        // It has forgotten what it took, so it gives back what it is asked to: once for each identifier.
        var refunded = await rail.RefundAsync(taken, new Money(4_000m, Fixtures.Inr), "refund-1", None);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(Fixtures.Start.AddMinutes(5), refunded);
        Assert.Equal(refunded, await rail.RefundAsync(taken, new Money(4_000m, Fixtures.Inr), "refund-1", None));
        Assert.Equal(Fixtures.Start.AddMinutes(10), await rail.RefundAsync(taken, new Money(6_000m, Fixtures.Inr), "refund-2", None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(taken, new Money(0m, Fixtures.Inr), "nothing", None));

        // What it takes now it knows about from then on.
        Assert.Equal(Fixtures.Start.AddMinutes(10), await rail.CaptureAsync(approved, new Money(10_000m, Fixtures.Inr), None));
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(Fixtures.Start.AddMinutes(10), await rail.CaptureAsync(approved, new Money(10_000m, Fixtures.Inr), None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(approved, new Money(10_000.01m, Fixtures.Inr), "too-much", None));
        Assert.Equal(Fixtures.Start.AddMinutes(15), await rail.RefundAsync(approved, new Money(10_000m, Fixtures.Inr), "all", None));

        // It vouches for nobody else's payments, and neither a dispute nor a code can be about one it has forgotten.
        foreach (var unknown in new[] { "card_unknown", $"upi_{Guid.NewGuid():N}", taken.ToUpperInvariant(), $"{taken}0", $"x{taken}" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.CaptureAsync(unknown, new Money(1m, Fixtures.Inr), None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(unknown, new Money(1m, Fixtures.Inr), "refund-1", None));
        }

        Assert.False(rail.Knows(taken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.OpenDisputeAsync(approved, null, CardDisputeReason.Fraud, None));
        Assert.Equal(RailOutcome.Failed, (await rail.CompleteAuthenticationAsync(approved, new OtpResponse(SandboxTestInstruments.Otp), None)).Outcome);
    }

    [Fact]
    public async Task Refunds_NeverGiveBackMoreThanWasTaken_InPartsOrInAnotherCurrency()
    {
        var card = Card();
        var cardPayment = (await card.StartAsync(Request(Guid.NewGuid(), Typed("4111111111111111", "123")), None)).RailReference!;
        var upi = Upi();
        var started = await upi.StartAsync(Request(Guid.NewGuid(), new UpiInput("success@sandbox")), None);
        var upiPayment = (await upi.CompleteAuthenticationAsync(started.RailReference!, new ApprovalResponse(true), None)).RailReference!;
        var notCaptured = (await card.StartAsync(Request(Guid.NewGuid(), Typed("4111111111111111", "123")), None)).RailReference!;

        foreach (var (rail, reference) in new (IPaymentRail, string)[] { (card, cardPayment), (upi, upiPayment) })
        {
            await rail.CaptureAsync(reference, new Money(10_000m, Fixtures.Inr), None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(0m, Fixtures.Inr), "nothing", None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(-1m, Fixtures.Inr), "negative", None));
            await rail.RefundAsync(reference, new Money(9_999.99m, Fixtures.Inr), "most", None);

            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(0.02m, Fixtures.Inr), "too-much", None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(0.01m, Fixtures.Usd), "other-currency", None));
            Assert.Equal(Fixtures.Start, await rail.RefundAsync(reference, new Money(0.01m, Fixtures.Inr), "the-rest", None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(0.01m, Fixtures.Inr), "after-the-rest", None));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => card.RefundAsync(notCaptured, new Money(1m, Fixtures.Inr), "never-taken", None));
    }

    [Theory]
    [InlineData("success@sandbox")]
    [InlineData("SUCCESS@Sandbox")]
    [InlineData("insufficient@sandbox")]
    [InlineData("timeout@sandbox")]
    [InlineData("invalid@sandbox")]
    [InlineData("unavailable@sandbox")]
    public void TestUpiAddresses_AreAccepted_InAnyCase(string address)
    {
        var check = Upi().Check(new UpiInput(address), Now);

        Assert.True(check.Accepted);
        Assert.Equal(address.ToLowerInvariant(), check.Instrument!.Label);
        Assert.Equal(PaymentMethod.Upi, check.Instrument.Method);
    }

    [Theory]
    [InlineData("name@oksbi", "TEST_UPI_ONLY")]
    [InlineData("9876543210@ybl", "TEST_UPI_ONLY")]
    [InlineData("not-an-address", "INVALID_UPI_ADDRESS")]
    [InlineData("a@sandbox", "INVALID_UPI_ADDRESS")]
    [InlineData("", "INVALID_UPI_ADDRESS")]
    public void AnythingElse_IsRefused_AndNeverEchoed(string address, string code)
    {
        var check = Upi().Check(new UpiInput(address), Now);

        Assert.False(check.Accepted);
        Assert.Equal(code, check.RefusalCode);
        if (address.Length > 0)
        {
            Assert.DoesNotContain(address, check.RefusalMessage!, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("success@sandbox", true, RailOutcome.Approved, null)]
    [InlineData("success@sandbox", false, RailOutcome.Declined, DeclineCodes.CustomerDeclined)]
    [InlineData("insufficient@sandbox", true, RailOutcome.Declined, DeclineCodes.InsufficientFunds)]
    [InlineData("timeout@sandbox", true, RailOutcome.Declined, DeclineCodes.TimedOut)]
    public async Task AUpiRequest_IsApprovedOrDeclinedByTheCustomer_ThenTheBankDecides(string address, bool approves, RailOutcome outcome, string? code)
    {
        var rail = Upi();
        var started = await rail.StartAsync(Request(Guid.NewGuid(), new UpiInput(address)), None);

        Assert.Equal((RailOutcome.ChallengeRequired, ChallengeKind.UpiApproval), (started.Outcome, started.Challenge!.Value));
        var finished = await rail.CompleteAuthenticationAsync(started.RailReference!, new ApprovalResponse(approves), None);

        Assert.Equal((outcome, code), (finished.Outcome, finished.Code));
    }

    [Theory]
    [InlineData("invalid@sandbox", RailOutcome.Declined, DeclineCodes.InvalidUpiAddress)]
    [InlineData("unavailable@sandbox", RailOutcome.Failed, DeclineCodes.RailUnavailable)]
    public async Task SomeUpiAddresses_AreAnsweredAtOnce(string address, RailOutcome outcome, string code)
    {
        var response = await Upi().StartAsync(Request(Guid.NewGuid(), new UpiInput(address)), None);

        Assert.Equal((outcome, code), (response.Outcome, response.Code));
    }

    [Fact]
    public void WhatTheCustomerTyped_NeverPrints()
    {
        var card = new CardInput("4111 1111 1111 1111", 12, 2030, "737", "Test Customer");
        var request = Request(Guid.NewGuid(), card);
        var printed = new[]
        {
            card.ToString(), new UpiInput("success@sandbox").ToString(), new OtpResponse("123456").ToString(),
            new ApprovalResponse(true).ToString(), request.ToString(), request.Input.ToString(),
        };

        foreach (var text in printed)
        {
            Assert.DoesNotContain("4111", text, StringComparison.Ordinal);
            Assert.DoesNotContain("737", text, StringComparison.Ordinal);
            Assert.DoesNotContain("123456", text, StringComparison.Ordinal);
            Assert.DoesNotContain("success@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Test Customer", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryRail_IsASandboxRail()
    {
        IPaymentRail[] rails = [Card(), Upi(), new SandboxNetbankingRail(_time)];

        Assert.All(rails, rail => Assert.True(rail.IsSandbox));
        Assert.Equal([PaymentMethod.Card, PaymentMethod.Upi, PaymentMethod.Netbanking], rails.Select(rail => rail.Method));
    }

    [Fact]
    public async Task ADispute_TakesBackAllTheCustomerHasNotHadBack_OnceAndUnderItsOwnCase()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        await rail.RefundAsync(reference, new Money(2_500m, Fixtures.Inr), "refund-1", None);
        _time.Advance(TimeSpan.FromMinutes(5));

        var notice = await rail.OpenDisputeAsync(reference, amount: null, CardDisputeReason.NotReceived, None);
        _time.Advance(TimeSpan.FromMinutes(5));
        var again = await rail.OpenDisputeAsync(reference, new Money(1m, Fixtures.Inr), CardDisputeReason.Other, None);

        Assert.Equal(
            (reference, 7_500m, Fixtures.Inr.Id, CardDisputeReason.NotReceived),
            (notice.RailReference, notice.Amount.Amount, notice.Amount.Asset.Id, notice.Reason));
        Assert.Equal((Fixtures.Start.AddMinutes(5), Fixtures.Start.AddMinutes(5).AddDays(7)), (notice.OpenedAt, notice.RespondBy));
        Assert.Equal(TimeSpan.FromDays(7), SandboxCardRail.DisputeResponseTime);
        Assert.Matches("^sbx_cbk_[0-9a-f]{32}$", notice.NetworkCaseId);
        Assert.Equal(notice, again); // a payment is disputed once: asked again, the network sends the same notice
        Assert.NotEqual(notice.NetworkCaseId, (await rail.OpenDisputeAsync(await CapturedCardAsync(rail), null, CardDisputeReason.Fraud, None)).NetworkCaseId);
    }

    [Fact]
    public async Task ADispute_IsForMoreThanNothing_AndNoMoreThanTheCustomerHasNotHadBack()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        await rail.RefundAsync(reference, new Money(2_500m, Fixtures.Inr), "refund-1", None);

        foreach (var amount in new[] { new Money(7_500.01m, Fixtures.Inr), new Money(0m, Fixtures.Inr), new Money(-1m, Fixtures.Inr), new Money(1m, Fixtures.Usd) })
        {
            var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => rail.OpenDisputeAsync(reference, amount, CardDisputeReason.Fraud, None));
            Assert.Equal("DISPUTE_EXCEEDS_PAYMENT", refused.Code);
            Assert.Contains("7500.00 INR", refused.Message, StringComparison.Ordinal); // says how much can be disputed
        }

        Assert.Equal(7_500m, (await rail.OpenDisputeAsync(reference, new Money(7_500m, Fixtures.Inr), CardDisputeReason.Fraud, None)).Amount.Amount);
    }

    [Fact]
    public async Task AfterADispute_RefundsFitOnlyInWhatIsLeft()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        await rail.OpenDisputeAsync(reference, new Money(6_000m, Fixtures.Inr), CardDisputeReason.NotReceived, None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(4_000.01m, Fixtures.Inr), "too-much", None));
        Assert.Equal(Fixtures.Start, await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "the-rest", None));
    }

    [Theory]
    [InlineData(CardDisputeOutcome.Won, CardDisputeOutcome.Lost)]
    [InlineData(CardDisputeOutcome.Lost, CardDisputeOutcome.Won)]
    public async Task TheNetworkRulesOnce_UnderTheDisputesOwnCase_AtItsOwnTime(CardDisputeOutcome outcome, CardDisputeOutcome other)
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        var notice = await rail.OpenDisputeAsync(reference, null, CardDisputeReason.NotReceived, None);
        _time.Advance(TimeSpan.FromDays(3));

        var ruling = await rail.DecideDisputeAsync(reference, outcome, None);
        _time.Advance(TimeSpan.FromDays(1));
        var again = await rail.DecideDisputeAsync(reference, outcome, None);
        var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => rail.DecideDisputeAsync(reference, other, None));

        Assert.Equal((notice.NetworkCaseId, outcome, Fixtures.Start.AddDays(3)), (ruling.NetworkCaseId, ruling.Outcome, ruling.DecidedAt));
        Assert.Equal(ruling, again); // ruled once: asked again for the same outcome, the network sends the same ruling, dated as before
        Assert.Equal("DISPUTE_ALREADY_DECIDED", refused.Code);
        Assert.Contains(outcome.ToString(), refused.Message, StringComparison.Ordinal); // says how it ruled
        Assert.Equal(ruling, await rail.DecideDisputeAsync(reference, outcome, None)); // the refused request changed nothing
    }

    [Fact]
    public async Task TheNetworkRules_OnlyOnADisputeItOpened()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.DecideDisputeAsync(reference, CardDisputeOutcome.Won, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.DecideDisputeAsync("card_unknown", CardDisputeOutcome.Lost, None));

        var notice = await rail.OpenDisputeAsync(reference, null, CardDisputeReason.Fraud, None);
        Assert.Equal(notice.NetworkCaseId, (await rail.DecideDisputeAsync(reference, CardDisputeOutcome.Lost, None)).NetworkCaseId); // the refused requests left no ruling behind
    }

    [Fact]
    public async Task AWonDispute_IsMoneyBackWithTheProcessor_SoRefundsFitInAllThePaymentAgain_AndNoMore()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        await rail.OpenDisputeAsync(reference, new Money(6_000m, Fixtures.Inr), CardDisputeReason.NotReceived, None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(5_000m, Fixtures.Inr), "before", None)); // 4,000 is left

        await rail.DecideDisputeAsync(reference, CardDisputeOutcome.Won, None);

        Assert.Equal(Fixtures.Start, await rail.RefundAsync(reference, new Money(10_000m, Fixtures.Inr), "after", None)); // the dispute took nothing in the end
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(0.01m, Fixtures.Inr), "more", None)); // never more than was taken
    }

    [Fact]
    public async Task ALostDispute_StaysMoneyTheCustomerHas_SoRefundsFitOnlyInWhatIsLeft()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        await rail.OpenDisputeAsync(reference, new Money(6_000m, Fixtures.Inr), CardDisputeReason.NotReceived, None);

        await rail.DecideDisputeAsync(reference, CardDisputeOutcome.Lost, None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(reference, new Money(4_000.01m, Fixtures.Inr), "too-much", None));
        Assert.Equal(Fixtures.Start, await rail.RefundAsync(reference, new Money(4_000m, Fixtures.Inr), "the-rest", None));
    }

    [Fact]
    public async Task ADisputeTheNetworkRuledOn_IsStillTheSameDispute_WhenItIsAskedToOpenItAgain()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);
        var notice = await rail.OpenDisputeAsync(reference, null, CardDisputeReason.Fraud, None);
        await rail.DecideDisputeAsync(reference, CardDisputeOutcome.Won, None);

        Assert.Equal(notice, await rail.OpenDisputeAsync(reference, new Money(1m, Fixtures.Inr), CardDisputeReason.Other, None));
    }

    [Fact]
    public async Task OnlyAPaymentTheNetworkTookMoneyFor_IsDisputed()
    {
        var rail = Card();
        var notCaptured = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4111111111111111", "123")), None)).RailReference!;

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.OpenDisputeAsync(notCaptured, null, CardDisputeReason.Fraud, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.OpenDisputeAsync("card_unknown", null, CardDisputeReason.Fraud, None));
    }

    [Fact]
    public async Task TheNetworkKnowsThePaymentsItStarted_UntilItIsStartedAgain()
    {
        var rail = Card();
        var reference = await CapturedCardAsync(rail);

        Assert.True(rail.Knows(reference));
        Assert.False(rail.Knows(reference.ToUpperInvariant())); // known exactly as the network gave it
        Assert.False(rail.Knows("card_unknown"));
        Assert.False(Card().Knows(reference)); // as after a restart: a new network has forgotten every payment
    }

    private SandboxCardRail Card() => new(_time);

    private static async Task<string> CapturedCardAsync(SandboxCardRail rail)
    {
        var reference = (await rail.StartAsync(Request(Guid.NewGuid(), Typed("4111111111111111", "123")), None)).RailReference!;
        await rail.CaptureAsync(reference, new Money(10_000m, Fixtures.Inr), None);
        return reference;
    }

    private SandboxUpiRail Upi() => new(_time);

    private static CardInput Typed(string number, string securityCode) => new(number, 12, 2030, securityCode, "Test Customer");

    private static RailPaymentRequest Request(Guid attemptId, PaymentInstrumentInput input) =>
        new(attemptId, Guid.NewGuid(), new Money(10_000m, Fixtures.Inr), input);
}
