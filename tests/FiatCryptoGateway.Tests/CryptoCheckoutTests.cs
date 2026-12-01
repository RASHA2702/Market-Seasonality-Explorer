using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

public sealed class CryptoCheckoutLinkTests
{
    private const string Secret = "test-only-checkout-link-secret-0123456789";

    [Fact]
    public void Link_PointsAtThePaymentPage_AndLeadsBackToItsPayment()
    {
        var links = Links();
        var paymentId = Guid.NewGuid();

        var url = links.CryptoUrl(paymentId);

        Assert.Equal("https", url.Scheme);
        Assert.StartsWith("https://pay.example.com/gateway/pay/", url.ToString(), StringComparison.Ordinal);   // keeps a path prefix
        Assert.True(links.TryReadCrypto(url.Segments[^1], out var read));
        Assert.Equal(paymentId, read);
    }

    [Fact]
    public void ALinkForOneKindOfPayment_NeverOpensTheOther()
    {
        var links = Links();
        var id = Guid.NewGuid();

        Assert.False(links.TryRead(links.CryptoToken(id), out _));        // a payment link is not an order link
        Assert.False(links.TryReadCrypto(links.Token(id), out _));        // and an order link is not a payment link
        Assert.True(links.TryRead(links.Token(id), out var order));
        Assert.True(links.TryReadCrypto(links.CryptoToken(id), out var payment));
        Assert.Equal((id, id), (order, payment));
    }

