using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>Building blocks for the crypto payment (pay-in) tests: a rupee price paid in USDC on Ethereum.</summary>
internal static class CryptoFixtures
{
    public const string Payer = "0x2222222222222222222222222222222222222222";
    public const string DepositAddress = "0x3333333333333333333333333333333333333333";
    public const string DepositHash = "0xdeposit0001";
    public const string SettlementHash = "0xsettle0001";
    public const int RequiredConfirmations = 12;

    /// <summary>Deliberately not the policy's own payment window, so a quote that used the wrong one would show.</summary>
    public static readonly TimeSpan PaymentWindow = TimeSpan.FromMinutes(20);

    /// <summary>1.5% fee and 18% GST on it; limits 10 to 10,000 USD.</summary>
    public static PricingPolicy Policy => Fixtures.Policy with { GstBasisPoints = 1_800 };

    public static Asset Usdt => Fixtures.Catalog.Get(SandboxAssets.UsdtEthereum);

    /// <summary>USDC to USD at 1: the route limits are measured on.</summary>
    public static IReadOnlyList<PriceObservation> UsdcToUsd(DateTimeOffset at) =>
        [new(Fixtures.Usdc.Id, Fixtures.Usd.Id, 1m, at, at, "test")];

    public static CryptoPaymentQuoteInputs Inputs(decimal inr = 10_000m, decimal networkFee = 1.5m) =>
        new(
            Fixtures.ClientId,
            new Money(inr, Fixtures.Inr),
            Fixtures.Usdc,
            Fixtures.InrToUsdc(Fixtures.Start),
            UsdcToUsd(Fixtures.Start),
            new Money(networkFee, Fixtures.Usdc),
            Policy,
            PaymentWindow,
            Fixtures.Start);

    public static CryptoPaymentQuote Quote(decimal inr = 10_000m) => CryptoPaymentQuoteCalculator.Calculate(Inputs(inr));

    public static CryptoPaymentOrder Payment(CryptoPaymentQuote? quote = null) =>
        CryptoPaymentOrder.Create(Guid.NewGuid(), Fixtures.ClientId, "cust_verified", quote ?? Quote(), Fixtures.Address, Fixtures.Start);

    public static StablecoinTerms Terms(CryptoPaymentOrder payment) => (StablecoinTerms)payment.Quote.Settlement;

    public static CryptoDeposit Deposit(CryptoPaymentOrder payment, Money? amount = null, DateTimeOffset? seenAt = null, string? from = null) =>
        new(DepositHash, from ?? Payer, amount ?? payment.Quote.PayAmount, seenAt ?? Fixtures.Start.AddMinutes(1), 0, null);

    public static ComplianceDecision Decision(CryptoPaymentOrder payment, ComplianceOutcome outcome = ComplianceOutcome.Approved) =>
        new(payment.PaymentId, outcome, [], "test", Fixtures.Start.AddMinutes(3));

    public static CryptoTransfer Settlement(CryptoPaymentOrder payment, string? address = null, Money? amount = null, Money? networkFee = null) =>
        new(
            "test-custody",
            SettlementHash,
            payment.PaymentId,
            amount ?? Terms(payment).Amount,
            address ?? Fixtures.Address,
            networkFee ?? new Money(0.0004m, Fixtures.Ether),
            Fixtures.Start.AddMinutes(4));

    /// <summary>A refund of the deposit, less the fee the gateway keeps for the network (1.5 USDC unless told otherwise).</summary>
    public static CryptoRefund Refund(CryptoPaymentOrder payment, decimal feeKept = 1.5m, string? toAddress = null)
    {
        var deposit = payment.Deposit ?? throw new InvalidOperationException("The payment has no deposit.");
        var fee = new Money(feeKept, deposit.Amount.Asset);
        return new CryptoRefund(
            "test-custody",
            "0xrefund0001",
            payment.PaymentId,
            deposit.Amount.Subtract(fee),
            fee,
            toAddress ?? deposit.FromAddress,
            new Money(0.0004m, Fixtures.Ether),
            Fixtures.Start.AddMinutes(10));
    }

    // ---- a merchant paid in rupees ----

    public static readonly Guid Destination = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    /// <summary>
    /// 0.5% spread, then the networks in order of preference. Charges (and so what a merchant is left with) differ by network:
    /// UPI is free up to 1,00,000; IMPS costs 5 up to 5,00,000; RTGS costs 25 from 2,00,000; NEFT costs 2 at any amount.
    /// </summary>
    public static RupeeSettlementPolicy RupeePolicy => new(
        "INR",
        50,
        [
            new PayoutRailRule(PayoutRail.Upi, 1m, 100_000m, 0m),
            new PayoutRailRule(PayoutRail.Imps, 1m, 500_000m, 5m),
            new PayoutRailRule(PayoutRail.Rtgs, 200_000m, 100_000_000m, 25m),
            new PayoutRailRule(PayoutRail.Neft, 1m, 100_000_000m, 2m),
        ]);

    public static CryptoPaymentQuote RupeeQuote(decimal inr = 10_000m) =>
        CryptoPaymentQuoteCalculator.Calculate(Inputs(inr) with { RupeeSettlement = RupeePolicy });

    public static CryptoPaymentOrder RupeePayment(CryptoPaymentQuote? quote = null) =>
        CryptoPaymentOrder.Create(
            Guid.NewGuid(), Fixtures.ClientId, "cust_verified", quote ?? RupeeQuote(), string.Empty, Fixtures.Start, Destination);

