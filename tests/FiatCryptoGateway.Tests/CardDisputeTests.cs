using System.Text.Json;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Tests;

/// <summary>The checks a card network's dispute must pass, the dispute itself, its journal entry and its notifications.</summary>
public sealed class CardDisputeTests
{
    private const string Reference = "card_0123";
    private static readonly DateTimeOffset OpenedAt = Fixtures.Start.AddDays(3);
    private static readonly DateTimeOffset Now = OpenedAt.AddSeconds(2);

    public static TheoryData<OrderStatus> NotPaidToTheMerchant =>
        [.. Enum.GetValues<OrderStatus>().Where(status => status != OrderStatus.Completed)];

    // The Kelvin sign (U+212A) is the letter K only to a match that ignores case; the database's check never ignores it.
    public static TheoryData<string> NotCaseIdentifiers =>
        ["", " sbx_cbk_1", "sbx_cbk_1 ", "-sbx", "_sbx", "sbx cbk", "sbx_cbk_1\n", "sbx/cbk", "sbx.cbk", "sbx_cbk_é", "sbx_cbk_K", new string('a', 65)];

    public static TheoryData<string> CaseIdentifiers => ["A", "7", "sbx_cbk_0123", "CB-2026-11-27_x", new string('a', 64)];

    // ---- the checks ----

    [Fact]
    public void ACapturedCardPayment_OfACompletedOrder_IsDisputed_ForAnyPartOfIt_UpToAll()
    {
        var payment = Captured();

        CardDisputeRules.EnsureDisputable(payment, OrderStatus.Completed, Notice(10_000m));
        CardDisputeRules.EnsureDisputable(payment, OrderStatus.Completed, Notice(0.01m));

        var tooMuch = Assert.Throws<GatewayRuleException>(() => CardDisputeRules.EnsureDisputable(payment, OrderStatus.Completed, Notice(10_000.01m)));
        Assert.Equal("DISPUTE_EXCEEDS_PAYMENT", tooMuch.Code);
        Assert.Contains("10000.00 INR", tooMuch.Message, StringComparison.Ordinal); // says what was taken
        Assert.Equal("DISPUTE_EXCEEDS_PAYMENT", Refused(() => CardDisputeRules.EnsureDisputable(payment, OrderStatus.Completed, Notice(0m))));
        Assert.Equal("DISPUTE_EXCEEDS_PAYMENT", Refused(() => CardDisputeRules.EnsureDisputable(payment, OrderStatus.Completed, Notice(-1m))));
    }

    [Theory]
    [MemberData(nameof(NotPaidToTheMerchant))]
    public void APaymentOfAnOrderTheMerchantWasNotPaidFor_IsNotDisputedHere(OrderStatus status) =>
        Assert.Equal("DISPUTE_NOT_SUPPORTED", Refused(() => CardDisputeRules.EnsureDisputable(Captured(), status, Notice(1m))));

    [Fact]
    public void OnlyACardPaymentTheProcessorTookAndKept_IsDisputedHere()
    {
        var upi = Captured(PaymentMethod.Upi);
        var netbanking = Captured(PaymentMethod.Netbanking);
        var authorized = Started();
        authorized.Authorize(Reference, Fixtures.Start.AddSeconds(1));
        var givenBack = Captured();
        givenBack.Refund(PaymentIdentifiers.Refund(givenBack.AttemptId), Fixtures.Start.AddMinutes(5));

        foreach (var payment in new[] { upi, netbanking, authorized, givenBack, Started() })
        {
            Assert.Equal("DISPUTE_NOT_SUPPORTED", Refused(() => CardDisputeRules.EnsureDisputable(payment, OrderStatus.Completed, Notice(1m))));
        }
    }