    [Fact]
    public void AlteredOrForeignLinks_AreRefused()
    {
        var links = Links();
        var token = links.CryptoToken(Guid.NewGuid());
        var otherPayment = Guid.NewGuid().ToString("N") + token[32..];         // another payment with this link's signature
        var flipped = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');            // signature changed
        var foreign = Links("another-secret-with-at-least-32-characters").CryptoToken(Guid.NewGuid());

        Assert.False(links.TryReadCrypto(otherPayment, out _));
        Assert.False(links.TryReadCrypto(flipped, out _));
        Assert.False(links.TryReadCrypto(foreign, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-link")]
    [InlineData("0123456789abcdef0123456789abcdef")]   // no signature
    [InlineData("0123456789abcdef0123456789abcdef.")]
    [InlineData("0123456789abcdef0123456789abcdeZ.AAAA")]
    [InlineData("0123456789abcdef0123456789abcdef.!!!!")]
    public void MalformedLinks_AreRefused(string? token)
    {
        Assert.False(Links().TryReadCrypto(token, out _));
    }

    private static CheckoutLinks Links(string secret = Secret) =>
        new(Options.Create(new CheckoutOptions { BaseUrl = new Uri("https://pay.example.com/gateway"), LinkSecret = secret }), NullLogger<CheckoutLinks>.Instance);
}

public sealed class CryptoCheckoutServiceTests
{
    [Fact]
    public async Task FindsThePaymentBehindALink_AndNothingElse()
    {
        var links = new CheckoutLinks(Options.Create(new CheckoutOptions { LinkSecret = "test-only-checkout-link-secret-0123456789" }), NullLogger<CheckoutLinks>.Instance);
        var store = new InMemoryCryptoPaymentStore(new InMemoryLedgerStore(), new InMemoryOutbox());
        var payment = CryptoFixtures.Payment();
        await store.AddAsync(payment, CancellationToken.None);
        var service = new CryptoCheckoutService(links, store);

        Assert.Same(payment, await service.FindPaymentAsync(links.CryptoToken(payment.PaymentId), CancellationToken.None));
        Assert.Null(await service.FindPaymentAsync(links.CryptoToken(Guid.NewGuid()), CancellationToken.None));   // a genuine link to nothing
        Assert.Null(await service.FindPaymentAsync(links.Token(payment.PaymentId), CancellationToken.None));      // an order link
        Assert.Null(await service.FindPaymentAsync("not-a-link", CancellationToken.None));
        Assert.Null(await service.FindPaymentAsync(null, CancellationToken.None));
    }
}

public sealed class CryptoCustomerViewTests
{
    private static readonly DateTimeOffset Later = Fixtures.Start.AddMinutes(20);

    public static TheoryData<CryptoPaymentStatus> AllStatuses => new(Enum.GetValues<CryptoPaymentStatus>());

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public void EveryPaymentStatus_HasACustomerView(CryptoPaymentStatus status)
    {
        Assert.True(Enum.IsDefined(CryptoCustomerView.Status(status)));
    }

    [Theory]
    [InlineData(CryptoPaymentStatus.AwaitingDeposit, CryptoCustomerStatus.AwaitingPayment)]
    [InlineData(CryptoPaymentStatus.Confirming, CryptoCustomerStatus.Confirming)]
    [InlineData(CryptoPaymentStatus.Expired, CryptoCustomerStatus.Expired)]
    [InlineData(CryptoPaymentStatus.RefundPending, CryptoCustomerStatus.RefundStarted)]
    [InlineData(CryptoPaymentStatus.Refunded, CryptoCustomerStatus.Refunded)]
    [InlineData(CryptoPaymentStatus.Received, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.ComplianceReview, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.ComplianceRejected, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.Frozen, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.ReadyToSettle, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.SettlementSent, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.Completed, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.Failed, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.Sold, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.PayoutInitiated, CryptoCustomerStatus.PaymentReceived)]
    [InlineData(CryptoPaymentStatus.PayoutFailed, CryptoCustomerStatus.PaymentReceived)]
    public void ReviewSettlementAndFailure_LookLikeAnyReceivedPayment(CryptoPaymentStatus status, CryptoCustomerStatus shown)
    {
        Assert.Equal(shown, CryptoCustomerView.Status(status));
    }

    [Fact]
    public void AnUnpaidPaymentPastItsDeadline_IsShownAsExpiredStraightAway()
    {
        var payment = CryptoFixtures.Payment();

        Assert.Equal(CryptoCustomerStatus.AwaitingPayment, CryptoCustomerView.Status(payment, payment.PayBy));
        Assert.Equal(CryptoCustomerStatus.Expired, CryptoCustomerView.Status(payment, payment.PayBy.AddSeconds(1)));
    }

    [Fact]
    public void ATransferSeenInTime_IsStillBeingConfirmed_AfterTheDeadline()
    {
        var payment = CryptoFixtures.WithDeposit();

        Assert.Equal(CryptoCustomerStatus.Confirming, CryptoCustomerView.Status(payment, payment.PayBy.AddMinutes(5)));
    }

    [Fact]
    public void ARefundForAWrongAmount_SaysSo()
    {
        Assert.Equal(CryptoRefundReason.WrongAmount, CryptoCustomerView.RefundReason(CryptoFixtures.RefundPending()));
    }

    [Fact]
    public void ARefundForALateTransfer_SaysSo()
    {
        var late = CryptoFixtures.Payment();
        late.RecordDeposit(CryptoFixtures.Deposit(late, seenAt: late.PayBy.AddMinutes(1)), Later);
        late.RecordConfirmations(CryptoFixtures.DepositHash, CryptoFixtures.RequiredConfirmations, CryptoFixtures.RequiredConfirmations, Later);

        Assert.Equal(CryptoPaymentStatus.RefundPending, late.Status);
        Assert.Equal(CryptoRefundReason.TooLate, CryptoCustomerView.RefundReason(late));
    }

    [Fact]
    public void ARefundAfterAHold_GivesNoReason()
    {
        var payment = CryptoFixtures.Frozen();
        payment.Review(ReviewActionKind.ReleaseForRefund, "officer", "Release instructed in writing.", null, Later);

        Assert.Equal(CryptoPaymentStatus.RefundPending, payment.Status);
        Assert.Equal(CryptoRefundReason.None, CryptoCustomerView.RefundReason(payment));
    }

    [Fact]
    public void WithoutARefund_ThereIsNoReason()
    {
        Assert.Equal(CryptoRefundReason.None, CryptoCustomerView.RefundReason(CryptoFixtures.Payment()));
        Assert.Equal(CryptoRefundReason.None, CryptoCustomerView.RefundReason(CryptoFixtures.SettlementSent()));
    }

    [Fact]
    public void ThePaymentIsRequired()
    {
        Assert.Throws<ArgumentNullException>(() => CryptoCustomerView.Status(null!, Later));
        Assert.Throws<ArgumentNullException>(() => CryptoCustomerView.RefundReason(null!));
    }
}
