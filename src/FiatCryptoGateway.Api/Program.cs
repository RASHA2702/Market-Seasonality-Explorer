using FiatCryptoGateway.Api;
using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Api.Review;
using FiatCryptoGateway.Api.Endpoints;
using FiatCryptoGateway.Api.Pages;

if (args is [HealthProbe.Argument, ..])
{
    return await HealthProbe.CheckAsync();
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddGatewayApi(builder.Configuration);

var app = builder.Build();

// First, so the rate limits and logs see the client's address rather than the proxy's.
app.UseForwardedHeaders();
app.UseWalletApp();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapHealthChecks("/health");
app.MapGatewayEndpoints();
app.MapPricingEndpoints();
app.MapMerchantAccountEndpoints();
app.MapMerchantReviewEndpoints();
app.MapMerchantAccessEndpoints();
app.MapCryptoPaymentEndpoints();
app.MapPayoutDestinationEndpoints();
app.MapRefundEndpoints();
app.MapDisputeEndpoints();
app.MapBankTransferEndpoints();
app.MapWalletEndpoints();
app.MapWalletPinEndpoints();
app.MapWalletTopUpEndpoints();
app.MapWalletSendBackEndpoints();
app.MapWalletReviewEndpoints();
app.MapCheckout();
app.MapCryptoCheckout();
app.MapMerchantPage();
app.MapReviewConsole();
app.MapReviewerAccess();

app.Run();
return 0;

public partial class Program;