    [Fact]
    public void ADispute_IsInTheCurrencyTheCustomerPaidIn()
    {
        var refused = Assert.Throws<GatewayRuleException>(
            () => CardDisputeRules.EnsureDisputable(Captured(), OrderStatus.Completed, Notice(1m) with { Amount = new Money(1m, Fixtures.Usd) }));

        Assert.Equal("DISPUTE_CURRENCY_MISMATCH", refused.Code);
        Assert.Contains("(INR)", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisputedPayment_IsNotAlsoRefundedByTheMerchant()
    {
        Assert.Equal("PAYMENT_DISPUTED", Refused(() => MerchantRefundRules.EnsureNotDisputed(disputed: true)));
        MerchantRefundRules.EnsureNotDisputed(disputed: false);
    }

    // ---- the dispute ----

    [Fact]
    public void OpeningADispute_KeepsWhatTheNetworkSaid_AndBeginsItsHistory()
    {
        var payment = Captured();
        var disputeId = Guid.NewGuid();

        var dispute = CardDispute.Open(disputeId, payment, Notice(4_000m, CardDisputeReason.NotReceived), Now);

        Assert.Equal(
            (disputeId, payment.OrderId, payment.AttemptId, "client-a", "sbx_cbk_1"),
            (dispute.DisputeId, dispute.OrderId, dispute.AttemptId, dispute.ClientId, dispute.NetworkCaseId));
        Assert.Equal(
            (new Money(4_000m, Fixtures.Inr), CardDisputeReason.NotReceived, CardDisputeStatus.Open),
            (dispute.Amount, dispute.Reason, dispute.Status));
        Assert.Equal((OpenedAt, OpenedAt.AddDays(7), Now, Now), (dispute.OpenedAt, dispute.RespondBy, dispute.CreatedAt, dispute.UpdatedAt));
        Assert.Equal([new CardDisputeEvent(1, null, CardDisputeStatus.Open, Now, "DISPUTE_OPENED")], dispute.Events);
        Assert.Equal(0, dispute.Version); // not stored yet
    }

    [Fact]
    public void ACopy_IsTheSameDispute()
    {
        var dispute = Open(amount: 4_000m, reason: CardDisputeReason.Duplicate);

        var copy = dispute.Copy();

        Assert.NotSame(dispute, copy);
        Assert.Equal(
            (dispute.DisputeId, dispute.OrderId, dispute.AttemptId, dispute.ClientId, dispute.NetworkCaseId, dispute.Amount, dispute.Reason),
            (copy.DisputeId, copy.OrderId, copy.AttemptId, copy.ClientId, copy.NetworkCaseId, copy.Amount, copy.Reason));
        Assert.Equal(
            (dispute.Status, dispute.OpenedAt, dispute.RespondBy, dispute.CreatedAt, dispute.UpdatedAt, dispute.Version),
            (copy.Status, copy.OpenedAt, copy.RespondBy, copy.CreatedAt, copy.UpdatedAt, copy.Version));
        Assert.Equal(dispute.Events, copy.Events);
    }

    [Fact]
    public void ANotice_AboutAnotherPayment_OrWithoutAnIdentifier_IsNotOpened()
    {
        var payment = Captured();

        Assert.Throws<ArgumentException>(() => CardDispute.Open(Guid.Empty, payment, Notice(1m), Now));
        Assert.Throws<ArgumentException>(() => CardDispute.Open(Guid.NewGuid(), payment, Notice(1m) with { RailReference = "card_0124" }, Now));
    }

    [Theory]
    [MemberData(nameof(NotCaseIdentifiers))]
    public void ACaseIdentifier_IsOneToSixtyFourLettersDigitsHyphensOrUnderscores_StartingWithALetterOrDigit(string caseId) =>
        Assert.Throws<ArgumentException>(() => CardDispute.Open(Guid.NewGuid(), Captured(), Notice(1m) with { NetworkCaseId = caseId }, Now));

    [Theory]
    [MemberData(nameof(CaseIdentifiers))]
    public void ANetworksCaseIdentifier_IsKeptAsItIs(string caseId) =>
        Assert.Equal(caseId, CardDispute.Open(Guid.NewGuid(), Captured(), Notice(1m) with { NetworkCaseId = caseId }, Now).NetworkCaseId);

    [Fact]
    public void TheDeadlineForAnAnswer_ComesAfterTheDisputeOpened()
    {
        Assert.Throws<ArgumentException>(() => CardDispute.Open(Guid.NewGuid(), Captured(), Notice(1m) with { RespondBy = OpenedAt }, Now));
        Assert.Throws<ArgumentException>(() => CardDispute.Open(Guid.NewGuid(), Captured(), Notice(1m) with { RespondBy = OpenedAt.AddTicks(-1) }, Now));

        Assert.Equal(OpenedAt.AddTicks(1), CardDispute.Open(Guid.NewGuid(), Captured(), Notice(1m) with { RespondBy = OpenedAt.AddTicks(1) }, Now).RespondBy);
    }

    // ---- the books ----

    [Fact]
    public void AnOpenedDispute_IsBooked_AsMoneyTheMerchantOwes_TakenOutOfTheProcessorsClearing()
    {
        var dispute = Open(amount: 4_000m);

        var entry = CardDisputePostings.Opened(dispute, GatewayProcessorProvider.ProviderName, Now.AddSeconds(1));

        Assert.Equal(("CHARGEBACK", (Guid?)dispute.OrderId, Now.AddSeconds(1)), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(EntryKinds.Chargeback, entry.Kind);
        Assert.Equal(
            [
                ("assets:receivable_from_merchants", EntrySide.Debit, 4_000m, Fixtures.Inr.Id),
                ("assets:psp_clearing:gateway-processor", EntrySide.Credit, 4_000m, Fixtures.Inr.Id),
            ],
            entry.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.Amount, line.Account.Asset)));
        Assert.Equal( // the network's case and time, as the daily report lists them
            new ExternalReference(GatewayProcessorProvider.ProviderName, "sbx_cbk_1", new Money(4_000m, Fixtures.Inr), OpenedAt),
            entry.External);
        Assert.Throws<ArgumentException>(() => CardDisputePostings.Opened(dispute, " ", Now));
    }

    // ---- the merchant's notifications ----

    [Fact]
    public void TheMerchant_IsToldOfEachStep_Once_InSequence()
    {
        var dispute = Open(amount: 4_000m, reason: CardDisputeReason.Fraud);

        var opened = Assert.Single(CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 0));

        Assert.Empty(CardDisputeNotifications.ForNewEvents(dispute, storedEvents: 1));
        Assert.Equal(
            ("client-a", "dispute", dispute.DisputeId, 1, "dispute.status_changed", 0, Now),
            (opened.ClientId, opened.AggregateType, opened.AggregateId, opened.Sequence, opened.EventType, opened.Attempts, opened.OccurredAt));
        Assert.Equal(("dispute", "dispute.status_changed"), (CardDisputeNotifications.DisputeAggregate, CardDisputeNotifications.StatusChanged));

        using var payload = JsonDocument.Parse(opened.Payload);
        var root = payload.RootElement;
        Assert.Equal(
            (opened.MessageId.ToString(), "dispute.status_changed", Now),
            (root.GetProperty("id").GetString(), root.GetProperty("type").GetString(), root.GetProperty("createdAt").GetDateTimeOffset()));
        var data = root.GetProperty("data");
        Assert.Equal(
            (dispute.DisputeId.ToString(), dispute.OrderId.ToString(), 1, "Open", JsonValueKind.Null),
            (data.GetProperty("disputeId").GetString(), data.GetProperty("orderId").GetString(), data.GetProperty("sequence").GetInt32(),
             data.GetProperty("status").GetString(), data.GetProperty("previousStatus").ValueKind));
        Assert.Equal(
            ("4000.00", "INR", "Fraud", OpenedAt.AddDays(7), Now),
            (data.GetProperty("amount").GetString(), data.GetProperty("currency").GetString(), data.GetProperty("reason").GetString(),
             data.GetProperty("respondBy").GetDateTimeOffset(), data.GetProperty("occurredAt").GetDateTimeOffset()));
    }