    public static RupeeTerms RupeeTermsOf(CryptoPaymentOrder payment) => (RupeeTerms)payment.Quote.Settlement;

    /// <summary>A rupee payment whose exact deposit is confirmed and approved: ready to be sold.</summary>
    public static CryptoPaymentOrder RupeeReadyToSell(CryptoPaymentQuote? quote = null)
    {
        var payment = RupeePayment(quote);
        payment.AttachDepositAddress("test-custody", DepositAddress);
        payment.RecordDeposit(Deposit(payment), Fixtures.Start.AddMinutes(1));
        payment.RecordConfirmations(DepositHash, RequiredConfirmations, RequiredConfirmations, Fixtures.Start.AddMinutes(2));
        payment.ApplyCompliance(Decision(payment), Fixtures.Start.AddMinutes(3));
        return payment;
    }

    /// <summary>The exchange pays <paramref name="rate"/> rupees for each unit sold (the market is 84.7457...).</summary>
    public static CryptoSale Sale(CryptoPaymentOrder payment, decimal rate = 84.70m, string provider = "test-exchange") =>
        new(
            provider,
            "sale_0001",
            payment.PaymentId,
            payment.Quote.PayAmount,
            Money.RoundDown(payment.Quote.PayAmount.Amount * rate, Fixtures.Inr),
            rate,
            Fixtures.Start.AddMinutes(4));

    public static RupeePayout Payout(CryptoPaymentOrder payment, string reference = "UTR0001", decimal networkFee = 0m) =>
        new(
            "test-bank",
            reference,
            payment.PaymentId,
            RupeeTermsOf(payment).Rail,
            RupeeTermsOf(payment).Amount,
            new Money(networkFee, Fixtures.Inr),
            "Test Bank account ending 0001",
            Fixtures.Start.AddMinutes(5),
            null);

    public static CryptoPaymentOrder Sold()
    {
        var payment = RupeeReadyToSell();
        payment.RecordSale(Sale(payment), Fixtures.Start.AddMinutes(4));
        return payment;
    }

    public static CryptoPaymentOrder PayoutInitiated()
    {
        var payment = Sold();
        payment.RecordPayoutInitiated(Payout(payment), Fixtures.Start.AddMinutes(5));
        return payment;
    }

    /// <summary>A payment whose exact deposit is seen, with a deposit address attached.</summary>
    public static CryptoPaymentOrder WithDeposit(CryptoPaymentQuote? quote = null)
    {
        var payment = Payment(quote);
        payment.AttachDepositAddress("test-custody", DepositAddress);
        payment.RecordDeposit(Deposit(payment), Fixtures.Start.AddMinutes(1));
        return payment;
    }

    /// <summary>A payment whose exact deposit is confirmed deeply enough: status Received.</summary>
    public static CryptoPaymentOrder Received()
    {
        var payment = WithDeposit();
        payment.RecordConfirmations(DepositHash, RequiredConfirmations, RequiredConfirmations, Fixtures.Start.AddMinutes(2));
        return payment;
    }

    public static CryptoPaymentOrder InReview()
    {
        var payment = Received();
        payment.ApplyCompliance(Decision(payment, ComplianceOutcome.ManualReview), Fixtures.Start.AddMinutes(3));
        return payment;
    }

    public static CryptoPaymentOrder Rejected()
    {
        var payment = Received();
        payment.ApplyCompliance(Decision(payment, ComplianceOutcome.Rejected), Fixtures.Start.AddMinutes(3));
        return payment;
    }

    public static CryptoPaymentOrder Frozen()
    {
        var payment = Rejected();
        payment.Review(ReviewActionKind.FreezeAndReport, "reviewer-1", "Matches a known scam address.", "STR-2026-001", Fixtures.Start.AddMinutes(5));
        return payment;
    }

    public static CryptoPaymentOrder ReadyToSettle()
    {
        var payment = Received();
        payment.ApplyCompliance(Decision(payment), Fixtures.Start.AddMinutes(3));
        return payment;
    }

    /// <summary>A payment ready to settle whose merchant fell due to be paid the moment it was approved, as on the standard schedule.</summary>
    public static CryptoPaymentOrder ScheduledToSettle()
    {
        var payment = ReadyToSettle();
        payment.ScheduleSettlement(Fixtures.Start.AddMinutes(3), Fixtures.Start.AddMinutes(3));
        return payment;
    }

    public static CryptoPaymentOrder SettlementSent()
    {
        var payment = ScheduledToSettle();
        payment.RecordSettlementTransfer(Settlement(payment), Fixtures.Start.AddMinutes(4));
        return payment;
    }

    /// <summary>A payment whose confirmed deposit was one millionth short, so it is waiting to be refunded.</summary>
    public static CryptoPaymentOrder RefundPending()
    {
        var payment = Payment();
        payment.AttachDepositAddress("test-custody", DepositAddress);
        var shortBy = new Money(0.000001m, Fixtures.Usdc);
        payment.RecordDeposit(Deposit(payment, payment.Quote.PayAmount.Subtract(shortBy)), Fixtures.Start.AddMinutes(1));
        payment.RecordConfirmations(DepositHash, RequiredConfirmations, RequiredConfirmations, Fixtures.Start.AddMinutes(2));
        return payment;
    }
}
