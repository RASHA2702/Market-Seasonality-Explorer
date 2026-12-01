using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>The simulated custody partner's daily report: what it received, paid out and sent back, for both ways of paying.</summary>
public sealed class SandboxCustodyReportTests
{
    private static readonly DateOnly Day = DateOnly.FromDateTime(Fixtures.Start.UtcDateTime);
    private static readonly DateTimeOffset WindowStart = Fixtures.Start.AddHours(-1);
    private static readonly DateTimeOffset WindowEnd = Fixtures.Start.AddHours(23);
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly SandboxChain _chain;
    private readonly SandboxCryptoPaymentProvider _payments;
    private readonly SandboxCustodyProvider _orders;
    private readonly SandboxCustodyReport _report;

    public SandboxCustodyReportTests()
    {
        _chain = new SandboxChain(_time);
        _payments = new SandboxCryptoPaymentProvider(Fixtures.Catalog, _chain);
        _orders = new SandboxCustodyProvider(Fixtures.Catalog, _time);
        _report = new SandboxCustodyReport(_orders, _payments);
    }

    [Fact]
    public void ItIsTheCustodyPartnersReport()
    {
        Assert.Equal(SandboxCustodyProvider.ProviderName, _report.Provider);
    }

    [Fact]
    public async Task WhenNothingHappened_TheReportIsEmpty()
    {
        var report = await ReportAsync();

        Assert.Equal((SandboxCustodyProvider.ProviderName, Day), (report.Provider, report.Day));
        Assert.Empty(report.Lines);
    }

    [Fact]
    public async Task ADepositToAnAddressItHandedOut_IsReportedWithThePaymentItBelongsTo()
    {
        var payment = CryptoFixtures.Payment();
        var address = await _payments.AllocateDepositAddressAsync(payment, None);

        var sent = _chain.Send(CryptoFixtures.Payer, address, payment.Quote.PayAmount);

        var line = Assert.Single((await ReportAsync()).Lines);
        Assert.Equal(
            (EntryKinds.CryptoReceived, sent.Hash, (Guid?)payment.PaymentId, payment.Quote.PayAmount, sent.SeenAt),
            (line.Kind, line.Reference, line.OrderId, line.Amount, line.OccurredAt));
    }

    [Fact]
    public async Task EveryTransferToThatAddress_IsReported_NotOnlyTheOneThatDecidedThePayment()
    {
        var payment = CryptoFixtures.Payment();
        var address = await _payments.AllocateDepositAddressAsync(payment, None);
        var first = _chain.Send(CryptoFixtures.Payer, address, payment.Quote.PayAmount);
        _time.Advance(TimeSpan.FromMinutes(1));
        var second = _chain.Send(CryptoFixtures.Payer, address, new Money(5m, Fixtures.Usdc));
        _time.Advance(TimeSpan.FromMinutes(1));
        var otherCoin = _chain.Send(CryptoFixtures.Payer, address, new Money(7m, CryptoFixtures.Usdt));

        var lines = (await ReportAsync()).Lines;

        Assert.Equal([first.Hash, second.Hash, otherCoin.Hash], lines.Select(line => line.Reference));
        Assert.All(lines, line => Assert.Equal((EntryKinds.CryptoReceived, (Guid?)payment.PaymentId), (line.Kind, line.OrderId)));
        Assert.Equal(["7.000000 USDT@ethereum", "5.000000 USDC@ethereum", "118.000000 USDC@ethereum"], lines.Select(line => line.Amount.ToString()).Reverse());
    }

    [Fact]
    public async Task TransfersToAnyOtherAddress_AreNotReported()
    {
        var payment = CryptoFixtures.Payment();
        await _payments.AllocateDepositAddressAsync(payment, None);

        _chain.Send(CryptoFixtures.Payer, "0x4444444444444444444444444444444444444444", payment.Quote.PayAmount);   // nobody's deposit address
        _chain.Send(CryptoFixtures.Payer, Fixtures.Address, payment.Quote.PayAmount);                                // a merchant's wallet

        Assert.Empty((await ReportAsync()).Lines);
    }