    private static PaymentAttempt Started(PaymentMethod method = PaymentMethod.Card) =>
        PaymentAttempt.Start(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "client-a",
            new Money(10_000m, Fixtures.Inr),
            method switch
            {
                PaymentMethod.Card => new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", "IN"),
                PaymentMethod.Netbanking => new PaymentInstrument(PaymentMethod.Netbanking, "Sandbox Bank"),
                _ => new PaymentInstrument(PaymentMethod.Upi, "success@sandbox"),
            },
            Fixtures.Start,
            TimeSpan.FromMinutes(10));

    private static PaymentAttempt Captured(PaymentMethod method = PaymentMethod.Card)
    {
        var payment = Started(method);
        payment.Authorize(Reference, Fixtures.Start.AddSeconds(1));
        payment.Capture(PaymentIdentifiers.Payment(payment.AttemptId), Fixtures.Start.AddSeconds(2));
        return payment;
    }

    private static CardDisputeNotice Notice(decimal amount, CardDisputeReason reason = CardDisputeReason.Fraud) =>
        new("sbx_cbk_1", Reference, new Money(amount, Fixtures.Inr), reason, OpenedAt, OpenedAt.AddDays(7));

    private static CardDispute Open(decimal amount = 1_000m, CardDisputeReason reason = CardDisputeReason.Fraud) =>
        CardDispute.Open(Guid.NewGuid(), Captured(), Notice(amount, reason), Now);

    private static string Refused(Action action) => Assert.Throws<GatewayRuleException>(action).Code;
}
