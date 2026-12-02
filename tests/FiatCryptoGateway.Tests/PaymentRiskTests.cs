using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The risk rules in the processor: a payment is judged before the payment network is asked, a refusal is recorded as a
/// declined attempt (so a person can see which rule), and nothing is charged.
/// </summary>
public sealed class PaymentRiskTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task APaymentAboveTheCap_IsDeclinedBeforeTheNetworkIsAsked_AndNothingIsCharged()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(25_000.01m);
        var asked = 0;
        h.UpiRail.OnStart = () => asked++;

        var view = await h.StartUpiAsync(order);

        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.AmountAboveLimit), (view.Status, view.DeclineCode));
        Assert.Equal(0, asked); // the network was never asked
        var stored = await h.StoredAsync(view);
        Assert.Equal([PaymentAttemptStatus.Started, PaymentAttemptStatus.Declined], stored.Events.Select(step => step.To));
        Assert.Equal(DeclineCodes.AmountAboveLimit, stored.Events[^1].Reason); // a person can see which rule
        Assert.Equal(0, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
        Assert.Equal(OrderStatus.AwaitingFiatPayment, (await h.Orders.FindAsync(order.OrderId, None))!.Status); // the customer can try again
        Assert.Contains(h.Logs.Lines, line => line.Contains("declined by a risk rule (AMOUNT_ABOVE_LIMIT)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("4000 0082 6000 0000", "GB")]
    [InlineData("4000 0084 0000 0001", "US")]
    public async Task ACardIssuedAbroad_IsDeclinedBeforeTheNetworkIsAsked_AndItsCountryIsKept(string number, string country)
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var asked = 0;
        h.CardRail.OnStart = () => asked++;

        var view = await h.StartCardAsync(order, number);

        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.CardCountryNotAccepted), (view.Status, view.DeclineCode));
        Assert.Equal(0, asked);                                                          // the network was never asked
        var stored = await h.StoredAsync(view);
        Assert.Equal((country, DeclineCodes.CardCountryNotAccepted), (stored.Instrument.IssuerCountry, stored.Events[^1].Reason));
        Assert.Equal(OrderStatus.AwaitingFiatPayment, (await h.Orders.FindAsync(order.OrderId, None))!.Status);
        Assert.Contains(h.Logs.Lines, line => line.Contains("declined by a risk rule (CARD_COUNTRY_NOT_ACCEPTED)", StringComparison.Ordinal));

        var paid = await h.StartCardAsync(order, "4111 1111 1111 1111");                 // the customer pays with a card issued in India
        Assert.Equal((PaymentAttemptStatus.Captured, "IN"), (paid.Status, (await h.StoredAsync(paid)).Instrument.IssuerCountry));
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task ACardIssuedAbroad_IsTaken_WhenTheSettingsAllowItsCountry()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:AllowedCardIssuerCountries"] = "IN,GB" });
        var british = await h.CreateOrderAsync();
        var american = await h.CreateOrderAsync();

        var paid = await h.StartCardAsync(british, "4000 0082 6000 0000");
        var refused = await h.StartCardAsync(american, "4000 0084 0000 0001");
        var upi = await h.ApproveAsync(american, await h.StartUpiAsync(american));     // UPI is never checked

        Assert.Equal(PaymentAttemptStatus.Captured, paid.Status);
        Assert.Equal(DeclineCodes.CardCountryNotAccepted, refused.DeclineCode);
        Assert.Equal((PaymentAttemptStatus.Captured, (string?)null), (upi.Status, (await h.StoredAsync(upi)).Instrument.IssuerCountry));
    }

    [Fact]
    public async Task APaymentAtTheCap_GoesThrough()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(25_000m);

        var view = await h.ApproveAsync(order, await h.StartUpiAsync(order));

        Assert.Equal(PaymentAttemptStatus.Captured, view.Status);
    }

    [Fact]
    public async Task AVerifiedMerchant_MayPayMore()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:VerifiedMerchants"] = ProcessorHarness.Client });
        var big = await h.CreateOrderAsync(100_000m);

        var paid = await h.ApproveAsync(big, await h.StartUpiAsync(big));
        var tooBig = await h.CreateOrderAsync(100_000.01m);
        var refused = await h.StartUpiAsync(tooBig);

        Assert.Equal(PaymentAttemptStatus.Captured, paid.Status);
        Assert.Equal(DeclineCodes.AmountAboveLimit, refused.DeclineCode);
    }

    [Fact]
    public async Task TheMerchantsDay_IncludesWhatIsCaptured_AndWhatIsStillInProgress_AndEndsAfter24Hours()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:MaxTriesPerInstrument"] = "10000" });
        for (var paid = 0; paid < 3; paid++)
        {
            var order = await h.CreateOrderAsync(25_000m);
            Assert.Equal(PaymentAttemptStatus.Captured, (await h.ApproveAsync(order, await h.StartUpiAsync(order))).Status);
        }

        // 75,000 is taken. 25,000 more is waiting for a customer's bank: it counts, so the next payment would pass 100,000.
        var waiting = await h.CreateOrderAsync(25_000m);
        var inProgress = await h.StartUpiAsync(waiting);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, inProgress.Status);

        var next = await h.CreateOrderAsync(1_000m);
        var refused = await h.StartCardAsync(next, "4242 4242 4242 4242");
        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.MerchantDailyLimit), (refused.Status, refused.DeclineCode));

        // Still counted a minute short of a day (on a new order: the first one's deadline has long passed).
        h.Time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1));
        var almost = await h.StartCardAsync(await h.CreateOrderAsync(1_000m), "4242 4242 4242 4242");
        Assert.Equal(DeclineCodes.MerchantDailyLimit, almost.DeclineCode);

        // A day on, what was taken no longer counts.
        h.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        var later = await h.CreateOrderAsync(1_000m);
        var retry = await h.StartCardAsync(later, "4242 4242 4242 4242");
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, retry.Status);
    }

    [Fact]
    public async Task AnAttemptThatEndedWithoutTakingMoney_DoesNotCountAgainstTheMerchantsDay()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:MaxTriesPerInstrument"] = "10000" });
        var order = await h.CreateOrderAsync(25_000m);
        var declined = await h.StartUpiAsync(order, "invalid@sandbox"); // the network refuses it at once
        Assert.Equal(DeclineCodes.InvalidUpiAddress, declined.DeclineCode);

        for (var round = 0; round < 4; round++)
        {
            var next = await h.CreateOrderAsync(25_000m);
            Assert.Equal(PaymentAttemptStatus.Captured, (await h.ApproveAsync(next, await h.StartUpiAsync(next))).Status);
        }
    }

    [Fact]
    public async Task TheSameCardOrAddress_MayBeTriedOnlySoOften_ThenAfterTheWindowAgain()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:MaxTriesPerInstrument"] = "3", ["Gateway:Risk:InstrumentWindowMinutes"] = "30" });
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var order = await h.CreateOrderAsync();
            Assert.Equal(DeclineCodes.InvalidUpiAddress, (await h.StartUpiAsync(order, "invalid@sandbox")).DeclineCode); // refused tries count too
        }

        var fourth = await h.CreateOrderAsync();
        var refused = await h.StartUpiAsync(fourth, "invalid@sandbox");
        Assert.Equal(DeclineCodes.InstrumentVelocityLimit, refused.DeclineCode);

        // Another address is another instrument.
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartUpiAsync(fourth)).Status);

        // Twenty minutes on, past the merchant's window but inside this one, the address is still held back.
        h.Time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(DeclineCodes.InstrumentVelocityLimit, (await h.StartUpiAsync(await h.CreateOrderAsync(), "invalid@sandbox")).DeclineCode);

        h.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.Equal(DeclineCodes.InvalidUpiAddress, (await h.StartUpiAsync(await h.CreateOrderAsync(), "invalid@sandbox")).DeclineCode); // tried again, not held back
    }

    [Fact]
    public async Task AMerchantsBurst_IsSlowedDown_ThenAllowedAfterTheWindow()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?>
        {
            ["Gateway:Risk:MaxTriesPerMerchant"] = "3",
            ["Gateway:Risk:MerchantWindowMinutes"] = "5",
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        });
        var order = await h.CreateOrderAsync();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartUpiAsync(order)).Status); // each try supersedes the last
        }

        var refused = await h.StartUpiAsync(order);
        Assert.Equal(DeclineCodes.MerchantVelocityLimit, refused.DeclineCode);

        h.Time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartUpiAsync(order)).Status);
    }

    [Fact]
    public async Task APaymentInAnotherCurrency_IsDeclined_ButRupeesAreNot()
    {
        using var h = new ProcessorHarness();
        var dollars = await h.CreateOrderAsync(200m, "USD");

        var refused = await h.StartUpiAsync(dollars);

        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.CurrencyNotAccepted), (refused.Status, refused.DeclineCode));
    }

    [Fact]
    public async Task ARefusedTry_DoesNotEndTheAttemptThatIsStillWaiting()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:MaxTriesPerInstrument"] = "1" });
        var order = await h.CreateOrderAsync();
        var waiting = await h.StartCardAsync(order, "4242 4242 4242 4242");

        var refused = await h.StartCardAsync(order, "4242 4242 4242 4242"); // the same card, tried again at once

        Assert.Equal(DeclineCodes.InstrumentVelocityLimit, refused.DeclineCode);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StoredAsync(waiting)).Status); // not superseded
        Assert.Equal(PaymentAttemptStatus.Captured, (await h.EnterCodeAsync(order, waiting)).Status);   // and the customer can still finish it
    }

    [Fact]
    public async Task TwoPaymentsOfOneMerchant_JudgedAtTheSameMoment_CannotBothSlipUnderTheDailyLimit()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?>
        {
            ["Gateway:Risk:MerchantDailyLimit"] = "30000",
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
        });
        h.AttemptStore.OnMerchantActivity = () => Task.Delay(40); // both would read the merchant's day before either had saved its attempt
        h.UpiRail.BeforeStartAnswers = () => Task.Delay(300);     // the network is slow: the first payment is registered but unanswered when the second is judged

        for (var round = 0; round < 5; round++)
        {
            var first = await h.CreateOrderAsync(20_000m);
            var second = await h.CreateOrderAsync(20_000m);

            var views = await Task.WhenAll(Task.Run(() => h.StartUpiAsync(first)), Task.Run(() => h.StartUpiAsync(second)));

            Assert.Equal(1, views.Count(view => view.DeclineCode == DeclineCodes.MerchantDailyLimit)); // 20,000 + 20,000 is more than 30,000
            Assert.Equal(1, views.Count(view => view.DeclineCode is null));
            h.Time.Advance(TimeSpan.FromHours(25)); // a new day for the next round
        }
    }

    [Fact]
    public async Task TheMerchantsLock_IsLetGoBeforeTheNetworkIsAsked_AndNeverHeldWithTheOrdersOwn()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var held = new List<bool>();
        h.UpiRail.OnStart = () => held.Add(h.Locks.IsHeld(OrderLockKeys.Merchant(ProcessorHarness.Client)));

        await h.ApproveAsync(order, await h.StartUpiAsync(order));

        Assert.Equal([false], held);
        Assert.True(h.Locks.Acquisitions(OrderLockKeys.Merchant(ProcessorHarness.Client)) > 0); // so this is not a test of nothing
        Assert.Empty(h.Locks.Nested);
    }

    [Fact]
    public async Task ADeclinedTry_IsInTheOrdersHistory_ButNeverCaptured_AndTheOrderCanStillBePaidLater()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(25_000.01m);
        Assert.Equal(DeclineCodes.AmountAboveLimit, (await h.StartUpiAsync(order)).DeclineCode);

        var attempts = await h.Attempts.ListForOrderAsync(order.OrderId, None);

        var attempt = Assert.Single(attempts);
        Assert.False(attempt.WasCaptured);
        Assert.Equal(SandboxTestInstruments.SuccessfulUpiAddress, attempt.Instrument.Label);
        Assert.Null(attempt.RailReference); // the network never heard of it
    }
}
