using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The sandbox's simulated bank transfer: an account made for each payment, money sent to any account arriving in the feed the gateway
/// reads (once per credit, until it is acknowledged), the limits and delays of the networks, and money sent back whole and once.
/// </summary>
public sealed partial class SandboxBankTransferRailTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Now = Fixtures.Start;

    private readonly ManualTimeProvider _time = new(Fixtures.Start);

    [GeneratedRegex("^[0-9]{16}$")]
    private static partial Regex SixteenDigits();

    // ---- what the rail is ----

    [Fact]
    public void TheRail_IsASandboxRail_ForBankTransfers_AndReadsAndReturnsCredits()
    {
        var rail = Rail();

        Assert.Equal(("sandbox-bank-transfer-network", PaymentMethod.BankTransfer, true), (rail.Name, rail.Method, rail.IsSandbox));
        Assert.IsAssignableFrom<IBankTransferRail>(rail);
        Assert.True(new PaymentRailGuard([rail]).Validate(null, new ProcessorOptions()).Succeeded); // the sandbox-only guard lets it through
    }

    [Fact]
    public void ABankTransfer_IsAccepted_AndDescribedByNothingButItsKind()
    {
        var check = Rail().Check(new BankTransferInput(), Now);

        Assert.True(check.Accepted);
        var instrument = check.Instrument!;
        Assert.Equal((PaymentMethod.BankTransfer, "Bank transfer", null, null, null), (instrument.Method, instrument.Label, instrument.Brand, instrument.Last4, instrument.IssuerCountry));
        Assert.Equal("BankTransferInput (details hidden)", new BankTransferInput().ToString());
        Assert.Equal(PaymentMethod.BankTransfer, new BankTransferInput().Method);     // it is how the processor finds this rail
    }

    [Fact]
    public void AnythingElseTheCustomerCouldType_IsRefused_AndNotEchoed()
    {
        PaymentInstrumentInput[] others = [new CardInput("4111111111111111", 12, 2099, "123", null), new UpiInput("someone@bank"), new NetbankingInput("sandbox-bank")];

        foreach (var input in others)
        {
            var check = Rail().Check(input, Now);

            Assert.False(check.Accepted);
            Assert.Equal("INVALID_INSTRUMENT", check.RefusalCode);
            Assert.DoesNotContain("4111", check.RefusalMessage!, StringComparison.Ordinal);
        }
    }

    // ---- the account made for a payment ----

    [Fact]
    public async Task StartingAPayment_MakesASixteenDigitAccount_AndWaitsForTheMoney()
    {
        var response = await Rail().StartAsync(Request(Guid.NewGuid()), None);

        Assert.Equal(RailOutcome.ChallengeRequired, response.Outcome);
        Assert.Equal(ChallengeKind.BankTransfer, response.Challenge);
        Assert.Matches(SixteenDigits(), response.RailReference!);
    }

    [Fact]
    public async Task TheSamePayment_GetsTheSameAccount_AndTwoPayments_NeverShareOne()
    {
        var rail = Rail();
        var first = Guid.NewGuid();

        var accounts = new List<string>
        {
            (await rail.StartAsync(Request(first), None)).RailReference!,
            (await rail.StartAsync(Request(first), None)).RailReference!,
        };
        for (var i = 0; i < 200; i++)
        {
            accounts.Add((await rail.StartAsync(Request(Guid.NewGuid()), None)).RailReference!);
        }

        Assert.Equal(accounts[0], accounts[1]);
        Assert.Equal(201, accounts.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task AnAccount_IsSixteenDigits_WhateverNumberItIsMadeFrom()
    {
        var rail = Rail();
        // The account is made from the first eight bytes of the payment's identifier: the smallest and the largest number they can be.
        var smallest = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var five = new Guid(5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var largest = new Guid(-1, -1, -1, 0, 0, 0, 0, 0, 0, 0, 0);

        foreach (var attemptId in new[] { smallest, five, largest })
        {
            var account = (await rail.StartAsync(Request(attemptId), None)).RailReference!;

            Assert.Matches(SixteenDigits(), account);
            Assert.StartsWith("9200", account, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TwoPaymentsThatWouldGetTheSameAccount_GetDifferentOnes_AndEachKeepsItsOwn()
    {
        var rail = Rail();
        // The account is made from the first eight bytes of the payment's identifier, so these two are made for the same account.
        var one = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
        var two = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12);

        var first = (await rail.StartAsync(Request(one), None)).RailReference!;
        var second = (await rail.StartAsync(Request(two), None)).RailReference!;

        Assert.NotEqual(first, second);
        Assert.Matches(SixteenDigits(), second);
        Assert.Equal(first, (await rail.StartAsync(Request(one), None)).RailReference);
        Assert.Equal(second, (await rail.StartAsync(Request(two), None)).RailReference);
    }

    [Fact]
    public async Task APaymentThatIsNotABankTransfer_IsDeclined_AndMakesNoAccount()
    {
        var response = await Rail().StartAsync(
            new RailPaymentRequest(Guid.NewGuid(), Guid.NewGuid(), Inr(1_000m), new UpiInput("someone@bank")), None);

        Assert.Equal((RailOutcome.Declined, null), (response.Outcome, response.RailReference));
    }

    [Fact]
    public async Task TheCustomer_CannotAnswerABankTransfer()
    {
        var rail = Rail();
        var account = (await rail.StartAsync(Request(Guid.NewGuid()), None)).RailReference!;

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.CompleteAuthenticationAsync(account, new ApprovalResponse(true), None));
    }

    // ---- where to send the money ----

    [Theory]
    [InlineData(1_000, "Imps,Neft")]
    [InlineData(500_000, "Imps,Neft,Rtgs")]
    [InlineData(500_000.01, "Neft,Rtgs")]
    [InlineData(199_999.99, "Imps,Neft")]
    [InlineData(200_000, "Imps,Neft,Rtgs")]
    [InlineData(300_000, "Imps,Neft,Rtgs")]
    [InlineData(600_000, "Neft,Rtgs")]
    public void TheInstructions_NameTheAccountAndAmount_AndTheNetworksThatCanCarryIt(double rupees, string networks)
    {
        var instructions = Rail().InstructionsFor("9200123456789012", Inr((decimal)rupees));

        Assert.Equal(
            (SandboxBankTransferRail.BeneficiaryName, "9200123456789012", SandboxBankTransferRail.Ifsc, SandboxBankTransferRail.BankName, Inr((decimal)rupees)),
            (instructions.BeneficiaryName, instructions.AccountNumber, instructions.Ifsc, instructions.BankName, instructions.Amount));
        Assert.Equal(networks, string.Join(',', instructions.Networks));
        Assert.Contains("SANDBOX", instructions.BeneficiaryName, StringComparison.Ordinal);       // none of it can be taken for a real account
        Assert.Contains("Sandbox", instructions.BankName, StringComparison.Ordinal);
        Assert.Matches("^[A-Z]{4}0[A-Z0-9]{6}$", instructions.Ifsc);                                  // the shape of a real IFSC code
    }

    [Fact]
    public void TheInstructions_NeedAnAccountAndAnAmount()
    {
        Assert.Throws<ArgumentException>(() => Rail().InstructionsFor(" ", Inr(1m)));
        Assert.Throws<ArgumentNullException>(() => Rail().InstructionsFor("9200123456789012", null!));
    }

    // ---- money arriving at the bank ----

    [Fact]
    public async Task MoneySentOverImps_ArrivesAtOnce_AndIsReportedOnceUntilItIsAcknowledged()
    {
        var rail = Rail();

        var sent = rail.Send("9200123456789012", Inr(10_000m), TransferNetwork.Imps, "A Sender xxxx1234");
        var first = await rail.PollCreditsAsync(10, None);
        var again = await rail.PollCreditsAsync(10, None);
        await rail.AcknowledgeCreditsAsync([sent.BankCreditId], None);
        var after = await rail.PollCreditsAsync(10, None);

        Assert.Equal(("9200123456789012", Inr(10_000m), TransferNetwork.Imps, "A Sender xxxx1234", Now), (sent.AccountNumber, sent.Amount, sent.Network, sent.SenderLabel, sent.ReceivedAt));
        Assert.Equal([sent], first);
        Assert.Equal([sent], again);       // not acknowledged: the bank delivers it again
        Assert.Empty(after);               // acknowledged: it stops
    }

    [Fact]
    public async Task TheBanksIdentifiers_AreUnique_AndFitWhatTheGatewayKeeps()
    {
        var rail = Rail();

        var ids = Enumerable.Range(0, 50).Select(_ => rail.Send("9200123456789012", Inr(1m), TransferNetwork.Imps, null).BankCreditId).ToList();

        Assert.Equal(50, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ids, id => Assert.Matches("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", id));
        var credit = (await rail.PollCreditsAsync(100, None))[0];
        _ = BankCredit.Receive(Guid.NewGuid(), credit.BankCreditId, credit.AccountNumber, credit.Amount, credit.Network, credit.SenderLabel, credit.ReceivedAt, Now); // and it is a credit the gateway accepts
    }

    [Fact]
    public async Task CreditsAreReportedOldestFirst_AndNoMoreThanAskedFor()
    {
        var rail = Rail();
        var first = rail.Send("9200000000000001", Inr(1m), TransferNetwork.Imps, null);
        _time.Advance(TimeSpan.FromSeconds(1));
        var second = rail.Send("9200000000000002", Inr(2m), TransferNetwork.Imps, null);
        _time.Advance(TimeSpan.FromSeconds(1));
        var third = rail.Send("9200000000000003", Inr(3m), TransferNetwork.Imps, null);

        Assert.Equal([first, second], await rail.PollCreditsAsync(2, None));
        await rail.AcknowledgeCreditsAsync([first.BankCreditId, second.BankCreditId], None);
        Assert.Equal([third], await rail.PollCreditsAsync(2, None));
    }

    [Fact]
    public async Task AnAccountOfOurs_IsNotNeeded_ForMoneyToArrive_AsAtARealBank()
    {
        var rail = Rail();

        rail.Send("9200999999999999", Inr(1m), TransferNetwork.Imps, null);   // an account the rail never made

        Assert.Single(await rail.PollCreditsAsync(10, None));
    }

    [Fact]
    public async Task AcknowledgingWhatTheBankDoesNotKnow_OrTwice_IsHarmless()
    {
        var rail = Rail();
        var sent = rail.Send("9200123456789012", Inr(1m), TransferNetwork.Imps, null);

        await rail.AcknowledgeCreditsAsync(["SBXCR-nothing", sent.BankCreditId, sent.BankCreditId], None);
        await rail.AcknowledgeCreditsAsync([sent.BankCreditId], None);

        Assert.Empty(await rail.PollCreditsAsync(10, None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => rail.AcknowledgeCreditsAsync(null!, None));
    }

    [Fact]
    public async Task PollingForNothing_IsRefused()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Rail().PollCreditsAsync(0, None));
    }

    // ---- the networks' limits and delays ----

    [Theory]
    [InlineData(TransferNetwork.Imps, 500_000, true)]
    [InlineData(TransferNetwork.Imps, 500_000.01, false)]
    [InlineData(TransferNetwork.Rtgs, 200_000, true)]
    [InlineData(TransferNetwork.Rtgs, 199_999.99, false)]
    [InlineData(TransferNetwork.Neft, 0.01, true)]
    [InlineData(TransferNetwork.Neft, 5_000_000, true)]
    public void EachNetwork_CarriesOnlyWhatItCan(TransferNetwork network, double rupees, bool carried)
    {
        var rail = Rail();

        if (carried)
        {
            Assert.NotNull(rail.Send("9200123456789012", Inr((decimal)rupees), network, null));
        }
        else
        {
            Assert.Equal("TRANSFER_NETWORK_LIMIT", Assert.Throws<GatewayRuleException>(() => rail.Send("9200123456789012", Inr((decimal)rupees), network, null)).Code);
        }
    }

    [Fact]
    public async Task TheLimitMessages_NameTheNetworkThatDoes()
    {
        var rail = Rail();

        var imps = Assert.Throws<GatewayRuleException>(() => rail.Send("9200123456789012", Inr(500_001m), TransferNetwork.Imps, null));
        var rtgs = Assert.Throws<GatewayRuleException>(() => rail.Send("9200123456789012", Inr(199_999m), TransferNetwork.Rtgs, null));

        Assert.Contains("up to ₹5,00,000", imps.Message, StringComparison.Ordinal);
        Assert.Contains("₹2,00,000 and more", rtgs.Message, StringComparison.Ordinal);
        Assert.Empty(await rail.PollCreditsAsync(10, None));                                   // a refused transfer arrives nowhere
    }

    [Fact]
    public async Task MoneySentOverRtgs_ArrivesAtOnce()
    {
        var rail = Rail();

        var sent = rail.Send("9200123456789012", Inr(250_000m), TransferNetwork.Rtgs, null);

        Assert.Equal(Now, sent.ReceivedAt);
        Assert.Equal([sent], await rail.PollCreditsAsync(10, None));
    }

    [Fact]
    public async Task MoneySentOverNeft_ArrivesAtTheNextBatch_NotBefore()
    {
        _time.Advance(TimeSpan.FromMinutes(7));                                                 // 12:07
        var rail = Rail();

        var sent = rail.Send("9200123456789012", Inr(10_000m), TransferNetwork.Neft, null);

        var batch = Fixtures.Start.AddMinutes(30);                                              // 12:30
        Assert.Equal(batch, sent.ReceivedAt);
        Assert.Empty(await rail.PollCreditsAsync(10, None));
        _time.Advance(TimeSpan.FromMinutes(22) + TimeSpan.FromSeconds(59));                     // 12:29:59
        Assert.Empty(await rail.PollCreditsAsync(10, None));
        _time.Advance(TimeSpan.FromSeconds(1));                                                 // 12:30:00
        Assert.Equal([sent], await rail.PollCreditsAsync(10, None));
    }

    [Fact]
    public void MoneySentOverNeftExactlyAtABatch_ArrivesAtTheOneAfter()
    {
        _time.Advance(TimeSpan.FromMinutes(30));                                                // 12:30:00 sharp
        var rail = Rail();

        var sent = rail.Send("9200123456789012", Inr(10_000m), TransferNetwork.Neft, null);

        Assert.Equal(Fixtures.Start.AddMinutes(60), sent.ReceivedAt);
    }

    [Fact]
    public void OnlyPositiveRupees_OverANetworkThatExists_AreCarried()
    {
        var rail = Rail();

        Assert.Equal("TRANSFER_AMOUNT_INVALID", Assert.Throws<GatewayRuleException>(() => rail.Send("9200123456789012", new Money(1m, Fixtures.Usd), TransferNetwork.Imps, null)).Code);
        Assert.Equal("TRANSFER_AMOUNT_INVALID", Assert.Throws<GatewayRuleException>(() => rail.Send("9200123456789012", Inr(0m), TransferNetwork.Imps, null)).Code);
        Assert.Equal("TRANSFER_NETWORK_UNKNOWN", Assert.Throws<GatewayRuleException>(() => rail.Send("9200123456789012", Inr(1m), (TransferNetwork)99, null)).Code);
        Assert.Throws<ArgumentException>(() => rail.Send(" ", Inr(1m), TransferNetwork.Imps, null));
    }

    // ---- sending money back ----

    [Fact]
    public async Task MoneySentBack_IsAnsweredWithTheBanksReferenceAndTime_AndOnlyOnce()
    {
        var rail = Rail();
        var sent = rail.Send("9200123456789012", Inr(10_000m), TransferNetwork.Imps, null);
        _time.Advance(TimeSpan.FromMinutes(3));

        var first = await rail.ReturnCreditAsync(sent.BankCreditId, Inr(10_000m), BankCreditReturnReasons.WrongAmount, None);
        _time.Advance(TimeSpan.FromMinutes(3));
        var again = await rail.ReturnCreditAsync(sent.BankCreditId, Inr(10_000m), BankCreditReturnReasons.WrongAmount, None);

        Assert.Equal(Now.AddMinutes(3), first.ReturnedAt);
        Assert.Matches("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", first.ReturnReference);
        Assert.Equal(first, again);          // the same return, not a second one
    }

    [Fact]
    public async Task EachCreditSentBack_GetsItsOwnReference()
    {
        var rail = Rail();
        var one = rail.Send("9200123456789012", Inr(1m), TransferNetwork.Imps, null);
        var two = rail.Send("9200123456789012", Inr(1m), TransferNetwork.Imps, null);

        var first = await rail.ReturnCreditAsync(one.BankCreditId, Inr(1m), BankCreditReturnReasons.LateOrClosed, None);
        var second = await rail.ReturnCreditAsync(two.BankCreditId, Inr(1m), BankCreditReturnReasons.LateOrClosed, None);

        Assert.NotEqual(first.ReturnReference, second.ReturnReference);
    }

    [Theory]
    [InlineData("1", TransferNetwork.Imps)]
    [InlineData("500000", TransferNetwork.Imps)]
    [InlineData("500000.01", TransferNetwork.Rtgs)]
    [InlineData("5000000", TransferNetwork.Rtgs)]
    public void TheUsualNetwork_IsImps_AndRtgsAboveWhatImpsCarries(string rupees, TransferNetwork network)
    {
        var usual = SandboxBankTransferRail.UsualNetworkFor(decimal.Parse(rupees, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(network, usual);
    }

    [Fact]
    public async Task OnlyAWholeCredit_ThatTheBankKnows_IsSentBack()
    {
        var rail = Rail();
        var sent = rail.Send("9200123456789012", Inr(10_000m), TransferNetwork.Imps, null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.ReturnCreditAsync(sent.BankCreditId, Inr(9_999m), BankCreditReturnReasons.WrongAmount, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.ReturnCreditAsync(sent.BankCreditId, new Money(10_000m, Fixtures.Usd), BankCreditReturnReasons.WrongAmount, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.ReturnCreditAsync("SBXCR-nothing", Inr(10_000m), BankCreditReturnReasons.WrongAmount, None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.ReturnCreditAsync(null!, Inr(10_000m), BankCreditReturnReasons.WrongAmount, None));
        await Assert.ThrowsAsync<ArgumentException>(() => rail.ReturnCreditAsync(sent.BankCreditId, Inr(10_000m), " ", None));
    }

    // ---- taking and refunding a payment ----

    [Fact]
    public async Task APaymentIsCaptured_OnceItsMoneyArrived_AndRefundedOnce_PerKey()
    {
        var rail = Rail();
        var account = (await rail.StartAsync(Request(Guid.NewGuid()), None)).RailReference!;

        var captured = await rail.CaptureAsync(account, Inr(10_000m), None);
        _time.Advance(TimeSpan.FromMinutes(1));
        var capturedAgain = await rail.CaptureAsync(account, Inr(10_000m), None);
        var refunded = await rail.RefundAsync(account, Inr(2_500m), "gp_mrf_one", None);
        _time.Advance(TimeSpan.FromMinutes(1));
        var refundedAgain = await rail.RefundAsync(account, Inr(2_500m), "gp_mrf_one", None);

        Assert.Equal((Now, Now), (captured, capturedAgain));
        Assert.Equal((Now.AddMinutes(1), Now.AddMinutes(1)), (refunded, refundedAgain));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync(account, Inr(7_501m), "gp_mrf_two", None)); // more than was taken in all
    }

    [Fact]
    public async Task AnAccountTheRailNeverMade_CannotBeCapturedOrRefunded()
    {
        var rail = Rail();

        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.CaptureAsync("9200123456789012", Inr(1m), None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rail.RefundAsync("9200123456789012", Inr(1m), "key", None));
    }

    private SandboxBankTransferRail Rail() => new(_time);

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private static RailPaymentRequest Request(Guid attemptId) => new(attemptId, Guid.NewGuid(), Inr(10_000m), new BankTransferInput());
}