    [Fact]
    public async Task APaymentsAddress_IsRememberedOnceHoweverOftenItIsAskedFor()
    {
        var payment = CryptoFixtures.Payment();
        var address = await _payments.AllocateDepositAddressAsync(payment, None);
        Assert.Equal(address, await _payments.AllocateDepositAddressAsync(payment, None));

        _chain.Send(CryptoFixtures.Payer, address, payment.Quote.PayAmount);

        Assert.Single((await ReportAsync()).Lines);
    }

    [Fact]
    public async Task ThePayoutAndTheRefund_AreReported_WithTheirOwnKinds_AndTheTimeTheyWereSent()
    {
        var paid = CryptoFixtures.ReadyToSettle();
        var wrong = CryptoFixtures.RefundPending();
        _time.Advance(TimeSpan.FromMinutes(5));
        var payout = await _payments.SettleAsync(paid, None);
        var refund = await _payments.RefundAsync(wrong, new Money(1.5m, Fixtures.Usdc), None);

        var lines = (await ReportAsync()).Lines;

        Assert.Equal(
            [(EntryKinds.CryptoSent, payout.TransactionHash, (Guid?)paid.PaymentId, payout.Amount, payout.BroadcastAt),
             (EntryKinds.CryptoRefunded, refund.TransactionHash, (Guid?)wrong.PaymentId, refund.Amount, refund.RefundedAt)],
            lines.Select(line => (line.Kind, line.Reference, line.OrderId, line.Amount, line.OccurredAt)).OrderBy(line => line.Kind, StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public async Task AnOrdersCryptoSend_IsReportedToo_SoBothWaysOfPayingAreReconciledTogether()
    {
        var order = Fixtures.Order();

        var sent = await _orders.SendAsync(order, None);

        var line = Assert.Single((await ReportAsync()).Lines);
        Assert.Equal(
            (EntryKinds.CryptoSent, sent.TransactionHash, (Guid?)order.OrderId, order.Quote.DestinationAmount, sent.BroadcastAt),
            (line.Kind, line.Reference, line.OrderId, line.Amount, line.OccurredAt));
    }

    [Fact]
    public async Task OnlyTheDaysMovements_AreReported()
    {
        var payment = CryptoFixtures.Payment();
        var address = await _payments.AllocateDepositAddressAsync(payment, None);
        _time.Advance(TimeSpan.FromHours(-2));
        var before = _chain.Send(CryptoFixtures.Payer, address, new Money(1m, Fixtures.Usdc));
        _time.Advance(TimeSpan.FromHours(1));                                         // exactly the start of the window: still the day's
        var atTheStart = _chain.Send(CryptoFixtures.Payer, address, new Money(2m, Fixtures.Usdc));
        _time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));                 // the window is 24 hours long
        var lastMoment = _chain.Send(CryptoFixtures.Payer, address, new Money(3m, Fixtures.Usdc));
        _time.Advance(TimeSpan.FromSeconds(1));                                       // exactly the end of the window: the next day's
        var atTheEnd = _chain.Send(CryptoFixtures.Payer, address, new Money(4m, Fixtures.Usdc));

        var lines = (await ReportAsync()).Lines;

        Assert.Equal([atTheStart.Hash, lastMoment.Hash], lines.Select(line => line.Reference));
        Assert.DoesNotContain(lines, line => line.Reference == before.Hash || line.Reference == atTheEnd.Hash);
    }

    [Fact]
    public async Task Lines_AreOldestFirst_AndInOrderOfReferenceWhenAtTheSameMoment()
    {
        var payment = CryptoFixtures.Payment();
        var address = await _payments.AllocateDepositAddressAsync(payment, None);
        var together = new[] { 1m, 2m, 3m, 4m }.Select(amount => _chain.Send(CryptoFixtures.Payer, address, new Money(amount, Fixtures.Usdc))).ToList();
        _time.Advance(TimeSpan.FromMinutes(1));
        var later = _chain.Send(CryptoFixtures.Payer, address, new Money(5m, Fixtures.Usdc));

        var lines = (await ReportAsync()).Lines;

        Assert.Equal([.. together.Select(transfer => transfer.Hash).Order(StringComparer.Ordinal), later.Hash], lines.Select(line => line.Reference));
    }

    private Task<SettlementReport> ReportAsync() => _report.GetReportAsync(Day, WindowStart, WindowEnd, None);
}
