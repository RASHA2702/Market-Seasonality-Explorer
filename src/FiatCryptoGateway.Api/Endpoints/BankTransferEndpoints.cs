using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Checkout;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Merchants;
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
    /// <summary>What a reviewer is shown: the money not finished with (up to this many), and the latest sent back (<see cref="ReviewReturnedLimit"/>).</summary>
    public const int ReviewUnfinishedLimit = 200;
    public const int ReviewReturnedLimit = 50;

    public static IEndpointRouteBuilder MapBankTransferEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // The compliance officer's view of the money that arrived by bank transfer. Reviewers only watch: the gateway handles it.
        var review = app.MapGroup("/v1/review/bank-credits").RequireAuthorization(ApiPolicies.Reviewer).AddEndpointFilter<GatewayErrorFilter>();
        review.MapGet(string.Empty, ListUnfinishedForReview);
        review.MapGet("/returned", ListReturnedForReview);

        var sandbox = app.MapGroup("/v1/sandbox").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        sandbox.MapPost("/orders/{orderId:guid}/bank-transfer", Simulate);
        return app;
    }

    /// <summary>The money every merchant's customers sent that the gateway has not finished with, the money that arrived first first.</summary>
    private static async Task<IEnumerable<ReviewBankCreditResponse>> ListUnfinishedForReview(
        IBankCreditStore credits, MerchantDirectory merchants, IOptions<AlertOptions> alerts, TimeProvider time, CancellationToken cancellationToken) =>
        await ForReviewAsync(
            await credits.ListUnfinishedAsync(ReviewUnfinishedLimit, cancellationToken), merchants, alerts.Value, time.GetUtcNow(), cancellationToken);

    /// <summary>The latest money the gateway sent back, the money sent back last first.</summary>
    private static async Task<IEnumerable<ReviewBankCreditResponse>> ListReturnedForReview(
        IBankCreditStore credits, MerchantDirectory merchants, IOptions<AlertOptions> alerts, TimeProvider time, CancellationToken cancellationToken) =>
        await ForReviewAsync(
            await credits.ListLatestReturnedAsync(ReviewReturnedLimit, cancellationToken), merchants, alerts.Value, time.GetUtcNow(), cancellationToken);

    private static async Task<IEnumerable<ReviewBankCreditResponse>> ForReviewAsync(
        IReadOnlyList<BankCredit> found, MerchantDirectory merchants, AlertOptions alerts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var names = await merchants.NamesAsync(found.Select(credit => credit.ClientId).OfType<string>(), cancellationToken);
        return found.Select(credit => ReviewBankCreditResponse.From(
            credit,
            credit.ClientId is { } clientId ? names[clientId] : null,
            BankCreditWaits.IsOverdue(credit, now, alerts),
            now));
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
