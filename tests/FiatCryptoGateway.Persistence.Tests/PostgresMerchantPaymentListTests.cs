using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// What a merchant reads on its own page, from the real database: its orders and its payments in crypto as one list, and its refunds, in
/// the same order and with the same figures as each payment kept on its own.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresMerchantPaymentListTests(PostgresFixture fixture)
{
    private const string Processor = "Processor";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task OrdersAndPaymentsInCrypto_AreOneList_NewestFirst_WithTheirRefundsAndDisputes()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 3, 6, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor, new Dictionary<string, string?> { ["Gateway:Payouts:CoolingOffHours"] = "0" });
        var merchant = await PaidInRupeesTooAsync(services);
        async Task<T> Later<T>(Task<T> made)
        {
            var result = await made;
            time.Advance(TimeSpan.FromMicroseconds(1));
            return result;
        }

        var refunded = await Later(CompletedOrderAsync(services, merchant));
        var disputed = await Later(CompletedOrderAsync(services, merchant));
        var held = await Later(OrderAsync(services, merchant, 20_000m));
        var inStablecoin = await Later(CryptoPaymentAsync(services, merchant, settleIn: null));
        var inRupees = await Later(CryptoPaymentAsync(services, merchant, settleIn: "INR"));
        var unpaid = await Later(OrderAsync(services, merchant, 1_234.56m));
        await services.GetRequiredService<PaymentProcessor>().StartAsync(held.OrderId, Card(time), None);
        await RefundAsync(services, refunded, 2_500m);
        await PendingRefundAsync(services, refunded, 1_000.50m);
        await services.GetRequiredService<SandboxDisputeSimulator>().OpenAsync(merchant, disputed.OrderId, null, CardDisputeReason.Fraud, None);

        await using var other = fixture.BuildServices(time, Processor);
        var listed = await other.GetRequiredService<IMerchantPaymentList>().ListAsync(merchant, null, null, 100, None);

        var expected = new[]
        {
            Row(unpaid, OrderStatus.AwaitingFiatPayment),
            Row(inRupees),
            Row(inStablecoin),
            Row(held, OrderStatus.ComplianceReview),
            Row(disputed, OrderStatus.Completed) with { Dispute = CardDisputeStatus.Open },
            Row(refunded, OrderStatus.Completed) with { Refunded = new Money(3_500.50m, refunded.Quote.SourceAmount.Asset) },
        };
        Assert.Equal(expected, listed);
        Assert.Equal(
            [("INR", "9768.00"), ("USDC@ethereum", inStablecoin.Quote.Settlement.Amount.ToFixedString())],
            new[] { listed[1], listed[2] }.Select(row => (row.MerchantGets.Asset.Id.ToString(), row.MerchantGets.ToFixedString())));
        Assert.Equal("OnHold", listed[3].Status.Name);

        // A dispute that has ended is shown as it ended.
        var disputes = other.GetRequiredService<CardDisputeService>();
        await disputes.AcceptAsync(merchant, Assert.Single(await disputes.ListForOrderAsync(merchant, disputed.OrderId, None)).DisputeId, None);
        Assert.Equal(CardDisputeStatus.Lost, (await other.GetRequiredService<IMerchantPaymentList>().ListAsync(merchant, null, null, 100, None))[4].Dispute);
    }

    [Fact]
    public async Task PaymentsMadeAtTheSameMoment_ArePagedWithoutRepeatingOrLosingAny_InTheOrderTheyHaveInMemory()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 3, 7, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var made = new List<(DateTimeOffset At, Guid Id)>();
        for (var count = 0; count < 15; count++)
        {
            if (count is 5 or 10)
            {
                time.Advance(TimeSpan.FromMicroseconds(1)); // three moments, five payments of both kinds at each
            }

            made.Add((time.GetUtcNow(), count % 2 == 0
                ? (await OrderAsync(services, merchant)).OrderId
                : (await CryptoPaymentAsync(services, merchant, settleIn: null)).PaymentId));
        }

        var expected = made.OrderByDescending(payment => payment.At).ThenByDescending(payment => payment.Id).Select(payment => payment.Id).ToList();
        var list = services.GetRequiredService<IMerchantPaymentList>();

        Assert.Equal(expected, (await list.ListAsync(merchant, null, null, 100, None)).Select(payment => payment.PaymentId));
        foreach (var size in new[] { 1, 2, 4, 7 })
        {
            var shown = new List<MerchantPaymentSummary>();
            while (await list.ListAsync(merchant, null, shown.Count == 0 ? null : new ListPosition(shown[^1].CreatedAt, shown[^1].PaymentId), size, None) is { Count: > 0 } page)
            {
                Assert.InRange(page.Count, 1, size);
                shown.AddRange(page);
                Assert.InRange(shown.Count, 1, expected.Count); // or pages that start over would never end
            }

            Assert.Equal(expected, shown.Select(payment => payment.PaymentId));
        }
    }

    [Fact]
    public async Task ASearch_FindsAPaymentsId_OrACustomersWholeId_AmongTheMerchantsOwn()
    {
        await using var services = fixture.BuildServices(TimeProvider.System, Processor, configure: AnyCustomer);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var another = await PostgresOrders.NewMerchantAsync(services);
        var order = await OrderAsync(services, merchant, customer: "asha");
        var inCrypto = await CryptoPaymentAsync(services, merchant, settleIn: null, customer: "asha");
        var theirs = await OrderAsync(services, another, customer: "asha");
        // This merchant's customers have identifiers like the gateway's own: here one is the ID of another of its payments.
        var alike = await OrderAsync(services, merchant, customer: order.OrderId.ToString());

        async Task<Guid[]> Found(string client, string text) =>
            [.. (await services.GetRequiredService<IMerchantPaymentList>().ListAsync(client, MerchantPaymentSearch.Of(text), null, 100, None))
                .Select(payment => payment.PaymentId).Order()];

        Assert.Equal(new[] { order.OrderId, inCrypto.PaymentId }.Order(), await Found(merchant, "asha"));
        Assert.Equal([inCrypto.PaymentId], await Found(merchant, inCrypto.PaymentId.ToString().ToUpperInvariant()));
        Assert.Equal(new[] { order.OrderId, alike.OrderId }.Order(), await Found(merchant, order.OrderId.ToString()));
        Assert.Equal([theirs.OrderId], await Found(another, "asha"));
        Assert.Empty(await Found(merchant, theirs.OrderId.ToString()));
        foreach (var text in new[] { "Asha", "ash", "ash%", "' OR '1'='1", Guid.NewGuid().ToString() })
        {
            Assert.Empty(await Found(merchant, text));
        }
    }

    [Fact]
    public async Task ASearch_IsPaged_ThroughBothKinds()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 3, 8, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor, configure: AnyCustomer);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var wanted = new List<Guid>();
        for (var count = 0; count < 4; count++)
        {
            wanted.Add(count % 2 == 0
                ? (await OrderAsync(services, merchant, customer: "asha")).OrderId
                : (await CryptoPaymentAsync(services, merchant, settleIn: null, customer: "asha")).PaymentId);
            time.Advance(TimeSpan.FromSeconds(1));
            await OrderAsync(services, merchant, customer: "ravi");
            time.Advance(TimeSpan.FromSeconds(1));
        }

        var list = services.GetRequiredService<IMerchantPaymentList>();
        var search = MerchantPaymentSearch.Of("asha");
        var first = await list.ListAsync(merchant, search, null, 3, None);
        var rest = await list.ListAsync(merchant, search, new ListPosition(first[^1].CreatedAt, first[^1].PaymentId), 3, None);

        Assert.Equal([wanted[3], wanted[2], wanted[1]], first.Select(payment => payment.PaymentId));
        Assert.Equal([wanted[0]], rest.Select(payment => payment.PaymentId));
    }

    [Fact]
    public async Task AMerchantsRefunds_AreListedNewestFirst_WhicheverPaymentTheyAreOf_APageAtATime()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2034, 3, 9, 9, 0, 0, TimeSpan.Zero));
        await using var services = fixture.BuildServices(time, Processor);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var another = await PostgresOrders.NewMerchantAsync(services);
        var first = await CompletedOrderAsync(services, merchant);
        var second = await CompletedOrderAsync(services, merchant);
        var theirs = await RefundAsync(services, await CompletedOrderAsync(services, another), 1m);
        var made = new List<MerchantRefund>();
        for (var count = 0; count < 7; count++)
        {
            made.Add(await RefundAsync(services, count % 2 == 0 ? first : second, 100m + count));
            time.Advance(count is 1 or 2 ? TimeSpan.Zero : TimeSpan.FromMicroseconds(1)); // three of them at the same moment
        }

        made.Add(await PendingRefundAsync(services, first, 5m));
        var expected = made.OrderByDescending(refund => refund.CreatedAt).ThenByDescending(refund => refund.RefundId)
            .Select(refund => (refund.RefundId, refund.OrderId, refund.Amount, refund.Status)).ToList();
        var store = services.GetRequiredService<IMerchantRefundStore>();

        Assert.Equal(
            expected,
            (await store.ListForMerchantAsync(merchant, null, 100, None)).Select(refund => (refund.RefundId, refund.OrderId, refund.Amount, refund.Status)));
        Assert.Equal([theirs.RefundId], (await store.ListForMerchantAsync(another, null, 100, None)).Select(refund => refund.RefundId));
        Assert.Empty(await store.ListForMerchantAsync("nobody", null, 100, None));
        foreach (var size in new[] { 1, 3 })
        {
            var shown = new List<MerchantRefund>();
            while (await store.ListForMerchantAsync(merchant, shown.Count == 0 ? null : new ListPosition(shown[^1].CreatedAt, shown[^1].RefundId), size, None) is { Count: > 0 } page)
            {
                Assert.InRange(page.Count, 1, size);
                shown.AddRange(page);
                Assert.InRange(shown.Count, 1, expected.Count);
            }

            Assert.Equal(expected.Select(refund => refund.RefundId), shown.Select(refund => refund.RefundId));
        }
    }

    // ---- helpers ----

    private static MerchantPaymentSummary Row(PaymentOrder order, OrderStatus status) => new(
        order.OrderId, MerchantPaymentStatus.Of(status), order.CreatedAt, order.CustomerId,
        order.Quote.SourceAmount, order.Quote.SourceAmount, order.Quote.DestinationAmount, null, null);

    private static MerchantPaymentSummary Row(CryptoPaymentOrder payment) => new(
        payment.PaymentId, MerchantPaymentStatus.Of(payment.Status), payment.CreatedAt, payment.CustomerId,
        payment.Quote.Price, payment.Quote.PayAmount, payment.Quote.Settlement.Amount, null, null);

    private static CardInput Card(TimeProvider time) => new("4111 1111 1111 1111", 12, time.GetUtcNow().Year + 2, "737", "Asha Verma");

    /// <summary>A merchant with a wallet, for payments settled in the stablecoin, and a bank account, for those settled in rupees.</summary>
    private static async Task<string> PaidInRupeesTooAsync(ServiceProvider services)
    {
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        await services.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(
            merchant, merchant, SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.TestIfsc, null, None);
        return merchant;
    }

    private static async Task<PaymentOrder> OrderAsync(
        ServiceProvider services, string merchant, decimal amount = 5_000m, string customer = SandboxCustomerDirectory.Verified)
    {
        var onRamp = services.GetRequiredService<OnRampService>();
        var quote = await onRamp.CreateQuoteAsync(merchant, new CreateQuoteCommand("INR", amount, "USDC@ethereum"), None);
        return await onRamp.CreateOrderAsync(merchant, new CreateOrderCommand(quote.QuoteId, customer), None);
    }

    private static Task<CryptoPaymentOrder> CryptoPaymentAsync(
        ServiceProvider services, string merchant, string? settleIn, string customer = SandboxCustomerDirectory.Verified) =>
        services.GetRequiredService<CryptoPaymentService>().CreateAsync(
            merchant, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", customer, settleIn), None);

    /// <summary>An order paid by card, with its crypto confirmed: its merchant has been paid for it, so it can be refunded or disputed.</summary>
    private static async Task<PaymentOrder> CompletedOrderAsync(ServiceProvider services, string merchant)
    {
        var order = await OrderAsync(services, merchant, 10_000m);
        Assert.True((await services.GetRequiredService<PaymentProcessor>().StartAsync(order.OrderId, Card(services.GetRequiredService<TimeProvider>()), None)).IsPaid);
        var sent = (await services.GetRequiredService<IOrderStore>().FindAsync(order.OrderId, None))!;
        var completed = await services.GetRequiredService<OnRampService>().RecordConfirmationsAsync(
            merchant, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        Assert.Equal(OrderStatus.Completed, completed.Status);
        return completed;
    }

    private static Task<MerchantRefund> RefundAsync(ServiceProvider services, PaymentOrder order, decimal amount) =>
        services.GetRequiredService<MerchantRefundService>().RefundAsync(
            order.ClientId, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    /// <summary>A refund the network has not confirmed yet.</summary>
    private static async Task<MerchantRefund> PendingRefundAsync(ServiceProvider services, PaymentOrder order, decimal amount)
    {
        var attempt = (await services.GetRequiredService<IPaymentAttemptStore>().FindCapturedForOrderAsync(order.OrderId, None))!;
        var refundId = Guid.NewGuid();
        var refund = MerchantRefund.Request(
            refundId, order.OrderId, attempt.AttemptId, order.ClientId, new Money(amount, attempt.Amount.Asset), "Returned.",
            PaymentIdentifiers.MerchantRefund(refundId), services.GetRequiredService<TimeProvider>().GetUtcNow());
        await services.GetRequiredService<IMerchantRefundStore>().AddAsync(refund, None);
        return refund;
    }

    private static void AnyCustomer(IServiceCollection services) => services.AddSingleton<ICustomerDirectory, EveryCustomerIsVerified>();

    /// <summary>A merchant names its customers as it likes; this directory knows them all.</summary>
    private sealed class EveryCustomerIsVerified : ICustomerDirectory
    {
        public Task<CustomerProfile?> FindAsync(string clientId, string customerId, CancellationToken cancellationToken) =>
            Task.FromResult<CustomerProfile?>(new CustomerProfile(clientId, customerId, KycLevel.Full, "IN", SanctionsMatch: false));
    }
}
