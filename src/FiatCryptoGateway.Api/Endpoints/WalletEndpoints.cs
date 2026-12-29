using System.Security.Claims;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// What a person's wallet app calls: signing up and signing in, sending a passport and a visa, freezing the wallet, the wallet itself and its
/// statement, and, in the sandbox only, a wallet for a made-up person, money that is not real and shops that do not exist.
/// </summary>
public static class WalletEndpoints
{
    /// <summary>What the statement says about money that was added.</summary>
    public const string TestMoney = "Test money";

    public static IEndpointRouteBuilder MapWalletEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var all = app.MapGroup("/v1").AddEndpointFilter<GatewayErrorFilter>().WithAnswersNotKept();
        var anyone = all.MapGroup("/wallet").AllowAnonymous().RequireRateLimiting(SignInLimits.WalletSignIn);
        anyone.MapPost("/sign-up", SignUp).AddEndpointFilter(PublicPasswordChecks.TakeTurnsAsync);
        anyone.MapPost("/sign-in", SignIn).AddEndpointFilter(PublicPasswordChecks.TakeTurnsAsync);
        anyone.MapPost("/session", EnterCode);
        anyone.MapPost("/emergency-freeze", FreezeWithoutSigningIn).AddEndpointFilter(PublicPasswordChecks.TakeTurnsAsync);
        all.MapPost("/sandbox/wallets", Open).AllowAnonymous().RequireRateLimiting(SignInLimits.Wallet);

