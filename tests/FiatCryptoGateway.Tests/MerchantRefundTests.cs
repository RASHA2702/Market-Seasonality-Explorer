using System.Text.Json;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Tests;

/// <summary>The rules a merchant's refund must pass, the refund's own life, its journal entry and its notifications.</summary>
public sealed class MerchantRefundTests
{
    private static readonly DateTimeOffset TakenAt = Fixtures.Start;
    private static readonly MerchantRefundPolicy Policy = new(TimeSpan.FromDays(180), 50_000m);

    public static TheoryData<OrderStatus> NotPaidToTheMerchant =>
        [.. Enum.GetValues<OrderStatus>().Where(status => status != OrderStatus.Completed)];

    // ---- the rules ----

    [Theory]
    [MemberData(nameof(NotPaidToTheMerchant))]
    public void OnlyAnOrderTheMerchantWasPaidFor_IsRefundedByTheMerchant(OrderStatus status)
    {
        Assert.Equal("REFUND_NOT_ALLOWED", Refused(() => MerchantRefundRules.EnsureMerchantPaid(status)));
        MerchantRefundRules.EnsureMerchantPaid(OrderStatus.Completed);
    }

    [Fact]
    public void TheSettings_StartAtAHundredAndEightyDays_AndFiftyThousandOwed()
    {
        var policy = new RefundOptions().ToPolicy();

        Assert.Equal((TimeSpan.FromDays(180), 50_000m), (policy.Window, policy.MaxOwedByMerchant));
    }

    [Fact]
    public void ARefund_IsAllowed_UpToTheLastDayOfTheWindow_AndNotAMomentLater()
    {
        Judge(now: TakenAt.AddDays(180));

        Assert.Equal("REFUND_WINDOW_CLOSED", Refused(() => Judge(now: TakenAt.AddDays(180).AddTicks(1))));
    }

    [Fact]
    public void Refunds_AddUpToNoMoreThanWasTaken()
    {
        Judge(alreadyRefunded: 4_000m, requested: 6_000m);

        var tooMuch = Assert.Throws<GatewayRuleException>(() => Judge(alreadyRefunded: 4_000m, requested: 6_000.01m));
        var nothingLeft = Assert.Throws<GatewayRuleException>(() => Judge(alreadyRefunded: 10_000m, requested: 0.01m));
        Assert.Equal(("REFUND_EXCEEDS_PAYMENT", "REFUND_EXCEEDS_PAYMENT"), (tooMuch.Code, nothingLeft.Code));
        Assert.Contains("6000.00 INR", tooMuch.Message, StringComparison.Ordinal); // says how much is left
        Assert.Equal("All of this payment has been refunded.", nothingLeft.Message);
    }

