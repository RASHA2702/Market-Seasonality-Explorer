using FiatCryptoGateway.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.CryptoPayments;

public static class CryptoPaymentServiceCollectionExtensions
{
    /// <summary>
    /// Registers payments made in crypto. It needs <see cref="ICryptoPaymentStore"/> and <see cref="ICryptoPaymentProvider"/>
    /// from the chosen storage and providers, so it is added after them. The payments count toward each customer's limits.
    /// </summary>
    public static IServiceCollection AddCryptoPayments(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton<IValidateOptions<CryptoPaymentOptions>, CryptoPaymentOptionsValidator>();
        services.AddOptions<CryptoPaymentOptions>().Bind(configuration.GetSection(CryptoPaymentOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RupeeSettlementOptions>, RupeeSettlementOptionsValidator>();
        services.AddOptions<RupeeSettlementOptions>().Bind(configuration.GetSection(RupeeSettlementOptions.SectionName)).ValidateOnStart();
        services.AddSingleton(provider => new CryptoPaymentProviders(
            provider.GetRequiredService<IPriceFeed>(),
            provider.GetRequiredService<ICryptoPaymentProvider>(),
            provider.GetRequiredService<ICustodyProvider>(),
            provider.GetRequiredService<IExchangeProvider>(),
            provider.GetRequiredService<IPayoutNetwork>()));
        services.AddSingleton<ICustomerVolumeSource>(provider => provider.GetRequiredService<ICryptoPaymentStore>());
        services.AddSingleton<CryptoPaymentService>();
        services.AddSingleton<CryptoPaymentReviewService>();
        services.AddSingleton<Alerts.IAlertCheck, CryptoPaymentAlertChecks>();
        services.AddSingleton<Checkout.CryptoCheckoutService>();
        return services;
    }
}
