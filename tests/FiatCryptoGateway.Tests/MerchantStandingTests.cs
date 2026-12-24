using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// What a merchant may do depends on where it stands: only an active one does new business, one still being set up can get ready for
/// it, and a suspended one goes on looking after the payments it has already taken. The merchant here is one the gateway keeps itself.
/// </summary>
public sealed class MerchantStandingTests : IDisposable
{
    private const string Client = ProcessorHarness.Client;
    private const string Officer = "officer";
    private const string Why = "For this scenario.";
    private const string AnotherWallet = "0x4444444444444444444444444444444444444444";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly SettingsMerchants _settings = new();
    private readonly ProcessorHarness _h;

    public MerchantStandingTests() => _h = new ProcessorHarness(
        terms: _settings, configure: (services, configuration) => services.AddCryptoPayments(configuration));

    private MerchantRegistry Registry => _h.Services.GetRequiredService<MerchantRegistry>();

    private BusinessVerification Businesses => _h.Services.GetRequiredService<BusinessVerification>();

    private SettlementService Wallets => _h.Services.GetRequiredService<SettlementService>();

    private PayoutDestinationService Payouts => _h.Services.GetRequiredService<PayoutDestinationService>();

    private CryptoPaymentService CryptoPayments => _h.Services.GetRequiredService<CryptoPaymentService>();

    private SandboxChain Chain => _h.Services.GetRequiredService<SandboxChain>();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AMerchantStillBeingSetUp_CanGetReady_ButTakesNoPayments_UntilStaffActivateIt()
    {
        await Registry.OpenAsync(Client, "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, Officer, Why, None);

        Assert.Equal(SettlementWalletStatus.Approved, (await RegisterWalletAsync()).Status);
        Assert.Equal(PayoutDestinationStatus.Approved, (await RegisterBankAccountAsync()).Status);
        Assert.True((await Registry.CreateKeyAsync(Client, null, None)).Key.IsActive);
        foreach (var business in NewBusiness(Guid.NewGuid()))
        {
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(business);
            Assert.Equal("MERCHANT_NOT_ACTIVE", refusal.Code);
            Assert.Contains("still being set up", refusal.Message, StringComparison.Ordinal);
        }

        await Businesses.SendAsync(Client, SandboxBusinesses.Clean, None);
        await Registry.ActivateAsync(Client, Officer, Why, None);

        Assert.Equal(OrderStatus.AwaitingFiatPayment, (await _h.CreateOrderAsync()).Status);
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, (await NewCryptoPaymentAsync()).Status);
    }

    [Fact]
    public async Task ASuspendedMerchant_GetsNoNewBusiness_UntilItIsResumed()
    {
        await ActiveMerchantAsync();
        await RegisterWalletAsync();
        var quote = await NewQuoteAsync();

        await SuspendAsync();

        foreach (var business in NewBusiness(quote.QuoteId))
        {
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(business);
            Assert.Equal("MERCHANT_NOT_ACTIVE", refusal.Code);
            Assert.Contains("suspended", refusal.Message, StringComparison.Ordinal);
        }

        await Registry.ResumeAsync(Client, Officer, Why, None);

        Assert.Equal(OrderStatus.AwaitingFiatPayment, (await NewOrderAsync(quote.QuoteId)).Status); // the quote was not used up by the refusal
        Assert.Equal(CryptoPaymentStatus.AwaitingDeposit, (await NewCryptoPaymentAsync()).Status);
    }

    [Fact]
    public async Task ASuspendedMerchant_CannotAddAPlaceToBePaid_ButCanWithdrawOne()
    {
        await ActiveMerchantAsync();
        var wallet = await RegisterWalletAsync();
        var account = await RegisterBankAccountAsync();
        var (key, _) = await Registry.CreateKeyAsync(Client, null, None);

        await SuspendAsync();

        Func<Task>[] additions =
        [
            () => RegisterWalletAsync(AnotherWallet),
            () => RegisterBankAccountAsync(SandboxBeneficiaries.BankMatchingOther),
            () => Payouts.RegisterUpiAddressAsync(Client, "Globex Tea", SandboxBeneficiaries.UpiMatching, null, None),
            () => Registry.CreateKeyAsync(Client, "another", None),
        ];
        foreach (var addition in additions)
        {
            Assert.Equal("MERCHANT_SUSPENDED", (await Assert.ThrowsAsync<GatewayRuleException>(addition)).Code);
        }

        Assert.Equal([wallet.WalletId], (await Wallets.ListAsync(Client, None)).Select(kept => kept.WalletId));
        Assert.Equal([account.DestinationId], (await Payouts.ListAsync(Client, None)).Select(kept => kept.DestinationId));

        Assert.Equal(SettlementWalletStatus.Disabled, (await Wallets.DisableByMerchantAsync(Client, wallet.WalletId, None)).Status);
        Assert.Equal(PayoutDestinationStatus.Disabled, (await Payouts.DisableByMerchantAsync(Client, account.DestinationId, None)).Status);
        Assert.False((await Registry.RevokeKeyAsync(Client, key.KeyId, None)).IsActive);
    }