        var holder = all.MapGroup(string.Empty).RequireAuthorization(ApiPolicies.WalletHolder);
        holder.MapGet("/wallet", Get);
        holder.MapGet("/wallet/movements", ListMovements);
        holder.MapDelete("/wallet/session", EndSession);
        holder.MapPost("/wallet/papers", SendPapers);
        holder.MapPost("/wallet/freeze", Freeze);
        holder.MapPost("/wallet/unfreeze", async (ClaimsPrincipal user, WalletPeople people, TimeProvider time, CancellationToken ct) =>
            WalletPersonResponse.From(await people.LiftFreezeAsync(user.GetWallet().WalletId, ct), time.GetUtcNow()));
        holder.MapPost("/sandbox/wallet/money", AddMoney).RequireRateLimiting(SignInLimits.Wallet);
        holder.MapPost("/sandbox/wallet/payments", Pay).RequireRateLimiting(SignInLimits.Wallet);
        return app;
    }

    /// <summary>The same answer whether or not the address has a wallet: which addresses have one is nobody's business.</summary>
    private static async Task<WalletCodeSentResponse> SignUp(HttpContext http, WalletAccessService access, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletSignInRequest>(http, cancellationToken);
        return WalletCodeSentResponse.From(await access.SignUpAsync(request.Email, request.Password, cancellationToken));
    }

    private static async Task<IResult> SignIn(HttpContext http, WalletAccessService access, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletSignInRequest>(http, cancellationToken);
        return await access.StartSignInAsync(request.Email, request.Password, cancellationToken) is { } sent
            ? Results.Ok(WalletCodeSentResponse.From(sent))
            : SignInFailed();
    }

    /// <summary>For somebody whose phone is gone: the address and the password freeze the wallet, without the code that is mailed.</summary>
    private static async Task<IResult> FreezeWithoutSigningIn(HttpContext http, WalletAccessService access, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletSignInRequest>(http, cancellationToken);
        return await access.FreezeAsync(request.Email, request.Password, cancellationToken) ? Results.NoContent() : SignInFailed();
    }

    private static IResult SignInFailed() =>
        Results.Json(
            new ErrorResponse(new ErrorDetail("SIGN_IN_FAILED", "That email address and password do not belong together. Check both.")),
            statusCode: StatusCodes.Status401Unauthorized);

    private static async Task<IResult> EnterCode(
        HttpContext http,
        WalletAccessService access,
        WalletService wallets,
        IOptions<WalletAccessOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletCodeRequest>(http, cancellationToken);
        var signIn = await access.EnterCodeAsync(request.Ticket, request.Code, cancellationToken);
        var wallet = await wallets.GetAsync(Guid.Parse(signIn.Identity.Account), cancellationToken);
        return Results.Json(
            WalletSignedInResponse.From(signIn, options.Value.SessionIdleMinutes, wallet, time.GetUtcNow()), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Open(WalletService wallets, CancellationToken cancellationToken) =>
        Results.Json(OpenedWalletResponse.From(await wallets.OpenAsync(cancellationToken)), statusCode: StatusCodes.Status201Created);

    private static async Task<WalletResponse> Get(
        ClaimsPrincipal user, WalletService wallets, TimeProvider time, CancellationToken cancellationToken) =>
        WalletResponse.From(await wallets.GetAsync(user.GetWallet().WalletId, cancellationToken), time.GetUtcNow());

    private static async Task<WalletPersonResponse> SendPapers(
        HttpContext http, WalletPeople people, TimeProvider time, CancellationToken cancellationToken)
    {
        var request = await JsonBody.ReadAsync<WalletPapersRequest>(http, cancellationToken);
        var holder = await people.SendPapersAsync(http.User.GetWallet().WalletId, request.PassportNumber, request.VisaNumber, cancellationToken);
        return WalletPersonResponse.From(holder, time.GetUtcNow());
    }

    /// <summary>This request's own session ends with all the others, so there is nothing left to show.</summary>
    private static async Task<IResult> Freeze(ClaimsPrincipal user, WalletPeople people, CancellationToken cancellationToken)
    {
        await people.FreezeAsync(user.GetWallet().WalletId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<WalletMovementsResponse> ListMovements(
        ClaimsPrincipal user, WalletService wallets, int? before, int? limit, CancellationToken cancellationToken) =>
        WalletMovementsResponse.From(await wallets.ListMovementsAsync(user.GetWallet().WalletId, before, limit, cancellationToken));

    private static async Task<IResult> EndSession(
        HttpContext http, WalletAccessService access, WalletService wallets, CancellationToken cancellationToken)
    {
        var wallet = http.User.GetWallet();
        await (WalletAccessService.IsSessionToken(GatewayAuthentication.BearerToken(http.Request))
            ? access.SignOutAsync(wallet, cancellationToken)
            : wallets.EndSessionAsync(wallet, cancellationToken));
        return Results.NoContent();
    }

    private static Task<IResult> AddMoney(HttpContext http, WalletService wallets, CancellationToken cancellationToken) =>
        MoveAsync<AddWalletMoneyRequest>(
            http,
            (request, key) => wallets.AddMoneyAsync(http.User.GetWallet().WalletId, AmountOf(request.Amount), TestMoney, key, cancellationToken),
            cancellationToken);

    private static Task<IResult> Pay(HttpContext http, WalletService wallets, CancellationToken cancellationToken) =>
        MoveAsync<WalletPaymentRequest>(
            http,
            (request, key) => wallets.PayAsync(
                http.User.GetWallet().WalletId, AmountOf(request.Amount), ShopOf(request.Shop), key, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Moves money once for each Idempotency-Key, which is kept with the movement itself: however often and however late the app asks again,
    /// it is answered with the movement that was made. A request that was refused moved nothing, so its key can be used again.
    /// </summary>
    private static async Task<IResult> MoveAsync<TRequest>(
        HttpContext http, Func<TRequest, string, Task<WalletMovementMade>> move, CancellationToken cancellationToken)
        where TRequest : class
    {
        if (IdempotentCreate.KeyOf(http) is not { } key)
        {
            return IdempotentCreate.KeyRequired();
        }

        var made = await move(await JsonBody.ReadAsync<TRequest>(http, cancellationToken), key);
        if (made.MadeBefore)
        {
            http.Response.Headers[IdempotentCreate.IdempotentReplayedHeader] = "true";
        }

        return Results.Json(WalletMovementResponse.From(made.Movement), statusCode: StatusCodes.Status201Created);
    }

    private static decimal AmountOf(decimal? amount) =>
        amount ?? throw new GatewayRuleException("INVALID_REQUEST", "amount is required, for example 500.00.");

    private static string ShopOf(string? shop)
    {
        var name = shop?.Trim();
        return string.IsNullOrEmpty(name) || name.Length > WalletBalance.MaxDescriptionLength || name.Any(char.IsControl)
            ? throw new GatewayRuleException("INVALID_SHOP", $"shop must be a name of 1 to {WalletBalance.MaxDescriptionLength} printable characters.")
            : name;
    }
}
