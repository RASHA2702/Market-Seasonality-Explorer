using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiatCryptoGateway.Api.Auth;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>
/// Creates something exactly once per Idempotency-Key. A retry with the same key and body replays the first response; the same
/// key with a different body is refused; a key whose first request is still running is refused until it finishes. A request
/// that fails without producing a response frees its key, so the client can retry.
/// </summary>
internal static class IdempotentCreate
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string IdempotentReplayedHeader = "Idempotent-Replayed";

    public static async Task<IResult> RunAsync(
        HttpContext http,
        IIdempotencyStore idempotency,
        IOptions<JsonOptions> jsonOptions,
        Func<string, JsonSerializerOptions, CancellationToken, Task<StoredResponse>> execute,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(idempotency);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(execute);
        var clientId = http.User.GetClientId();
        var json = jsonOptions.Value.SerializerOptions;
        var key = http.Request.Headers[IdempotencyKeyHeader].ToString();
        if (key.Length is 0 or > 255)
        {
            return Error(StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED", "Send a unique Idempotency-Key header (1-255 characters).");
        }

        string body;
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync(cancellationToken);
        }

        var requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var existing = await idempotency.TryClaimAsync(clientId, key, requestHash, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            {
                return Error(StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was used with a different request.");
            }

            if (existing.Response is null)
            {
                return Error(StatusCodes.Status409Conflict, "REQUEST_IN_PROGRESS", "A request with this Idempotency-Key is still running.");
            }

            http.Response.Headers[IdempotentReplayedHeader] = "true";
            return Results.Content(existing.Response.Body, "application/json", Encoding.UTF8, existing.Response.StatusCode);
        }

        StoredResponse response;
        try
        {
            response = await execute(body, json, cancellationToken);
        }
        catch
        {
            // An unexpected failure produced no response; free the key so the client can retry.
            await idempotency.ReleaseAsync(clientId, key, CancellationToken.None);
            throw;
        }

        await idempotency.CompleteAsync(clientId, key, response, cancellationToken);
        return Results.Content(response.Body, "application/json", Encoding.UTF8, response.StatusCode);
    }

    /// <summary>A response to store for replay: an error with its stable code.</summary>
    public static StoredResponse Failure(JsonSerializerOptions json, int status, string code, string message) =>
        new(status, JsonSerializer.Serialize(new ErrorResponse(new ErrorDetail(code, message)), json));

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new ErrorResponse(new ErrorDetail(code, message)), statusCode: status);
}
