using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Endpoints;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// The rule that order creation and payment creation in crypto both rely on: one Idempotency-Key, one creation. It is tested
/// here on its own, because what matters (the limits of a key, what a failure does to it, whose key it is) would take an
/// unwieldy set-up to reach through either endpoint.
/// </summary>
public sealed class IdempotentCreateTests
{
    private const string Body = """{"amount":10000}""";
    private static readonly IOptions<JsonOptions> Json = Options.Create(new JsonOptions());

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(255, true)]
    [InlineData(256, false)]
    [InlineData(1_000, false)]
    public async Task AKey_IsBetweenOneAndTwoHundredFiftyFiveCharacters(int length, bool accepted)
    {
        var executed = 0;

        var result = await RunAsync(new InMemoryIdempotencyStore(), "client-a", new string('k', length), Body, Succeeding(() => ++executed));

        Assert.Equal(accepted ? StatusCodes.Status201Created : StatusCodes.Status400BadRequest, StatusOf(result));
        Assert.Equal(accepted ? 1 : 0, executed);
        if (!accepted)
        {
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", ErrorCodeOf(result));
        }
    }

    [Fact]
    public async Task ARetry_ReplaysTheFirstAnswer_AndCreatesNothingAgain()
    {
        var store = new InMemoryIdempotencyStore();
        var executed = 0;
        var first = Request("client-a", "key-1", Body);
        var again = Request("client-a", "key-1", Body);

        var created = await IdempotentCreate.RunAsync(first, store, Json, Succeeding(() => ++executed), CancellationToken.None);
        var replayed = await IdempotentCreate.RunAsync(again, store, Json, Succeeding(() => ++executed), CancellationToken.None);

        Assert.Equal(1, executed);
        Assert.Equal((StatusCodes.Status201Created, "{\"created\":1}"), (StatusOf(created), BodyOf(created)));
        Assert.Equal((StatusCodes.Status201Created, "{\"created\":1}"), (StatusOf(replayed), BodyOf(replayed)));
        Assert.False(first.Response.Headers.ContainsKey(IdempotentCreate.IdempotentReplayedHeader));
        Assert.Equal("true", again.Response.Headers[IdempotentCreate.IdempotentReplayedHeader].ToString());
    }

    [Fact]
    public async Task AKeyUsedWithAnotherBody_IsRefused()
    {
        var store = new InMemoryIdempotencyStore();
        var executed = 0;
        await RunAsync(store, "client-a", "key-1", Body, Succeeding(() => ++executed));

        var different = await RunAsync(store, "client-a", "key-1", """{"amount":20000}""", Succeeding(() => ++executed));

        Assert.Equal(1, executed);
        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED"), (StatusOf(different), ErrorCodeOf(different)));
    }

    [Theory]
    [InlineData("POST", "/v1/orders/2/refunds")]
    [InlineData("POST", "/v1/orders")]
    [InlineData("PUT", "/v1/orders/1/refunds")]
    public async Task AKeyUsedAtAnotherAddress_IsRefused_EvenWithTheSameBody(string method, string path)
    {
        var store = new InMemoryIdempotencyStore();
        var executed = 0;
        await IdempotentCreate.RunAsync(
            Request("client-a", "key-1", Body, path: "/v1/orders/1/refunds"), store, Json, Succeeding(() => ++executed), CancellationToken.None);

        var elsewhere = await IdempotentCreate.RunAsync(
            Request("client-a", "key-1", Body, method, path), store, Json, Succeeding(() => ++executed), CancellationToken.None);

        Assert.Equal(1, executed);
        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED"), (StatusOf(elsewhere), ErrorCodeOf(elsewhere)));
    }

    [Fact]
    public async Task AKeyFirstUsedBeforeTheAddressCounted_IsStillReplayed_AndOnlyWithItsOwnBody()
    {
        // As such a key was kept: with the SHA-256 of its body alone.
        var store = new InMemoryIdempotencyStore();
        var ofTheBody = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Body)));
        Assert.Null(await store.TryClaimAsync("client-a", "key-1", ofTheBody, CancellationToken.None));
        await store.CompleteAsync("client-a", "key-1", new StoredResponse(StatusCodes.Status201Created, "{\"created\":\"before\"}"), CancellationToken.None);
        var executed = 0;

        var retried = await RunAsync(store, "client-a", "key-1", Body, Succeeding(() => ++executed));
        var different = await RunAsync(store, "client-a", "key-1", """{"amount":20000}""", Succeeding(() => ++executed));

        Assert.Equal(0, executed);
        Assert.Equal((StatusCodes.Status201Created, "{\"created\":\"before\"}"), (StatusOf(retried), BodyOf(retried)));
        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED"), (StatusOf(different), ErrorCodeOf(different)));
    }

    [Fact]
    public async Task AFailedRequest_FreesItsKey_SoTheClientCanTryAgain()
    {
        var store = new InMemoryIdempotencyStore();
        var executed = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            store, "client-a", "key-1", Body, (_, _, _) => throw new InvalidOperationException("The database went away.")));
        var retried = await RunAsync(store, "client-a", "key-1", Body, Succeeding(() => ++executed));
        var replayed = await RunAsync(store, "client-a", "key-1", Body, Succeeding(() => ++executed));

        Assert.Equal(1, executed);                                              // the retry created it; the replay did not
        Assert.Equal((StatusCodes.Status201Created, "{\"created\":1}"), (StatusOf(retried), BodyOf(retried)));
        Assert.Equal((StatusCodes.Status201Created, "{\"created\":1}"), (StatusOf(replayed), BodyOf(replayed)));
    }

    [Fact]
    public async Task ARequestStillRunning_BlocksARetryOfTheSameKey()
    {
        var store = new InMemoryIdempotencyStore();
        var started = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var executed = 0;
        var first = RunAsync(store, "client-a", "key-1", Body, async (_, _, _) =>
        {
            executed++;
            started.SetResult();
            await finish.Task;
            return new StoredResponse(StatusCodes.Status201Created, "{\"created\":1}");
        });
        await started.Task;

        var retry = await RunAsync(store, "client-a", "key-1", Body, Succeeding(() => ++executed));
        finish.SetResult();
        var completed = await first;

        Assert.Equal((StatusCodes.Status409Conflict, "REQUEST_IN_PROGRESS"), (StatusOf(retry), ErrorCodeOf(retry)));
        Assert.Equal(1, executed);
        Assert.Equal(StatusCodes.Status201Created, StatusOf(completed));
    }

    [Fact]
    public async Task AKey_BelongsToTheMerchantThatSentIt()
    {
        var store = new InMemoryIdempotencyStore();
        var executed = 0;

        var first = await RunAsync(store, "client-a", "key-1", Body, Succeeding(() => ++executed));
        var other = await RunAsync(store, "client-b", "key-1", Body, Succeeding(() => ++executed));

        Assert.Equal(2, executed);                                              // another merchant's key is another key, never a replay of its answer
        Assert.Equal("{\"created\":1}", BodyOf(first));
        Assert.Equal("{\"created\":2}", BodyOf(other));
    }

    [Fact]
    public async Task AnErrorOfTheCreation_IsStoredAndReplayedLikeAnyAnswer()
    {
        var store = new InMemoryIdempotencyStore();
        var executed = 0;
        Task<StoredResponse> Refuse(string _, JsonSerializerOptions json, CancellationToken __)
        {
            executed++;
            return Task.FromResult(IdempotentCreate.Failure(json, StatusCodes.Status422UnprocessableEntity, "KYC_REQUIRED", "The customer has not completed KYC."));
        }

        var first = await RunAsync(store, "client-a", "key-1", Body, Refuse);
        var again = await RunAsync(store, "client-a", "key-1", Body, Refuse);

        Assert.Equal(1, executed);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, StatusOf(again));
        Assert.Equal(BodyOf(first), BodyOf(again));
        Assert.Contains("KYC_REQUIRED", BodyOf(again), StringComparison.Ordinal);
    }

    private static Func<string, JsonSerializerOptions, CancellationToken, Task<StoredResponse>> Succeeding(Func<int> countCreations) =>
        (_, _, _) => Task.FromResult(new StoredResponse(StatusCodes.Status201Created, $"{{\"created\":{countCreations()}}}"));

    private static Task<IResult> RunAsync(
        IIdempotencyStore store,
        string clientId,
        string key,
        string body,
        Func<string, JsonSerializerOptions, CancellationToken, Task<StoredResponse>> execute) =>
        IdempotentCreate.RunAsync(Request(clientId, key, body), store, Json, execute, CancellationToken.None);

    private static DefaultHttpContext Request(string clientId, string key, string body, string method = "POST", string path = "/v1/orders")
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ApiKeyAuthenticationHandler.ClientIdClaim, clientId)], "test")),
        };
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.Headers[IdempotentCreate.IdempotencyKeyHeader] = key;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return http;
    }

    private static int StatusOf(IResult result) => ((IStatusCodeHttpResult)result).StatusCode!.Value;

    private static string BodyOf(IResult result) => ((ContentHttpResult)result).ResponseContent!;

    private static string ErrorCodeOf(IResult result) => ((ErrorResponse)((IValueHttpResult)result).Value!).Error.Code;
}