    [Fact]
    public void AMerchant_OwesTheGatewayNoMoreThanTheLimit_PendingRefundsIncluded()
    {
        Judge(owed: 49_000m, requested: 1_000m);

        var refused = Assert.Throws<GatewayRuleException>(() => Judge(owed: 49_000m, requested: 1_000.01m));
        Assert.Equal("MERCHANT_REFUND_LIMIT", refused.Code);
        Assert.Contains("50000 INR", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefund_IsInTheCurrencyThePaymentWasTakenIn_AndForMoreThanNothing()
    {
        Assert.Equal("REFUND_CURRENCY_MISMATCH", Refused(() => Judge(requested: new Money(10m, Fixtures.Usd))));
        Assert.Equal("INVALID_REQUEST", Refused(() => Judge(requested: 0m)));
    }

    [Fact]
    public void ARuleBreach_IsReportedForWhatWentWrong_EvenWhenSeveralRulesAreBroken()
    {
        // A refund in another currency is a currency mismatch, not "too much" or "too late", however large or late it is.
        Assert.Equal(
            "REFUND_CURRENCY_MISMATCH",
            Refused(() => Judge(requested: new Money(1_000_000m, Fixtures.Usd), now: TakenAt.AddDays(400))));
        Assert.Equal("REFUND_WINDOW_CLOSED", Refused(() => Judge(requested: 20_000m, now: TakenAt.AddDays(181))));
    }

    [Theory]
    [InlineData(0, 0, 1, 10_000, 10_000)]             // nothing refunded, nothing owed: all of it
    [InlineData(4_000, 0, 1, 6_000, 6_000)]           // what is left of the payment
    [InlineData(4_000, 49_000, 1, 6_000, 1_000)]      // what the merchant may still owe is less than what is left
    [InlineData(4_000, 44_000, 1, 6_000, 6_000)]      // exactly as much as is left
    [InlineData(0, 49_999.99, 1, 10_000, 0.01)]       // one more paisa
    [InlineData(0, 50_000, 1, 10_000, 0)]             // the merchant owes all it may
    [InlineData(0, 72_000, 1, 10_000, 0)]             // or more, for disputes the network took back
    [InlineData(10_000, 0, 1, 0, 0)]                  // all of it is refunded
    [InlineData(4_000, 0, 180, 6_000, 6_000)]         // the last moment of the time to refund
    [InlineData(4_000, 0, 180.0001, 6_000, 0)]        // and after it
    public void WhatCanStillBeRefunded_IsWhatTheRulesWouldLetThrough_AndNotAPaisaMore(
        decimal alreadyRefunded, decimal owed, double daysAfter, decimal left, decimal most)
    {
        var facts = Facts(alreadyRefunded, owed, TakenAt.AddDays(daysAfter));

        var allowance = MerchantRefundRules.Allowance(Policy, facts);

        Assert.Equal((left, most), (allowance.Left.Amount, allowance.Most.Amount));
        Assert.Equal((Fixtures.Inr, Fixtures.Inr), (allowance.Left.Asset, allowance.Most.Asset));
        Assert.Equal(TakenAt.AddDays(180), allowance.Until);
        if (allowance.Most.IsPositive)
        {
            MerchantRefundRules.EnsureAllowed(Policy, facts, allowance.Most);
        }

        Assert.Throws<GatewayRuleException>(
            () => MerchantRefundRules.EnsureAllowed(Policy, facts, allowance.Most.Add(Money.Smallest(Fixtures.Inr))));
    }

    [Fact]
    public void WhatCanStillBeRefunded_IsRoundedDownToWhatTheCurrencyHas()
    {
        // A limit in whole paise leaves no fraction in rupees; a currency without decimals shows the rounding.
        var yen = Asset.Fiat("JPY", 0, "Japanese yen");
        var facts = new MerchantRefundFacts(new Money(10_000m, yen), TakenAt, 0m, 49_000.5m, TakenAt);

        Assert.Equal(999m, MerchantRefundRules.Allowance(Policy, facts).Most.Amount);
    }

    // ---- the refund ----

    [Fact]
    public void ANewRefund_IsPending_WithTheMerchantsReasonTrimmed_AndOneEventInItsHistory()
    {
        var refund = NewRefund(reason: "  Item returned by the customer.\n ");

        Assert.Equal((MerchantRefundStatus.Pending, "Item returned by the customer.", (DateTimeOffset?)null), (refund.Status, refund.Reason, refund.RefundedAt));
        Assert.Equal((Fixtures.Start, Fixtures.Start), (refund.CreatedAt, refund.UpdatedAt));
        var only = Assert.Single(refund.Events);
        Assert.Equal((1, (MerchantRefundStatus?)null, MerchantRefundStatus.Pending, "REFUND_REQUESTED"), (only.Sequence, only.From, only.To, only.Reason));
        Assert.Equal(PaymentIdentifiers.MerchantRefund(refund.RefundId), refund.ProviderRefundId);
    }

    [Fact]
    public void CompletingARefund_RecordsWhenTheNetworkReturnedTheMoney_AndHappensOnce()
    {
        var refund = NewRefund();
        var networkTime = Fixtures.Start.AddSeconds(2);

        refund.Complete(networkTime, Fixtures.Start.AddSeconds(3));

        Assert.Equal((MerchantRefundStatus.Succeeded, networkTime, Fixtures.Start.AddSeconds(3)), (refund.Status, refund.RefundedAt!.Value, refund.UpdatedAt));
        Assert.Equal(
            [(1, (MerchantRefundStatus?)null, MerchantRefundStatus.Pending, "REFUND_REQUESTED"), (2, MerchantRefundStatus.Pending, MerchantRefundStatus.Succeeded, "REFUNDED")],
            refund.Events.Select(entry => (entry.Sequence, entry.From, entry.To, entry.Reason)));
        Assert.Throws<InvalidOperationException>(() => refund.Complete(networkTime, Fixtures.Start.AddSeconds(4)));
        Assert.Equal(2, refund.Events.Count);
    }

    [Fact]
    public void ACopy_IsIndependentOfTheOriginal()
    {
        var refund = NewRefund();
        var copy = refund.Copy();

        copy.Complete(Fixtures.Start, Fixtures.Start);

        Assert.Equal((MerchantRefundStatus.Pending, 1), (refund.Status, refund.Events.Count));
        Assert.Equal((MerchantRefundStatus.Succeeded, 2, refund.RefundId, refund.Reason), (copy.Status, copy.Events.Count, copy.RefundId, copy.Reason));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void EveryRefund_NeedsAReason(string? reason) =>
        Assert.Equal("REASON_REQUIRED", Refused(() => NewRefund(reason: reason!)));

    [Fact]
    public void AReason_IsAtMostFiveHundredCharacters()
    {
        Assert.Equal(500, NewRefund(reason: new string('a', 500)).Reason.Length);
        Assert.Equal("REASON_REQUIRED", Refused(() => NewRefund(reason: new string('a', 501))));
    }

    [Theory]
    [InlineData("Customer card 4111111111111111 refunded")]
    [InlineData("Card 4111 1111 1111 1111")]
    [InlineData("Card 4111-1111-1111-1111")]
    [InlineData("Amex 3782 822463 10005")]
    [InlineData("Shortest 4222222222222")]
    [InlineData("Bad\u0000character")]
    [InlineData("Bell\u0007")]
    public void AReason_NeverHoldsACardNumber_OrControlCharacters(string reason) =>
        Assert.Equal("INVALID_REASON", Refused(() => NewRefund(reason: reason)));

    [Theory]
    [InlineData("Order 123456789012 returned")] // twelve digits: an order number, not a card number
    [InlineData("Returned on 2026-11-24, ticket 4111 1111")]
    [InlineData("Line one\nLine two\tand a tab")]
    public void AReason_MayHoldOtherNumbers_AndLineBreaks(string reason) =>
        Assert.Equal(reason, NewRefund(reason: reason).Reason);

    [Fact]
    public void ARefundOfNothing_OrWithoutIdentifiers_IsRefused()
    {
        Assert.Equal("INVALID_REQUEST", Refused(() => NewRefund(amount: 0m)));
        Assert.Throws<ArgumentException>(() => MerchantRefund.Request(
            Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), "client-a", new Money(1m, Fixtures.Inr), "Returned.", "gp_mrf_x", Fixtures.Start));
        Assert.Throws<ArgumentException>(() => MerchantRefund.Request(
            Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), "client-a", new Money(1m, Fixtures.Inr), "Returned.", "gp_mrf_x", Fixtures.Start));
        Assert.Throws<ArgumentException>(() => MerchantRefund.Request(
            Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, "client-a", new Money(1m, Fixtures.Inr), "Returned.", "gp_mrf_x", Fixtures.Start));
    }

    // ---- the books ----

    [Fact]
    public void ADoneRefund_IsBooked_AsMoneyTheMerchantOwes_PaidOutOfTheProcessorsClearing()
    {
        var refund = NewRefund(amount: 2_500m);
        var networkTime = Fixtures.Start.AddSeconds(2);
        refund.Complete(networkTime, Fixtures.Start.AddSeconds(3));

        var entry = MerchantRefundPostings.Refunded(refund, GatewayProcessorProvider.ProviderName, Fixtures.Start.AddSeconds(3));

        Assert.Equal((EntryKinds.FiatRefunded, (Guid?)refund.OrderId, Fixtures.Start.AddSeconds(3)), (entry.Kind, entry.OrderId, entry.PostedAt));
        Assert.Equal(
            [
                ("assets:receivable_from_merchants", EntrySide.Debit, 2_500m, Fixtures.Inr.Id),
                ("assets:psp_clearing:gateway-processor", EntrySide.Credit, 2_500m, Fixtures.Inr.Id),
            ],
            entry.Lines.Select(line => (line.Account.Code, line.Side, line.Amount.Amount, line.Account.Asset)));
        Assert.Equal(
            new ExternalReference(GatewayProcessorProvider.ProviderName, refund.ProviderRefundId, refund.Amount, networkTime),
            entry.External);
    }

    [Fact]
    public void APendingRefund_IsNotBooked() =>
        Assert.Throws<InvalidOperationException>(() => MerchantRefundPostings.Refunded(NewRefund(), GatewayProcessorProvider.ProviderName, Fixtures.Start));

    // ---- the merchant's notifications ----

    [Fact]
    public void EachStep_IsOneNotification_InSequence_ToTheMerchantWhoseRefundItIs()
    {
        var refund = NewRefund(amount: 2_500m);
        var requested = Assert.Single(MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 0));
        refund.Complete(Fixtures.Start.AddSeconds(2), Fixtures.Start.AddSeconds(3));

        Assert.Single(MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 1));
        var both = MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 0);
        Assert.Empty(MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 2));

        Assert.Equal([1, 2], both.Select(message => message.Sequence));
        Assert.All(both, message => Assert.Equal(
            ("client-a", MerchantRefundNotifications.RefundAggregate, refund.RefundId, MerchantRefundNotifications.StatusChanged, 0),
            (message.ClientId, message.AggregateType, message.AggregateId, message.EventType, message.Attempts)));
        Assert.Equal(Fixtures.Start, requested.OccurredAt);

        using var payload = JsonDocument.Parse(both[1].Payload);
        var root = payload.RootElement;
        Assert.Equal((both[1].MessageId.ToString(), "refund.status_changed"), (root.GetProperty("id").GetString(), root.GetProperty("type").GetString()));
        var data = root.GetProperty("data");
        Assert.Equal(
            (refund.RefundId.ToString(), refund.OrderId.ToString(), 2, "Succeeded", "Pending", "2500.00", "INR"),
            (data.GetProperty("refundId").GetString(), data.GetProperty("orderId").GetString(), data.GetProperty("sequence").GetInt32(),
             data.GetProperty("status").GetString(), data.GetProperty("previousStatus").GetString(),
             data.GetProperty("amount").GetString(), data.GetProperty("currency").GetString()));
        Assert.Equal(
            (Fixtures.Start.AddSeconds(3), Fixtures.Start.AddSeconds(3)),
            (both[1].OccurredAt, data.GetProperty("occurredAt").GetDateTimeOffset())); // when the step happened, not when the refund was asked
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(requested.Payload).RootElement.GetProperty("data").GetProperty("previousStatus").ValueKind);
    }

    [Fact]
    public void TheNotification_NeverCarriesTheMerchantsReason()
    {
        var refund = NewRefund(reason: "Customer Asha Verma returned it.");

        Assert.DoesNotContain("Asha", Assert.Single(MerchantRefundNotifications.ForNewEvents(refund, storedEvents: 0)).Payload, StringComparison.Ordinal);
    }

    private static void Judge(decimal requested = 1_000m, decimal alreadyRefunded = 0m, decimal owed = 0m, DateTimeOffset? now = null) =>
        Judge(new Money(requested, Fixtures.Inr), alreadyRefunded, owed, now);

    private static void Judge(Money requested, decimal alreadyRefunded = 0m, decimal owed = 0m, DateTimeOffset? now = null) =>
        MerchantRefundRules.EnsureAllowed(Policy, Facts(alreadyRefunded, owed, now), requested);

    private static MerchantRefundFacts Facts(decimal alreadyRefunded = 0m, decimal owed = 0m, DateTimeOffset? now = null) =>
        new(new Money(10_000m, Fixtures.Inr), TakenAt, alreadyRefunded, owed, now ?? TakenAt.AddDays(1));

    private static MerchantRefund NewRefund(decimal amount = 1_000m, string reason = "Item returned by the customer.")
    {
        var refundId = Guid.NewGuid();
        return MerchantRefund.Request(
            refundId, Guid.NewGuid(), Guid.NewGuid(), "client-a", new Money(amount, Fixtures.Inr), reason, PaymentIdentifiers.MerchantRefund(refundId), Fixtures.Start);
    }

    private static string Refused(Action action) => Assert.Throws<GatewayRuleException>(action).Code;
}
