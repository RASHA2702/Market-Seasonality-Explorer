using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>Where a merchant is paid in rupees: the bank accounts and UPI addresses it registers.</summary>
public static class PayoutDestinationEndpoints
{
    public static IEndpointRouteBuilder MapPayoutDestinationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var api = app.MapGroup("/v1").RequireAuthorization(ApiPolicies.Merchant).AddEndpointFilter<GatewayErrorFilter>();
        api.MapGet("/payout-destinations", List);
        api.MapPost("/payout-destinations", Register);
        api.MapPost("/payout-destinations/{destinationId:guid}/disable", Disable);
        return app;
    }

    private static async Task<IEnumerable<PayoutDestinationResponse>> List(
        ClaimsPrincipal user,
        PayoutDestinationService payouts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return (await payouts.ListAsync(user.GetClientId(), cancellationToken)).Select(destination => PayoutDestinationResponse.From(destination, now));
    }

    /// <summary>Registers a destination: 201 when new, 200 when the same account was already registered and is in use or waiting.</summary>
    private static async Task<IResult> Register(
        RegisterPayoutDestinationRequest? request,
        ClaimsPrincipal user,
        PayoutDestinationService payouts,
        IOptions<ApiKeyOptions> merchants,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var clientId = user.GetClientId();
        // The name customers see for the merchant, which a blank one is refused at startup; without one, its client ID.
        var merchantName = merchants.Value.Clients.FirstOrDefault(client => client.ClientId == clientId)?.DisplayName ?? clientId;
        var kind = ParseKind(request);
        var (destination, created) = kind == PayoutDestinationKind.BankAccount
            ? await payouts.RegisterBankAccountAsync(clientId, merchantName, request!.AccountNumber, request.Ifsc, request.Label, cancellationToken)
            : await payouts.RegisterUpiAddressAsync(clientId, merchantName, request!.UpiAddress, request.Label, cancellationToken);
        var response = PayoutDestinationResponse.From(destination, time.GetUtcNow());
        return created ? Results.Json(response, statusCode: StatusCodes.Status201Created) : Results.Ok(response);
    }

    private static async Task<PayoutDestinationResponse> Disable(
        Guid destinationId,
        ClaimsPrincipal user,
        PayoutDestinationService payouts,
        TimeProvider time,
        CancellationToken cancellationToken) =>
        PayoutDestinationResponse.From(await payouts.DisableByMerchantAsync(user.GetClientId(), destinationId, cancellationToken), time.GetUtcNow());

    /// <summary>
    /// The kind of destination, and only the fields that belong to it: a bank account has an account number and an IFSC code, a
    /// UPI address has an address. A request that mixes them is refused rather than guessed at.
    /// </summary>
    private static PayoutDestinationKind ParseKind(RegisterPayoutDestinationRequest? request)
    {
        var kinds = string.Join(" or ", Enum.GetNames<PayoutDestinationKind>().Select(name => $"\"{name}\""));
        var named = request?.Kind is { } text
            ? Enum.GetValues<PayoutDestinationKind>().Where(kind => string.Equals(kind.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        if (request is null || named.Count != 1)
        {
            throw new GatewayRuleException("INVALID_REQUEST", $"kind is required: {kinds}.");
        }

        var kind = named[0];
        var hasBankFields = request.AccountNumber is not null || request.Ifsc is not null;
        if (kind == PayoutDestinationKind.BankAccount && request.UpiAddress is not null)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "A bank account has an accountNumber and an ifsc, not a upiAddress.");
        }

        if (kind == PayoutDestinationKind.UpiAddress && hasBankFields)
        {
            throw new GatewayRuleException("INVALID_REQUEST", "A UPI address has a upiAddress, not an accountNumber or an ifsc.");
        }

        return kind;
    }
}
