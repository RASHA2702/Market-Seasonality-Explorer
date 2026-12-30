using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Sandbox;

public static class SandboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers simulated providers. Nothing here can move real money: there is no network call to any
    /// bank, exchange, custodian or KYC vendor. Storage is registered separately.
    /// </summary>
    public static IServiceCollection AddSandboxProviders(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<SandboxOptions>().Bind(configuration.GetSection(SandboxOptions.SectionName));
        services.AddSingleton(_ => SandboxAssets.CreateCatalog());
        services.AddSingleton<SandboxWebhookSecret>();

        services.AddSingleton<IPriceFeed, SandboxPriceFeed>();
        services.AddSingleton<SandboxFiatProvider>();

        // Two ways to collect rupees, chosen by Gateway:Fiat:Provider: the gateway's own processor (the default) or the
        // earlier simulated partner. Only the chosen one is the order flow's provider and the reconciled report source.
        static bool UsesPartner(IServiceProvider provider) =>
            provider.GetRequiredService<IOptions<FiatProviderOptions>>().Value.Provider == FiatProviderChoice.SandboxPartner;

        services.AddSingleton<IFiatPaymentProvider>(provider =>
            UsesPartner(provider) ? provider.GetRequiredService<SandboxFiatProvider>() : provider.GetRequiredService<GatewayProcessorProvider>());
        services.AddSingleton<ISettlementReportSource>(provider =>
            UsesPartner(provider) ? provider.GetRequiredService<SandboxFiatProvider>() : provider.GetRequiredService<GatewayProcessorProvider>());

        // Simulated payment networks, one per payment method. Test instruments only. The card network is also where the
        // sandbox's simulated disputes come from, so the simulator is given the same instance that takes the payments.
        services.AddSingleton<SandboxCardRail>();
        services.AddSingleton<IPaymentRail>(provider => provider.GetRequiredService<SandboxCardRail>());
        services.AddSingleton<IPaymentRail, SandboxUpiRail>();
        services.AddSingleton<IPaymentRail, SandboxNetbankingRail>();
        services.AddSingleton<SandboxBankTransferRail>();
        services.AddSingleton<IPaymentRail>(provider => provider.GetRequiredService<SandboxBankTransferRail>());
        services.AddSingleton<SandboxDisputeSimulator>();
        services.AddSingleton<SandboxLiquidityProvider>();
        services.AddSingleton<ILiquidityProvider>(provider => provider.GetRequiredService<SandboxLiquidityProvider>());
        services.AddSingleton<SandboxCustodyProvider>();
        services.AddSingleton<ICustodyProvider>(provider => provider.GetRequiredService<SandboxCustodyProvider>());
        services.AddSingleton<SandboxChain>();
        services.AddSingleton<SandboxCryptoPaymentProvider>();
        services.AddSingleton<ICryptoPaymentProvider>(provider => provider.GetRequiredService<SandboxCryptoPaymentProvider>());
        services.AddSingleton<ISettlementReportSource, SandboxCustodyReport>();   // reconciled with the books like the fiat provider's
        services.AddSingleton<ICustomerDirectory, SandboxCustomerDirectory>();
        services.AddSingleton<IWalletScreening, SandboxWalletScreening>();
        services.AddSingleton<SandboxBeneficiaryDirectory>();                          // test accounts only; the payout network asks it who is who
        services.AddSingleton<IBeneficiaryDirectory>(provider => provider.GetRequiredService<SandboxBeneficiaryDirectory>());
        services.AddSingleton<IBusinessVerifier, SandboxBusinessVerifier>();                 // test businesses only
        services.AddSingleton<Application.Wallets.IPersonVerifier, SandboxPersonVerifier>(); // test people only
        services.AddSingleton<Application.Wallets.IWalletMailer, SandboxWalletMailer>();     // sends nothing, and only to addresses nobody has
        services.AddSingleton<SandboxExchange>();
        services.AddSingleton<IExchangeProvider>(provider => provider.GetRequiredService<SandboxExchange>());
        services.AddSingleton<SandboxPayoutNetwork>();
        services.AddSingleton<IPayoutNetwork>(provider => provider.GetRequiredService<SandboxPayoutNetwork>());
        services.AddSingleton<ISettlementReportSource, SandboxExchangeReport>();      // both reconciled with the books, like the custodian
        services.AddSingleton<ISettlementReportSource, SandboxPayoutReport>();
        services.AddSingleton<ISettlementReportSource, BankStatementSource>();        // the bank's statement, checked against the transfers recorded

        services.AddSingleton<SandboxFiatWebhookHandler>();
        return services;
    }

    /// <summary>Process-memory storage: fast and dependency-free, lost on restart, single instance only.</summary>
    public static IServiceCollection AddInMemoryStores(this IServiceCollection services)
    {
        // Nothing kept here outlives the gateway, so the key that encrypts it need not either.
        services.AddSingleton<Application.Secrets.TemporarySecretsKey>();
        services.AddSingleton<InMemoryLedgerStore>();
        services.AddSingleton<ILedgerStore>(provider => provider.GetRequiredService<InMemoryLedgerStore>());
        services.AddSingleton<InMemoryOutbox>();
        services.AddSingleton<IOutbox>(provider => provider.GetRequiredService<InMemoryOutbox>());
        services.AddSingleton<IQuoteStore, InMemoryQuoteStore>();
        services.AddSingleton<InMemoryOrderStore>();
        services.AddSingleton<IOrderStore>(provider => provider.GetRequiredService<InMemoryOrderStore>());
        services.AddSingleton<InMemoryCryptoPaymentStore>();
        services.AddSingleton<ICryptoPaymentStore>(provider => provider.GetRequiredService<InMemoryCryptoPaymentStore>());
        services.AddSingleton<Application.Merchants.IMerchantLedger, InMemoryMerchantLedger>();
        services.AddSingleton<Application.Merchants.IMerchantPaymentList, InMemoryMerchantPaymentList>();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddSingleton<IWebhookInbox, InMemoryWebhookInbox>();
        services.AddSingleton<IOrderLocks, InMemoryOrderLocks>();
        services.AddSingleton<IReconciliationStore, InMemoryReconciliationStore>();
        services.AddSingleton<ISettlementStore, InMemorySettlementStore>();
        services.AddSingleton<IPayoutDestinationStore, InMemoryPayoutDestinationStore>();
        services.AddSingleton<Application.Merchants.IMerchantStore, InMemoryMerchantStore>();
        services.AddSingleton<Application.Merchants.IMerchantAccessStore, InMemoryMerchantAccessStore>();
        services.AddSingleton<Application.Reviewers.IReviewerAccessStore, InMemoryReviewerAccessStore>();
        services.AddSingleton<Application.Alerts.IBackupRunStore, InMemoryBackupRunStore>();
        services.AddSingleton<Application.Payments.IPaymentAttemptStore, InMemoryPaymentAttemptStore>();
        services.AddSingleton<Application.Payments.IMerchantRefundStore, InMemoryMerchantRefundStore>();
        services.AddSingleton<Application.Payments.ICardDisputeStore, InMemoryCardDisputeStore>();
        services.AddSingleton<Application.Payments.IBankCreditStore, InMemoryBankCreditStore>();
        services.AddSingleton<InMemoryWalletStore>();
        services.AddSingleton<Application.Wallets.IWalletStore>(provider => provider.GetRequiredService<InMemoryWalletStore>());
        services.AddSingleton<InMemoryTopUpStore>();
        services.AddSingleton<Application.Wallets.ITopUpStore>(provider => provider.GetRequiredService<InMemoryTopUpStore>());
        services.AddSingleton<Application.Wallets.ISendBackStore, InMemorySendBackStore>();
        services.AddSingleton<Application.Wallets.IWalletHolderStore, InMemoryWalletHolderStore>();
        services.AddSingleton<Application.Wallets.IWalletCodeStore, InMemoryWalletCodeStore>();
        services.AddSingleton<Application.Wallets.IWalletAccessStore, InMemoryWalletAccessStore>();
        services.AddSingleton<Application.Alerts.IAlertLog, InMemoryAlertLog>();
        services.AddSingleton<IStorageInitializer, InMemoryStorageInitializer>();
        return services;
    }
}
