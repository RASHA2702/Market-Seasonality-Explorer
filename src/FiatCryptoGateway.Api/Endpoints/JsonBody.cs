using System.Text.Json;
using FiatCryptoGateway.Domain;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>Reads a request's JSON and says what is wrong with it, where the framework would answer with a bare 400.</summary>
internal static class JsonBody
{
    public static async Task<T> ReadAsync<T>(HttpContext http, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(http);
        var options = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, options, cancellationToken)
                ?? throw new GatewayRuleException("INVALID_REQUEST", "The request needs a JSON body.");
        }
        catch (JsonException exception)
        {
            // The path is where the reader stopped: "$" for the body as a whole, "$.fees.fixedFee" for one of its fields.
            throw new GatewayRuleException(
                "INVALID_REQUEST",
                exception.Path is { Length: > 1 } path
                    ? $"The request does not take {path[2..]}, or not with this value."
                    : "The request body is not valid JSON.");
        }
    }
}
