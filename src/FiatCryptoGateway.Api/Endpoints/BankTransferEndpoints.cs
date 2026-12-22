using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

public static class BankTransferEndpoints
{
    public static IEndpointRouteBuilder MapBankTransferEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var sandbox = app.MapGroup("/v1/sandbox").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        sandbox.MapPost("/orders/{orderId:guid}/bank-transfer", Simulate);
        return app;
    }

    /// <summary>
    /// Plays the customer's bank: sends a bank transfer for the order, has the gateway read it at once, and says what became of
    /// the money. It goes to the account of the order's latest bank transfer payment, whatever became of that payment, so wrong,
    /// late and second transfers are sent back as they would be. An order with none yet gets one first, as when a customer chooses
    /// bank transfer at the checkout. Each call sends money, as it would at a bank.
    /// </summary>
    private static async Task<SandboxBankTransferResponse> Simulate(
        Guid orderId,
        SimulateBankTransferRequest? request,
        ClaimsPrincipal user,
        OnRampService onRamp,
        PaymentProcessor processor,
        PaymentRailSet rails,
        IPaymentAttemptStore attempts,
        IBankCreditStore credits,
        IOptions<FiatProviderOptions> fiat,
        CheckoutLinks links,
        CancellationToken cancellationToken)
    {
        var clientId = user.GetClientId();
        var due = (await onRamp.GetOrderAsync(clientId, orderId, cancellationToken)).Quote.SourceAmount; // another merchant's order is not found
        if (fiat.Value.Provider != FiatProviderChoice.Processor || rails.BankTransfers is not SandboxBankTransferRail bank)
        {
            throw new GatewayRuleException("PAYMENT_METHOD_UNAVAILABLE", "Only the gateway's own processor takes bank transfers.");
        }

        var amount = new Money(request?.Amount ?? due.Amount, due.Asset);
        var network = request?.Network is { } named ? EnumNames.Parse<TransferNetwork>("network", named) : SandboxBankTransferRail.UsualNetworkFor(amount.Amount);
        var account = await AccountForAsync(processor, attempts, orderId, cancellationToken);
        var sent = bank.Send(account, amount, network, "Sandbox test account");
        await processor.TakeBankCreditsAsync(cancellationToken);

        var credit = await credits.FindByBankIdAsync(sent.BankCreditId, cancellationToken);
        return new SandboxBankTransferResponse(
            account,
            amount.ToFixedString(),
            network.ToString(),
            sent.ReceivedAt,
            StatusOf(credit),
            credit?.ReturnReason,
            OrderResponse.From(await onRamp.GetOrderAsync(clientId, orderId, cancellationToken), links));
    }

    /// <summary>The account of the order's latest bank transfer, or a new one made as the checkout would make it.</summary>
    private static async Task<string> AccountForAsync(
        PaymentProcessor processor, IPaymentAttemptStore attempts, Guid orderId, CancellationToken cancellationToken)
    {
        var latest = (await attempts.ListForOrderAsync(orderId, cancellationToken))
            .Where(attempt => attempt.Method == PaymentMethod.BankTransfer && attempt.RailReference is not null)
            .LastOrDefault();
        if (latest is not null)
        {
            return latest.RailReference!;
        }

        var started = await processor.StartAsync(orderId, new BankTransferInput(), cancellationToken);
        return (await attempts.FindAsync(started.AttemptId, cancellationToken))?.RailReference
            ?? throw new GatewayRuleException("PAYMENT_DECLINED", "The payment was refused, so no account was made to send money to.");
    }

    /// <summary>What the gateway has done with the money. It has no record yet of money the bank credits later.</summary>
    private static string StatusOf(BankCredit? credit) =>
        credit?.Status switch
        {
            null => "OnItsWay",
            BankCreditStatus.Applied => "Paid",
            BankCreditStatus.ToReturn => "BeingReturned",
            BankCreditStatus.Returned => "Returned",
            _ => "Arrived",
        };
}
