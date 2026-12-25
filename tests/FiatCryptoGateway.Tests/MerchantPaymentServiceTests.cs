using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What a merchant reads about its payments on its own page: its orders and its payments in crypto in one list, one of them in full, and
/// its refunds, through the real services in memory.
/// </summary>
public sealed class MerchantPaymentServiceTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Other = "client-b";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ProcessorHarness _h = new(
        new Dictionary<string, string?>
        {
            // These tests pay many orders with one test card; the limits on that have their own tests.
            ["Gateway:Risk:MaxTriesPerInstrument"] = "10000",
            ["Gateway:Risk:MaxTriesPerMerchant"] = "100000",
            ["Gateway:Risk:MerchantDailyLimit"] = "1000000000",
            ["Gateway:Risk:VerifiedMerchantDailyLimit"] = "1000000000",
        },
        configure: (services, configuration) => services.AddCryptoPayments(configuration));

    private MerchantPaymentService Payments => _h.Services.GetRequiredService<MerchantPaymentService>();

    public void Dispose() => _h.Dispose();

    // ---- the list ----

    [Fact]
    public async Task OrdersAndPaymentsInCrypto_AreOneList_NewestFirst_EachWithWhatItIsWorth()
    {
        var paid = await _h.CompletedOrderAsync();
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var inCrypto = await CryptoPaymentAsync();
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var waiting = await _h.CreateOrderAsync(2_500m);

        var page = await Payments.ListAsync(Client, null, null, null, None);

        Assert.False(page.HasMore);
        Assert.Equal(
            [
                new MerchantPaymentSummary(
                    waiting.OrderId, MerchantPaymentStatus.Of(OrderStatus.AwaitingFiatPayment), waiting.CreatedAt, SandboxCustomerDirectory.Verified,
                    Inr(2_500m), Inr(2_500m), waiting.Quote.DestinationAmount, null, null),
                new MerchantPaymentSummary(
                    inCrypto.PaymentId, MerchantPaymentStatus.Of(CryptoPaymentStatus.AwaitingDeposit), inCrypto.CreatedAt, SandboxCustomerDirectory.Verified,
                    Inr(10_000m), inCrypto.Quote.PayAmount, inCrypto.Quote.Settlement.Amount, null, null),
                new MerchantPaymentSummary(
                    paid.OrderId, MerchantPaymentStatus.Of(OrderStatus.Completed), paid.CreatedAt, SandboxCustomerDirectory.Verified,
                    Inr(10_000m), Inr(10_000m), paid.Quote.DestinationAmount, null, null),
            ],
            page.Payments);
        Assert.NotEqual(inCrypto.Quote.PayAmount, inCrypto.Quote.Settlement.Amount); // what the customer pays is not what the merchant gets
        Assert.Equal("USDC@ethereum", page.Payments[1].MerchantGets.Asset.Id.ToString());
    }

    [Fact]
    public async Task ARow_SaysWhatWasRefunded_WaitingRefundsToo_AndWhereItsDisputeStands()
    {
        var refunded = await _h.CompletedOrderAsync();
        var disputed = await _h.CompletedOrderAsync();
        await Refund(refunded, 2_500m);
        _h.CardRail.FailRefunds = 1;
        await Refund(refunded, 1_000.50m);                       // recorded, and not yet with the customer
        var dispute = await _h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, null, CardDisputeReason.Fraud, None);

        var open = await RowsAsync();
        await _h.Disputes.AcceptAsync(Client, dispute.DisputeId, None);
        var lost = await RowsAsync();

        Assert.Equal((Inr(3_500.50m), null), (open[refunded.OrderId].Refunded, open[refunded.OrderId].Dispute));
        Assert.Equal((null, CardDisputeStatus.Open), (open[disputed.OrderId].Refunded, open[disputed.OrderId].Dispute));
        Assert.Equal((null, CardDisputeStatus.Lost), (lost[disputed.OrderId].Refunded, lost[disputed.OrderId].Dispute));
        Assert.Equal(open[refunded.OrderId], lost[refunded.OrderId]);
    }

    [Fact]
    public async Task ThePages_FollowEachOther_WithNoneTwiceAndNoneLeftOut_WhateverIsAddedMeanwhile()
    {
        var made = new List<Guid>();
        for (var count = 0; count < 7; count++)
        {
            made.Add(count % 3 == 0 ? (await CryptoPaymentAsync()).PaymentId : (await _h.CreateOrderAsync()).OrderId);
            if (count != 1 && count != 3)
            {
                _h.Time.Advance(TimeSpan.FromMicroseconds(1));  // some are made at the same moment, and the first page ends between two such
            }
        }

        var first = await Payments.ListAsync(Client, null, null, 3, None);
        await _h.CreateOrderAsync();                           // made after the first page was shown: it is on none of the next ones
        var second = await Payments.ListAsync(Client, null, first.Payments[^1].PaymentId, 3, None);
        var third = await Payments.ListAsync(Client, null, second.Payments[^1].PaymentId, 3, None);
        var exact = await Payments.ListAsync(Client, null, second.Payments[^1].PaymentId, 1, None);

        Assert.Equal((3, true), (first.Payments.Count, first.HasMore));
        Assert.Equal((3, true), (second.Payments.Count, second.HasMore));
        Assert.Equal((1, false), (third.Payments.Count, third.HasMore));
        Assert.Equal((1, false), (exact.Payments.Count, exact.HasMore)); // a full page that nothing follows
        var shown = first.Payments.Concat(second.Payments).Concat(third.Payments).ToList();
        Assert.Equal(made.Order(), shown.Select(payment => payment.PaymentId).Order());
        Assert.Equal(shown.OrderByDescending(payment => payment.CreatedAt).ThenByDescending(payment => payment.PaymentId), shown);

        // The list itself reads no further than it is asked to, however many payments there are.
        Assert.Equal(2, (await _h.Services.GetRequiredService<IMerchantPaymentList>().ListAsync(Client, null, null, 2, None)).Count);

        // The first and the last of the seven are payments in crypto. A page can start after one of those as well.
        Assert.Equal(6, (await Payments.ListAsync(Client, null, made[^1], null, None)).Payments.Count);
        Assert.Empty((await Payments.ListAsync(Client, null, made[0], null, None)).Payments);
    }

    [Theory]
    [InlineData(null, 25)]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(2, 2)]
    [InlineData(100, 100)]
    [InlineData(5_000, 100)]
    public async Task APage_HoldsTwentyFiveUnlessAsked_AndNeverMoreThanAHundred(int? asked, int used)
    {
        var list = new NotedList();
        var service = new MerchantPaymentService(
            list, _h.Orders, _h.Services.GetRequiredService<ICryptoPaymentStore>(), _h.Attempts, _h.RefundStore, _h.DisputeStore, _h.Refunds);

        var page = await service.ListAsync(Client, null, null, asked, None);

        Assert.Equal(used + 1, list.Limit);                    // one more than is shown, to know whether any follow
        Assert.Equal((used, true), (page.Payments.Count, page.HasMore));
    }

    [Fact]
    public async Task ASearch_FindsAPaymentByItsId_AndEveryPaymentOfACustomer()
    {
        var order = await _h.CreateOrderAsync();
        var another = await OrderForAsync(SandboxCustomerDirectory.BasicKyc);
        var inCrypto = await CryptoPaymentAsync();
        var inCryptoToo = await CryptoPaymentAsync(customer: SandboxCustomerDirectory.BasicKyc);

        async Task<Guid[]> Found(string text) => [.. (await Payments.ListAsync(Client, text, null, null, None)).Payments.Select(payment => payment.PaymentId).Order()];

        Assert.Equal([order.OrderId], await Found(order.OrderId.ToString()));
        Assert.Equal([inCrypto.PaymentId], await Found($"  {inCrypto.PaymentId.ToString().ToUpperInvariant()}  ")); // as pasted
        Assert.Equal(new[] { another.OrderId, inCryptoToo.PaymentId }.Order(), await Found(SandboxCustomerDirectory.BasicKyc));
        Assert.Equal(new[] { order.OrderId, inCrypto.PaymentId }.Order(), await Found($" {SandboxCustomerDirectory.Verified} "));
        Assert.Empty(await Found("CUST_VERIFIED"));            // a customer's ID is the merchant's own, letter for letter
        Assert.Empty(await Found("cust_"));                    // and whole
        Assert.Empty(await Found(Guid.NewGuid().ToString()));
        Assert.Equal(4, (await Found("   ")).Length);          // nothing typed is no search
    }

    [Fact]
    public async Task ASearch_IsPagedLikeTheWholeList()
    {
        var mine = new List<Guid>();
        for (var count = 0; count < 3; count++)
        {
            mine.Add((await OrderForAsync(SandboxCustomerDirectory.BasicKyc, 1_000m)).OrderId);
            _h.Time.Advance(TimeSpan.FromSeconds(1));
            await _h.CreateOrderAsync(1_000m);
            _h.Time.Advance(TimeSpan.FromSeconds(1));
        }

        var first = await Payments.ListAsync(Client, SandboxCustomerDirectory.BasicKyc, null, 2, None);
        var second = await Payments.ListAsync(Client, SandboxCustomerDirectory.BasicKyc, first.Payments[^1].PaymentId, 2, None);

        Assert.Equal([mine[2], mine[1]], first.Payments.Select(payment => payment.PaymentId));
        Assert.Equal([mine[0]], second.Payments.Select(payment => payment.PaymentId));
        Assert.Equal((true, false), (first.HasMore, second.HasMore));
    }

    [Fact]
    public async Task TextThatNoIdCouldBe_IsRefused()
    {
        Assert.Empty((await Payments.ListAsync(Client, new string('c', 128), null, null, None)).Payments);

        foreach (var text in new[] { new string('c', 129), "cust\0verified", "cust\nverified" })
        {
            var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => Payments.ListAsync(Client, text, null, null, None));
            Assert.Equal("INVALID_REQUEST", refused.Code);
        }
    }

    [Fact]
    public async Task AMerchant_SeesOnlyItsOwnPayments()
    {
        var mine = await _h.CompletedOrderAsync();
        var theirs = await _h.CompletedOrderAsync(client: Other);
        var theirsInCrypto = await CryptoPaymentAsync(Other);

        Assert.Equal([mine.OrderId], (await RowsAsync()).Keys);
        Assert.Equal(new[] { theirs.OrderId, theirsInCrypto.PaymentId }.Order(), (await RowsAsync(Other)).Keys.Order());
        Assert.Empty((await Payments.ListAsync("client-c", null, null, null, None)).Payments);
        Assert.Empty((await Payments.ListAsync(Client, theirs.OrderId.ToString(), null, null, None)).Payments);
        foreach (var notMine in new[] { theirs.OrderId, theirsInCrypto.PaymentId, Guid.NewGuid() })
        {
            // Neither shown, nor told apart from one that does not exist.
            var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(() => Payments.GetAsync(Client, notMine, None));
            var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => Payments.ListAsync(Client, null, notMine, null, None));
            Assert.Equal(
                ("PAYMENT_NOT_FOUND", "The payment does not exist.", "INVALID_REQUEST", "before is the ID of a payment of yours."),
                (missing.Code, missing.Message, refused.Code, refused.Message));
        }
    }

    // ---- what a merchant is never shown ----

    [Fact]
    public void EveryStatus_IsShownAsTheMerchantsViewOfIt()
    {
        foreach (var status in Enum.GetValues<OrderStatus>())
        {
            var shown = MerchantPaymentStatus.Of(status);
            Assert.Equal((MerchantPaymentKind.Order, MerchantView.Status(status)), (shown.Kind, shown.Name));
        }

        foreach (var status in Enum.GetValues<CryptoPaymentStatus>())
        {
            var shown = MerchantPaymentStatus.Of(status);
            Assert.Equal((MerchantPaymentKind.CryptoPayment, CryptoPaymentMerchantView.Status(status)), (shown.Kind, shown.Name));
        }

        Assert.All(
            [OrderStatus.ComplianceReview, OrderStatus.ComplianceRejected, OrderStatus.Frozen], status => Assert.Equal("OnHold", MerchantPaymentStatus.Of(status).Name));
    }

    [Fact]
    public async Task APaymentHeldForAPerson_IsOnHold_AndNothingInItSaysWhy()
    {
        var held = await _h.CreateOrderAsync(20_000m);
        await _h.StartCardAsync(held, "4111 1111 1111 1111");
        Assert.Equal(OrderStatus.ComplianceReview, held.Status);

        var row = Assert.Single((await RowsAsync()).Values);
        var detail = Assert.IsType<MerchantOrderDetail>(await Payments.GetAsync(Client, held.OrderId, None));

        Assert.Equal("OnHold", row.Status.Name);
        Assert.Equal(("REFUND_NOT_ALLOWED", null), (detail.Refundable.Refusal!.Code, detail.Refundable.Allowance));
        Assert.DoesNotContain("review", detail.Refundable.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hold", detail.Refundable.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- one payment ----

    [Fact]
    public async Task AnOrder_ComesWithHowItWasPaid_ItsRefundsAndDisputes_AndWhatCanStillGoBack()
    {
        var order = await _h.CompletedOrderAsync();
        var refund = await Refund(order, 2_500m);

        var detail = Assert.IsType<MerchantOrderDetail>(await Payments.GetAsync(Client, order.OrderId, None));
        var dispute = await _h.DisputeSimulator.OpenAsync(Client, order.OrderId, null, CardDisputeReason.NotReceived, None);
        var disputed = Assert.IsType<MerchantOrderDetail>(await Payments.GetAsync(Client, order.OrderId, None));

        Assert.Same(order, detail.Order);
        Assert.Equal(new MerchantPaidWith(PaymentMethod.Card, "Visa ····1111"), detail.PaidWith);
        Assert.Equal([refund.RefundId], detail.Refunds.Select(listed => listed.RefundId));
        Assert.Empty(detail.Disputes);
        Assert.Equal((Inr(7_500m), Inr(7_500m), null), (detail.Refundable.Allowance!.Left, detail.Refundable.Allowance.Most, detail.Refundable.Refusal));
        Assert.Equal([dispute.DisputeId], disputed.Disputes.Select(listed => listed.DisputeId));
        Assert.Equal((null, "PAYMENT_DISPUTED"), (disputed.Refundable.Allowance, disputed.Refundable.Refusal!.Code));
    }

    [Fact]
    public async Task HowAnOrderWasPaid_ShowsTheBank_ButNotTheCustomersUpiAddress_AndNothingBeforeItIsPaid()
    {
        var byUpi = await _h.CompletedOrderAsync(method: PaymentMethod.Upi);
        var byBank = await _h.CompletedOrderAsync(method: PaymentMethod.Netbanking);
        var unpaid = await _h.CreateOrderAsync();
        var trying = await _h.CreateOrderAsync();
        await _h.StartUpiAsync(trying);
        var byPartner = await _h.CreateOrderAsync();
        await _h.OnRamp.RecordFiatPaymentAsync(
            new FiatPaymentConfirmation("sandbox-fiat", "sbx_pay_1", byPartner.OrderId, byPartner.Quote.SourceAmount, _h.Time.GetUtcNow()), None);

        async Task<MerchantPaidWith?> PaidWith(PaymentOrder order) => Assert.IsType<MerchantOrderDetail>(await Payments.GetAsync(Client, order.OrderId, None)).PaidWith;

        var address = SandboxTestInstruments.SuccessfulUpiAddress;
        Assert.Equal(new MerchantPaidWith(PaymentMethod.Upi, $"{address[0]}···{address[address.IndexOf('@', StringComparison.Ordinal)..]}"), await PaidWith(byUpi));
        Assert.Equal(new MerchantPaidWith(PaymentMethod.Netbanking, "Sandbox Bank"), await PaidWith(byBank));
        Assert.Null(await PaidWith(unpaid));
        Assert.Null(await PaidWith(trying));
        Assert.Null(await PaidWith(byPartner));
    }

    [Theory]
    [InlineData(PaymentMethod.Upi, "asha.verma@okbank", "a···@okbank")]
    [InlineData(PaymentMethod.Upi, "a@okbank", "a···@okbank")]           // as long as any other: its length says nothing
    [InlineData(PaymentMethod.Upi, "9876543210@upi", "9···@upi")]
    [InlineData(PaymentMethod.Upi, "asha@verma@okbank", "a···@okbank")]  // only what follows the last @ is the bank
    [InlineData(PaymentMethod.Upi, "@okbank", "···")]
    [InlineData(PaymentMethod.Upi, "asha.verma", "···")]                 // not an address: nothing of it is shown
    [InlineData(PaymentMethod.Card, "Visa ····1111", "Visa ····1111")]
    [InlineData(PaymentMethod.Netbanking, "Sandbox Bank", "Sandbox Bank")]
    [InlineData(PaymentMethod.BankTransfer, "Bank transfer", "Bank transfer")]
    public void TheMerchantsLabel_HidesWhoTheCustomerIs(PaymentMethod method, string label, string shown)
    {
        var instrument = new PaymentInstrument(method, label);

        Assert.Equal((label, shown), (instrument.Label, instrument.MerchantLabel));
    }

    [Fact]
    public async Task APaymentInCrypto_IsFoundLikeAnOrder()
    {
        var payment = await CryptoPaymentAsync();

        var detail = Assert.IsType<MerchantCryptoPaymentDetail>(await Payments.GetAsync(Client, payment.PaymentId, None));

        Assert.Same(payment, detail.Payment);
    }

    // ---- refunds of all payments ----

    [Fact]
    public async Task AMerchantsRefunds_AreListedNewestFirst_WhicheverPaymentTheyAreOf_APageAtATime()
    {
        var first = await _h.CompletedOrderAsync();
        var second = await _h.CompletedOrderAsync();
        var theirs = await _h.CompletedOrderAsync(client: Other);
        var made = new List<MerchantRefund>();
        foreach (var order in new[] { first, second, first, second, first })
        {
            made.Add(await Refund(order, 100m));
            _h.Time.Advance(made.Count == 2 ? TimeSpan.Zero : TimeSpan.FromSeconds(1)); // the second and third at the same moment
        }

        var notMine = await _h.Refunds.RefundAsync(Other, theirs.OrderId, new RefundCommand(1m, "INR", "Returned."), None);
        var expected = made.OrderByDescending(refund => refund.CreatedAt).ThenByDescending(refund => refund.RefundId).Select(refund => refund.RefundId).ToList();

        var all = await _h.Refunds.ListForMerchantAsync(Client, null, null, None);
        var page = await _h.Refunds.ListForMerchantAsync(Client, null, 2, None);
        var next = await _h.Refunds.ListForMerchantAsync(Client, page.Refunds[^1].RefundId, 2, None);
        var last = await _h.Refunds.ListForMerchantAsync(Client, next.Refunds[^1].RefundId, 1, None);

        Assert.Equal(expected, all.Refunds.Select(refund => refund.RefundId));
        Assert.False(all.HasMore);
        Assert.Equal(expected, page.Refunds.Concat(next.Refunds).Concat(last.Refunds).Select(refund => refund.RefundId));
        Assert.Equal((true, true, false), (page.HasMore, next.HasMore, last.HasMore));
        Assert.Equal([notMine.RefundId], (await _h.Refunds.ListForMerchantAsync(Other, null, null, None)).Refunds.Select(refund => refund.RefundId));
        foreach (var unknown in new[] { notMine.RefundId, Guid.NewGuid() })
        {
            var refused = await Assert.ThrowsAsync<GatewayRuleException>(() => _h.Refunds.ListForMerchantAsync(Client, unknown, null, None));
            Assert.Equal(("INVALID_REQUEST", "before is the ID of a refund of yours."), (refused.Code, refused.Message));
        }
    }

    [Theory]
    [InlineData(null, 25)]
    [InlineData(0, 1)]
    [InlineData(1_000, 100)]
    public async Task APageOfRefunds_HoldsAsManyAsOneOfPayments(int? asked, int used)
    {
        var order = await _h.CompletedOrderAsync();
        for (var count = 0; count < 101; count++)
        {
            await Refund(order, 1m);
        }

        var page = await _h.Refunds.ListForMerchantAsync(Client, null, asked, None);

        Assert.Equal((used, true), (page.Refunds.Count, page.HasMore));
    }

    // ---- helpers ----

    private static Money Inr(decimal amount) => new(amount, Fixtures.Inr);

    private async Task<Dictionary<Guid, MerchantPaymentSummary>> RowsAsync(string client = Client) =>
        (await Payments.ListAsync(client, null, null, null, None)).Payments.ToDictionary(payment => payment.PaymentId);

    private Task<MerchantRefund> Refund(PaymentOrder order, decimal amount) =>
        _h.Refunds.RefundAsync(Client, order.OrderId, new RefundCommand(amount, "INR", "Item returned by the customer."), None);

    private async Task<PaymentOrder> OrderForAsync(string customer, decimal amount = 5_000m)
    {
        await WalletAsync(Client);
        var quote = await _h.OnRamp.CreateQuoteAsync(Client, new CreateQuoteCommand("INR", amount, "USDC@ethereum"), None);
        return await _h.OnRamp.CreateOrderAsync(Client, new CreateOrderCommand(quote.QuoteId, customer), None);
    }

    private async Task<CryptoPaymentOrder> CryptoPaymentAsync(string client = Client, string customer = SandboxCustomerDirectory.Verified)
    {
        await WalletAsync(client);
        return await _h.Services.GetRequiredService<CryptoPaymentService>().CreateAsync(
            client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", customer), None);
    }

    /// <summary>The wallet a merchant is paid to, as the harness registers it with its first order.</summary>
    private async Task WalletAsync(string client) =>
        await _h.Services.GetRequiredService<SettlementService>().RegisterAsync(client, "ethereum", ProcessorHarness.Address, null, None);

    /// <summary>A list as long as is asked for, which notes how many that was.</summary>
    private sealed class NotedList : IMerchantPaymentList
    {
        public int Limit { get; private set; }

        public Task<IReadOnlyList<MerchantPaymentSummary>> ListAsync(
            string clientId, MerchantPaymentSearch? search, ListPosition? after, int limit, CancellationToken cancellationToken)
        {
            Limit = limit;
            var row = new MerchantPaymentSummary(
                Guid.NewGuid(), MerchantPaymentStatus.Of(OrderStatus.Completed), Fixtures.Start, "customer", Inr(1m), Inr(1m), Inr(1m), null, null);
            return Task.FromResult<IReadOnlyList<MerchantPaymentSummary>>([.. Enumerable.Repeat(row, limit)]);
        }
    }
}
