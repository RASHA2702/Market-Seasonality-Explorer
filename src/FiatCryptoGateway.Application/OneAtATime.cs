using System.Collections.Concurrent;
using FiatCryptoGateway.Domain;

namespace FiatCryptoGateway.Application;

/// <summary>
/// For what may be done only so many times a day and is counted when it is over: asking a verification company, which costs money each time.
/// Requests that all come at the same moment would be let through together, before the first of them is counted. So only one at a time gets
/// through for each merchant or person, and the others are turned away at once: nobody waits, and nothing is locked. Each copy of the gateway
/// knows only its own.
/// </summary>
internal sealed class OneAtATime<TWhose>
    where TWhose : notnull
{
    private readonly ConcurrentDictionary<TWhose, bool> _underWay = new();

    /// <summary>Does the work, or refuses with this code and message while some for the same merchant or person is under way.</summary>
    public async Task<TResult> DoAsync<TResult>(TWhose whose, string code, string message, Func<Task<TResult>> work)
    {
        if (!_underWay.TryAdd(whose, true))
        {
            throw new GatewayRuleException(code, message);
        }

        try
        {
            return await work();
        }
        finally
        {
            _underWay.TryRemove(whose, out _);
        }
    }
}
