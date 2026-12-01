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

    public static CryptoPaymentOrder SettlementSent()
    {
        var payment = ReadyToSettle();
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
