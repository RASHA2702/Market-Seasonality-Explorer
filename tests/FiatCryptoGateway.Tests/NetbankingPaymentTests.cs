using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Netbanking through the processor: the customer approves the payment at their own bank, the processor takes the money once
/// the bank has approved, and the risk rules that count tries by a card or UPI address do not count them by the name of a bank.
/// </summary>
public sealed class NetbankingPaymentTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task APayment_WaitsForTheCustomerAtTheirBank_ThenIsCapturedAndRecordedOnTheOrder()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();

        var started = await h.StartNetbankingAsync(order);

        Assert.Equal((PaymentAttemptStatus.AwaitingAuthentication, ChallengeKind.BankApproval), (started.Status, started.Challenge));
        Assert.Equal("Sandbox Bank", started.InstrumentLabel);
        Assert.Equal(OrderStatus.AwaitingFiatPayment, await StatusAsync(h, order)); // nothing is taken before the customer approves
        Assert.Equal(0, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));

        var paid = await h.ApproveAsync(order, started);

        Assert.True(paid.IsPaid);
        var stored = await h.StoredAsync(paid);
        Assert.Equal(PaymentMethod.Netbanking, stored.Method);
        Assert.Equal(("Sandbox Bank", null, null, null), (stored.Instrument.Label, stored.Instrument.Brand, stored.Instrument.Last4, stored.Instrument.IssuerCountry));
        Assert.Equal(PaymentIdentifiers.Payment(paid.AttemptId), stored.ProviderPaymentId);
        Assert.NotNull(stored.RecordedOnOrderAt);
        var current = (await h.Orders.FindAsync(order.OrderId, None))!;
        Assert.Equal(OrderStatus.CryptoSent, current.Status);
        Assert.Equal((GatewayProcessorProvider.ProviderName, stored.ProviderPaymentId), (current.FiatPayment!.Provider, current.FiatPayment.ProviderPaymentId));
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
        Assert.Equal((1, 0), (h.NetbankingRail.CaptureCalls, h.CardRail.CaptureCalls + h.UpiRail.CaptureCalls));
    }

    [Fact]
    public async Task TheBanksAnswers_EndTheAttemptAsTheBankSaysIt_AndTheOrderIsStillPayable()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();

        var refused = await h.AnswerAsync(order, await h.StartNetbankingAsync(order), new ApprovalResponse(approved: false));
        var low = await h.ApproveAsync(order, await h.StartNetbankingAsync(order, "sandbox-bank-low"));
        var silent = await h.ApproveAsync(order, await h.StartNetbankingAsync(order, "sandbox-bank-silent"));
        var offline = await h.StartNetbankingAsync(order, "sandbox-bank-offline");

        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.CustomerDeclined), (refused.Status, refused.DeclineCode));
        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.InsufficientFunds), (low.Status, low.DeclineCode));
        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.TimedOut), (silent.Status, silent.DeclineCode));
        Assert.Equal((PaymentAttemptStatus.Failed, DeclineCodes.RailUnavailable), (offline.Status, offline.DeclineCode));
        Assert.Equal(OrderStatus.AwaitingFiatPayment, await StatusAsync(h, order));
        Assert.Equal(0, h.NetbankingRail.CaptureCalls);

        Assert.True((await h.ApproveAsync(order, await h.StartNetbankingAsync(order))).IsPaid);
    }

    [Fact]
    public async Task ABankNotInTheList_IsRefused_AndNothingIsAskedOrKept()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var asked = 0;
        h.NetbankingRail.OnStart = () => asked++;

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => h.StartNetbankingAsync(order, "hdfc"));

        Assert.Equal("TEST_BANK_ONLY", refusal.Code);
        Assert.DoesNotContain("hdfc", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, asked);
        Assert.Empty(await h.Attempts.ListForOrderAsync(order.OrderId, None));
    }

    [Fact]
    public async Task ThePaymentCap_StillAppliesToNetbanking_AndTheBankIsNotAsked()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync(25_000.01m);
        var asked = 0;
        h.NetbankingRail.OnStart = () => asked++;

        var view = await h.StartNetbankingAsync(order);

        Assert.Equal((PaymentAttemptStatus.Declined, DeclineCodes.AmountAboveLimit), (view.Status, view.DeclineCode));
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task TheMerchantsBurst_IsSlowedDown_ForNetbankingToo()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:MaxTriesPerMerchant"] = "2" });
        for (var customer = 0; customer < 2; customer++)
        {
            Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartNetbankingAsync(await h.CreateOrderAsync())).Status);
        }

        var refused = await h.StartNetbankingAsync(await h.CreateOrderAsync());

        Assert.Equal(DeclineCodes.MerchantVelocityLimit, refused.DeclineCode);
    }

    [Fact]
    public async Task ManyCustomersOfOneBank_AreNotCountedAsOneCardOrAddress()
    {
        using var h = new ProcessorHarness(new Dictionary<string, string?> { ["Gateway:Risk:MaxTriesPerInstrument"] = "2", ["Gateway:Risk:MaxTriesPerMerchant"] = "1000" });

        for (var customer = 0; customer < 4; customer++)
        {
            var order = await h.CreateOrderAsync();
            Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartNetbankingAsync(order)).Status);
        }

        // The same number of tries with one UPI address is held back: the limit is on one customer's own card or address.
        var upi = await h.CreateOrderAsync();
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartUpiAsync(upi)).Status);
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await h.StartUpiAsync(upi)).Status);
        Assert.Equal(DeclineCodes.InstrumentVelocityLimit, (await h.StartUpiAsync(upi)).DeclineCode);
    }

    [Fact]
    public async Task EarlierDeclinesAtABank_DoNotHoldAnotherCustomersPayment_ButTheSameOnAUpiAddressDo()
    {
        using var h = new ProcessorHarness();
        var earlier = await h.CreateOrderAsync();
        await SeedDeclinesAsync(h, earlier, new PaymentInstrument(PaymentMethod.Netbanking, "Sandbox Bank"), count: 2);
        await SeedDeclinesAsync(h, earlier, new PaymentInstrument(PaymentMethod.Upi, SandboxTestInstruments.SuccessfulUpiAddress), count: 2);

        var byBank = await h.CreateOrderAsync();
        await h.ApproveAsync(byBank, await h.StartNetbankingAsync(byBank));
        var byUpi = await h.CreateOrderAsync();
        await h.ApproveAsync(byUpi, await h.StartUpiAsync(byUpi));

        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, byBank));
        var held = (await h.Orders.FindAsync(byUpi.OrderId, None))!;
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);
        Assert.Equal([RiskHoldReasons.AfterDeclines], held.ComplianceHistory[^1].Reasons);
    }

    [Fact]
    public async Task ACustomerWhoNeverComesBackFromTheirBank_IsEndedBySweep()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        var waiting = await h.StartNetbankingAsync(order);
        h.Time.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(new SweepResult(1, 0, 0, 0, 0), await h.Processor.SweepAsync(None));

        var ended = await h.StoredAsync(waiting);
        Assert.Equal((PaymentAttemptStatus.Expired, DeclineCodes.TimedOut), (ended.Status, ended.DeclineCode));
        Assert.Equal(0, h.NetbankingRail.CaptureCalls);
        Assert.Equal(OrderStatus.AwaitingFiatPayment, await StatusAsync(h, order));
    }

    [Fact]
    public async Task ACaptureThatFailsAfterTheBanksApproval_LeavesTheApprovedPayment_AndTheSweepFinishesIt()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        h.NetbankingRail.FailCaptures = 1;

        var approved = await h.ApproveAsync(order, await h.StartNetbankingAsync(order));

        Assert.Equal(PaymentAttemptStatus.Authorized, approved.Status); // the customer is told it is being completed, not shown an error
        Assert.Equal(OrderStatus.AwaitingFiatPayment, await StatusAsync(h, order));
        h.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.Equal(new SweepResult(0, 1, 0, 0, 0), await h.Processor.SweepAsync(None));

        Assert.Equal(PaymentAttemptStatus.Captured, (await h.StoredAsync(approved)).Status);
        Assert.Equal(OrderStatus.CryptoSent, await StatusAsync(h, order));
        Assert.Equal(2, h.NetbankingRail.CaptureCalls);
    }

    [Fact]
    public async Task AnOrderPaidByNetbanking_CannotBePaidAgain()
    {
        using var h = new ProcessorHarness();
        var order = await h.CreateOrderAsync();
        await h.ApproveAsync(order, await h.StartNetbankingAsync(order));

        var again = await Assert.ThrowsAsync<GatewayRuleException>(() => h.StartNetbankingAsync(order));

        Assert.Equal("ORDER_NOT_PAYABLE", again.Code);
        Assert.Equal(1, h.NetbankingRail.CaptureCalls);
        Assert.Equal(1, await h.LedgerEntriesAsync(order, EntryKinds.FiatReceived));
    }

    private static async Task<OrderStatus> StatusAsync(ProcessorHarness h, PaymentOrder order) =>
        (await h.Orders.FindAsync(order.OrderId, None))!.Status;

    /// <summary>Attempts of <paramref name="order"/> with <paramref name="instrument"/> that the bank or network declined.</summary>
    private static async Task SeedDeclinesAsync(ProcessorHarness h, PaymentOrder order, PaymentInstrument instrument, int count)
    {
        for (var declined = 0; declined < count; declined++)
        {
            var attempt = PaymentAttempt.Start(
                Guid.NewGuid(), order.OrderId, order.ClientId, order.Quote.SourceAmount, instrument, h.Time.GetUtcNow(), TimeSpan.FromMinutes(10));
            await h.Attempts.AddAsync(attempt, None);
            attempt.Decline(DeclineCodes.InsufficientFunds, h.Time.GetUtcNow());
            await h.Attempts.SaveAsync(attempt, None);
        }
    }
}
