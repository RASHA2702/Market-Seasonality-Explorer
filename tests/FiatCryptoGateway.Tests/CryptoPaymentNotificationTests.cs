using System.Text.Json;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

public sealed class CryptoPaymentMerchantViewTests
{
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(20);

    [Theory]
    [InlineData(CryptoPaymentStatus.AwaitingDeposit, "AwaitingDeposit")]
    [InlineData(CryptoPaymentStatus.Confirming, "Confirming")]
    [InlineData(CryptoPaymentStatus.Received, "Received")]
    [InlineData(CryptoPaymentStatus.ReadyToSettle, "ReadyToSettle")]
    [InlineData(CryptoPaymentStatus.SettlementSent, "SettlementSent")]
    [InlineData(CryptoPaymentStatus.Completed, "Completed")]
    [InlineData(CryptoPaymentStatus.Expired, "Expired")]
    [InlineData(CryptoPaymentStatus.RefundPending, "RefundPending")]
    [InlineData(CryptoPaymentStatus.Refunded, "Refunded")]
    [InlineData(CryptoPaymentStatus.Failed, "Failed")]
    [InlineData(CryptoPaymentStatus.Sold, "Sold")]
    [InlineData(CryptoPaymentStatus.PayoutInitiated, "PayoutInitiated")]
    [InlineData(CryptoPaymentStatus.PayoutFailed, "PayoutFailed")]
    [InlineData(CryptoPaymentStatus.ComplianceReview, "OnHold")]
    [InlineData(CryptoPaymentStatus.ComplianceRejected, "OnHold")]
    [InlineData(CryptoPaymentStatus.Frozen, "OnHold")]
    public void ReviewRejectionAndFreezing_AllLookTheSameToAMerchant(CryptoPaymentStatus status, string shown)
    {
        Assert.Equal(shown, CryptoPaymentMerchantView.Status(status));
    }

