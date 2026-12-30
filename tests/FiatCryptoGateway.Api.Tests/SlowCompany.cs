using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A verification company that knows no person and no business, and answers the first question only when a test says so.</summary>
internal sealed class SlowCompany : IPersonVerifier, IBusinessVerifier
{
    private readonly TaskCompletionSource _wasAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _asked;

    public int Asked => _asked;

    public Task WasAskedAsync() => _wasAsked.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public void Answer() => _answer.SetResult();

    async Task<PersonReport?> IPersonVerifier.CheckAsync(PapersNumber passport, PapersNumber visa, CancellationToken cancellationToken)
    {
        await LookAsync(cancellationToken);
        return null;
    }

    async Task<BusinessReport?> IBusinessVerifier.CheckAsync(BusinessNumber number, string merchantName, CancellationToken cancellationToken)
    {
        await LookAsync(cancellationToken);
        return null;
    }

    private async Task LookAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _asked) == 1)
        {
            _wasAsked.SetResult();
            await _answer.Task.WaitAsync(cancellationToken);
        }
    }
}
