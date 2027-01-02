using FiatCryptoGateway.Api.Auth;
using Microsoft.AspNetCore.Http;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Somebody else whose password the gateway is checking, for as long as a test needs that.</summary>
internal sealed class PasswordBeingChecked : IAsyncDisposable
{
    private readonly TaskCompletionSource<object?> _checking = new();
    private readonly Task<object?> _turn;

    public PasswordBeingChecked(IServiceProvider services)
    {
        var request = EndpointFilterInvocationContext.Create(new DefaultHttpContext { RequestServices = services });
        _turn = PublicPasswordChecks.TakeTurnsAsync(request, _ => new ValueTask<object?>(_checking.Task)).AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        _checking.SetResult(null);
        await _turn;
    }
}
