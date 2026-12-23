using System.Diagnostics;
using FiatCryptoGateway.Application;

namespace FiatCryptoGateway.Tests;

/// <summary>A caller that gives up and a partner that does not answer look alike. They are told apart here with the client real adapters use.</summary>
public sealed class CancellationTests
{
    private static readonly Uri Partner = new("https://partner.example/");

    [Fact]
    public async Task AnHttpClientsOwnTimeout_IsReportedAsACancellation_ButNotOneByTheCaller()
    {
        using var caller = new CancellationTokenSource();
        using var client = new HttpClient(new SilentPartner()) { Timeout = TimeSpan.FromMilliseconds(50) };

        var timeout = await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetAsync(Partner, caller.Token));

        Assert.False(timeout.IsCancellationBy(caller.Token));
    }

    [Fact]
    public async Task ACallItsCallerGivesUp_IsACancellationByTheCaller()
    {
        using var caller = new CancellationTokenSource();
        using var client = new HttpClient(new SilentPartner());
        var call = client.GetAsync(Partner, caller.Token);

        await caller.CancelAsync();

        var givenUp = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(givenUp.IsCancellationBy(caller.Token));
    }

    [Fact]
    public async Task ACallThatFailsWhileItsCallerGivesUp_HasStillFailed()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        Assert.False(new HttpRequestException("The connection was refused.").IsCancellationBy(caller.Token));
    }

    /// <summary>A server that takes a request and never answers it.</summary>
    private sealed class SilentPartner : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }
    }
}