    [Fact]
    public void AMerchantsEvents_AreNumberedOnTheirOwn_WithTheHoldCollapsedAndNothingRevealed()
    {
        var payment = CryptoFixtures.Frozen();                                  // received, rejected, then frozen and reported
        payment.Review(ReviewActionKind.ReleaseForRefund, "officer", "Release instructed in writing.", null, Later);
        payment.RecordRefund(CryptoFixtures.Refund(payment, feeKept: 0m), Later);

        var events = CryptoPaymentMerchantView.Events(payment);

        Assert.Equal(
            [("AwaitingDeposit", 1), ("Confirming", 2), ("Received", 3), ("OnHold", 4), ("RefundPending", 5), ("Refunded", 6)],
            events.Select(step => (step.To, step.Sequence)));
        Assert.Equal([null, "AwaitingDeposit", "Confirming", "Received", "OnHold", "RefundPending"], events.Select(step => step.From));
        Assert.Equal("ON_HOLD", events[3].Reason);
        Assert.Equal("REFUND_STARTED", events[4].Reason);                       // the reason a held payment is refunded is not shown
        var shown = JsonSerializer.Serialize(events);
        foreach (var word in new[] { "Frozen", "FROZEN", "Rejected", "REJECTED", "ComplianceReview", "COMPLIANCE", "REPORT", "STR-" })
        {
            Assert.DoesNotContain(word, shown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WhyADepositIsRefunded_IsShown()
    {
        var wrongAmount = CryptoFixtures.RefundPending();
        var late = CryptoFixtures.Payment();
        late.RecordDeposit(CryptoFixtures.Deposit(late, seenAt: late.PayBy.AddMinutes(1)), Later);
        late.RecordConfirmations(CryptoFixtures.DepositHash, CryptoFixtures.RequiredConfirmations, CryptoFixtures.RequiredConfirmations, Later);

        Assert.Equal("DEPOSIT_AMOUNT_MISMATCH", CryptoPaymentMerchantView.Events(wrongAmount)[^1].Reason);
        Assert.Equal("DEPOSIT_AFTER_DEADLINE", CryptoPaymentMerchantView.Events(late)[^1].Reason);
    }

    [Fact]
    public void AnApprovedPayment_ShowsEveryStepWithItsOwnReason()
    {
        var payment = CryptoFixtures.SettlementSent();

        var events = CryptoPaymentMerchantView.Events(payment);

        Assert.Equal(
            ["PAYMENT_CREATED", "DEPOSIT_SEEN", "DEPOSIT_CONFIRMED", "COMPLIANCE_APPROVED", "SETTLEMENT_BROADCAST"],
            events.Select(step => step.Reason));
        Assert.Equal([1, 2, 3, 4, 5], events.Select(step => step.Sequence));
    }

    [Fact]
    public void ThePaymentIsRequired()
    {
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentMerchantView.Events(null!));
    }
}

public sealed class CryptoPaymentNotificationTests
{
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(20);

    [Fact]
    public void Notifications_CoverOnlyNewStepsAMerchantCanSee()
    {
        var payment = CryptoFixtures.Payment();
        var created = CryptoPaymentNotifications.ForNewEvents(payment, storedEvents: 0);
        var stored = payment.Events.Count;
        payment.AttachDepositAddress("test-custody", CryptoFixtures.DepositAddress);
        payment.RecordDeposit(CryptoFixtures.Deposit(payment), Later);
        payment.RecordConfirmations(CryptoFixtures.DepositHash, CryptoFixtures.RequiredConfirmations, CryptoFixtures.RequiredConfirmations, Later);
        payment.ApplyCompliance(CryptoFixtures.Decision(payment, ComplianceOutcome.Rejected), Later);
        payment.Review(ReviewActionKind.FreezeAndReport, "officer", "Reported.", "STR-1", Later);
        var held = CryptoPaymentNotifications.ForNewEvents(payment, stored);
        stored = payment.Events.Count;
        payment.Review(ReviewActionKind.ReleaseForRefund, "officer", "Release instructed.", null, Later);
        var released = CryptoPaymentNotifications.ForNewEvents(payment, stored);

        Assert.Equal([("AwaitingDeposit", 1)], created.Select(Describe));
        Assert.Equal([("Confirming", 2), ("Received", 3), ("OnHold", 4)], held.Select(Describe));
        // Payment event 6 is the merchant's 5th: the hidden rejection and freeze (events 4 and 5) leave no gap.
        var refund = Assert.Single(released);
        Assert.Equal(("RefundPending", 5), Describe(refund));
        Assert.Equal(6, refund.Sequence);
        foreach (var word in new[] { "Frozen", "FROZEN", "Reject", "REJECT", "STR-1", "REPORT", "Compliance", "COMPLIANCE" })
        {
            Assert.All(created.Concat(held).Concat(released), message => Assert.DoesNotContain(word, message.Payload, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void NothingNewMeansNoNotification()
    {
        var payment = CryptoFixtures.Payment();

        Assert.Empty(CryptoPaymentNotifications.ForNewEvents(payment, payment.Events.Count));
    }

    [Fact]
    public void Payload_CarriesTheEventIdAndTheMerchantView()
    {
        var payment = CryptoFixtures.Payment();

        var message = Assert.Single(CryptoPaymentNotifications.ForNewEvents(payment, storedEvents: 0));

        using var json = JsonDocument.Parse(message.Payload);
        var root = json.RootElement;
        Assert.Equal(message.MessageId, root.GetProperty("id").GetGuid());
        Assert.Equal("crypto_payment.status_changed", root.GetProperty("type").GetString());
        var data = root.GetProperty("data");
        Assert.Equal(payment.PaymentId, data.GetProperty("paymentId").GetGuid());
        Assert.Equal("AwaitingDeposit", data.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("previousStatus").ValueKind);
        Assert.Equal("PAYMENT_CREATED", data.GetProperty("reason").GetString());
        Assert.Equal((Fixtures.ClientId, "crypto_payment", payment.PaymentId, 1), (message.ClientId, message.AggregateType, message.AggregateId, message.Sequence));
        Assert.Equal(Fixtures.Start, message.OccurredAt);
    }

    [Fact]
    public void ThePaymentIsRequired()
    {
        Assert.Throws<ArgumentNullException>(() => CryptoPaymentNotifications.ForNewEvents(null!, 0));
    }

    private static (string Status, int Sequence) Describe(OutboxMessage message)
    {
        using var json = JsonDocument.Parse(message.Payload);
        var data = json.RootElement.GetProperty("data");
        return (data.GetProperty("status").GetString()!, data.GetProperty("sequence").GetInt32());
    }
}

/// <summary>A payment's notifications are queued with each saved change and delivered, signed, like an order's.</summary>
public sealed class CryptoPaymentWebhookDeliveryTests
{
    private const string Secret = "test-only-merchant-webhook-secret-0123456789";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task EachSavedChange_QueuesItsNotifications_InSequence()
    {
        var outbox = new InMemoryOutbox();
        var store = new InMemoryCryptoPaymentStore(new InMemoryLedgerStore(), outbox);
        var payment = CryptoFixtures.Payment();
        await store.AddAsync(payment, None);
        payment.AttachDepositAddress("test-custody", CryptoFixtures.DepositAddress);
        payment.RecordDeposit(CryptoFixtures.Deposit(payment), Fixtures.Start.AddMinutes(1));
        await store.SaveAsync(payment, [], None);
        await store.SaveAsync(payment, [], None);                                 // nothing new: nothing more is queued
        payment.RecordConfirmations(CryptoFixtures.DepositHash, CryptoFixtures.RequiredConfirmations, CryptoFixtures.RequiredConfirmations, Fixtures.Start.AddMinutes(2));
        await store.SaveAsync(payment, [], None);

        var queued = await outbox.ListForAggregateAsync(payment.PaymentId, None);

        Assert.Equal([1, 2, 3], queued.Select(message => message.Sequence));
    }

    [Fact]
    public async Task ANotification_IsSignedWithTheMerchantSecretAndDeliveredOnce()
    {
        var time = new ManualTimeProvider(Fixtures.Start);
        var outbox = new InMemoryOutbox();
        var sender = new RecordingSender();
        var dispatcher = new MerchantWebhookDispatcher(
            outbox,
            new FixedTargets(new MerchantWebhookTarget(new Uri("https://merchant.example/hooks"), Secret)),
            sender,
            Options.Create(new WebhookOptions()),
            time,
            NullLogger<MerchantWebhookDispatcher>.Instance);
        var store = new InMemoryCryptoPaymentStore(new InMemoryLedgerStore(), outbox);
        var payment = CryptoFixtures.Payment();
        await store.AddAsync(payment, None);

        Assert.Equal(1, await dispatcher.DispatchDueAsync(None));
        Assert.Equal(0, await dispatcher.DispatchDueAsync(None));

        var sent = Assert.Single(sender.Sent);
        Assert.True(WebhookSignature.Verify(Secret, sent.Signature, sent.Body, time.GetUtcNow(), TimeSpan.FromMinutes(5)));
        using var json = JsonDocument.Parse(sent.Body);
        Assert.Equal("crypto_payment.status_changed", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(payment.PaymentId, json.RootElement.GetProperty("data").GetProperty("paymentId").GetGuid());
    }

    private sealed class FixedTargets(MerchantWebhookTarget target) : IMerchantWebhookTargets
    {
        public Task<MerchantWebhookTarget?> FindAsync(string clientId, CancellationToken cancellationToken) =>
            Task.FromResult(clientId == Fixtures.ClientId ? target : null);
    }

    private sealed class RecordingSender : IWebhookSender
    {
        public List<(Uri Url, Guid EventId, string Body, string Signature)> Sent { get; } = [];

        public Task<WebhookDeliveryResult> SendAsync(
            Uri url, bool onTheInternetOnly, Guid eventId, string body, string signature, CancellationToken cancellationToken)
        {
            Sent.Add((url, eventId, body, signature));
            return Task.FromResult(WebhookDeliveryResult.Success);
        }
    }
}