    [Theory]
    [InlineData(PaymentMethod.Card)]
    [InlineData(PaymentMethod.Upi)]
    [InlineData(PaymentMethod.Netbanking)]
    [InlineData(PaymentMethod.BankTransfer)]
    public async Task AnOrderMadeBeforeTheSuspension_CannotBePaid_AndNoNetworkIsAsked(PaymentMethod method)
    {
        await ActiveMerchantAsync();
        var order = await _h.CreateOrderAsync();
        var asked = 0;
        foreach (var rail in new[] { _h.CardRail, _h.UpiRail, _h.NetbankingRail })
        {
            rail.OnStart = () => asked++;
        }

        await SuspendAsync();

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => PayAsync(order, method));
        Assert.Equal("MERCHANT_NOT_ACTIVE", refusal.Code);
        Assert.Empty(await _h.Attempts.ListForOrderAsync(order.OrderId, None)); // so it does not count against the customer's card either
        Assert.Equal(0, asked);

        await Registry.ResumeAsync(Client, Officer, Why, None);

        Assert.NotEqual(PaymentAttemptStatus.Declined, (await PayAsync(order, method)).Status);
        Assert.Single(await _h.Attempts.ListForOrderAsync(order.OrderId, None));
    }

    [Fact]
    public async Task APaymentTheCustomerHadStarted_GoesOn_AndTheMerchantIsPaidForIt()
    {
        await ActiveMerchantAsync();
        var byCard = await _h.CreateOrderAsync();
        var byTransfer = await _h.CreateOrderAsync();
        var card = await _h.StartCardAsync(byCard, "4242 4242 4242 4242"); // the bank asks for a code
        var transfer = await _h.StartTransferAsync(byTransfer);

        await SuspendAsync();

        Assert.True((await _h.EnterCodeAsync(byCard, card)).IsPaid);
        _h.TransferNetwork.Send(await _h.AccountOfAsync(transfer), byTransfer.Quote.SourceAmount, TransferNetwork.Imps, null);
        await _h.Processor.SweepAsync(None);
        foreach (var order in new[] { byCard, byTransfer })
        {
            var sent = (await _h.Orders.FindAsync(order.OrderId, None))!;
            Assert.Equal(OrderStatus.CryptoSent, sent.Status);
            Assert.Equal(ProcessorHarness.Address, sent.DestinationAddress);
            Assert.Equal(
                OrderStatus.Completed,
                (await _h.OnRamp.RecordConfirmationsAsync(Client, order.OrderId, sent.Transfer!.TransactionHash, 100, None)).Status);
        }
    }

    [Fact]
    public async Task CryptoSentForAPaymentMadeBefore_IsTaken_AndTheMerchantIsPaidForIt()
    {
        await ActiveMerchantAsync();
        await RegisterWalletAsync();
        var payment = await NewCryptoPaymentAsync();

        await SuspendAsync();
        Chain.Send("0x5555555555555555555555555555555555555555", payment.DepositAddress!, payment.Quote.PayAmount);
        Chain.Mine(12);
        await CryptoPayments.ProcessPendingAsync(None);
        Chain.Mine(12);
        await CryptoPayments.ProcessPendingAsync(None);

        Assert.Equal(CryptoPaymentStatus.Completed, (await CryptoPayments.GetAsync(Client, payment.PaymentId, None)).Status);
        Assert.Single(Chain.TransfersTo(ProcessorHarness.Address, payment.Quote.PayAmount.Asset));
    }

    [Fact]
    public async Task ASuspendedMerchant_StillRefundsItsCustomers_AndAnswersDisputes()
    {
        await ActiveMerchantAsync();
        var returned = await _h.CompletedOrderAsync();
        var disputed = await _h.CompletedOrderAsync();
        var dispute = await _h.DisputeSimulator.OpenAsync(Client, disputed.OrderId, null, CardDisputeReason.NotReceived, None);

        await SuspendAsync();

        var refund = await _h.Refunds.RefundAsync(Client, returned.OrderId, new RefundCommand(2_500m, "INR", "Item returned by the customer."), None);
        var answered = await _h.Disputes.AnswerAsync(Client, dispute.DisputeId, "Delivered by courier and signed for.", None);

        Assert.Equal(2_500m, refund.Amount.Amount);
        Assert.Equal(CardDisputeStatus.UnderReview, answered.Status);
    }

    [Fact]
    public async Task AMerchantTakenOutOfTheSettings_TakesNoPaymentsAnyMore()
    {
        _settings.Known = true;
        var order = await _h.CreateOrderAsync();
        var quote = await NewQuoteAsync();

        _settings.Known = false;

        foreach (var business in NewBusiness(quote.QuoteId).Append(() => PayAsync(order, PaymentMethod.Upi)).Append(() => RegisterWalletAsync(AnotherWallet)))
        {
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(business);
            Assert.Equal("MERCHANT_NOT_ACTIVE", refusal.Code);
            Assert.Contains("no merchant with this ID", refusal.Message, StringComparison.Ordinal);
        }

        _settings.Known = true;
        Assert.Equal(PaymentAttemptStatus.AwaitingAuthentication, (await PayAsync(order, PaymentMethod.Upi)).Status);
    }

    /// <summary>Everything that starts something new with a customer.</summary>
    private IEnumerable<Func<Task>> NewBusiness(Guid quoteId) =>
        [() => NewQuoteAsync(), () => NewOrderAsync(quoteId), () => NewCryptoPaymentAsync()];

    private async Task ActiveMerchantAsync()
    {
        await Registry.OpenAsync(Client, "Globex Tea", MerchantFeeTerms.None, MerchantScheduleTerms.None, Officer, Why, None);
        await Businesses.SendAsync(Client, SandboxBusinesses.Clean, None);
        await Registry.ActivateAsync(Client, Officer, Why, None);
    }

    private Task<Merchant> SuspendAsync() => Registry.SuspendAsync(Client, Officer, "Complaints from customers.", None);

    private Task<Quote> NewQuoteAsync() => _h.OnRamp.CreateQuoteAsync(Client, new CreateQuoteCommand("INR", 10_000m, "USDC@ethereum"), None);

    private Task<PaymentOrder> NewOrderAsync(Guid quoteId) =>
        _h.OnRamp.CreateOrderAsync(Client, new CreateOrderCommand(quoteId, SandboxCustomerDirectory.Verified), None);

    private Task<CryptoPaymentOrder> NewCryptoPaymentAsync() =>
        CryptoPayments.CreateAsync(Client, new CreateCryptoPaymentCommand("INR", 10_000m, "USDC@ethereum", SandboxCustomerDirectory.Verified), None);

    private async Task<SettlementWallet> RegisterWalletAsync(string address = ProcessorHarness.Address) =>
        (await Wallets.RegisterAsync(Client, "ethereum", address, null, None)).Wallet;

    private async Task<PayoutDestination> RegisterBankAccountAsync(string number = SandboxBeneficiaries.BankMatching) =>
        (await Payouts.RegisterBankAccountAsync(Client, "Globex Tea", number, SandboxBeneficiaries.TestIfsc, null, None)).Destination;

    private Task<PaymentAttemptView> PayAsync(PaymentOrder order, PaymentMethod method) => method switch
    {
        PaymentMethod.Card => _h.StartCardAsync(order, "4111 1111 1111 1111"),
        PaymentMethod.Upi => _h.StartUpiAsync(order),
        PaymentMethod.Netbanking => _h.StartNetbankingAsync(order),
        _ => _h.StartTransferAsync(order),
    };

    /// <summary>Settings with one merchant in them, or none.</summary>
    private sealed class SettingsMerchants : IConfiguredMerchants
    {
        public bool Known { get; set; }

        public IReadOnlyList<MerchantProfile> All => Find(Client) is { } merchant ? [merchant] : [];

        public MerchantProfile? Find(string clientId) =>
            Known && clientId == Client ? new MerchantProfile(clientId, "Acme Books", MerchantTier.Standard, MerchantTerms.Standard) : null;

        public MerchantWebhookTarget? WebhookTarget(string clientId) => null;
    }
}
