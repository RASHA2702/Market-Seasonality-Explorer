using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Notifications over real connections: how they arrive, where they may go, and what counts as delivered.</summary>
public sealed class MerchantWebhookDeliveryTests
{
    private const string Body = """{"id":"1"}""";
    private const string Signature = "t=1,v1=abc";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid EventId = Guid.NewGuid();

    [Fact]
    public async Task ANotification_ArrivesAsItWasSigned_WithItsId()
    {
        await using var site = await Site.StartAsync();
        await using var services = Services();

        var result = await SendAsync(services, new Uri(site.Url, "hooks?token=x"), onTheInternetOnly: false);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(("POST", "/hooks?token=x", "application/json; charset=utf-8", Body, Signature, EventId.ToString()), Assert.Single(site.Received));
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(204, null)]
    [InlineData(302, "HTTP_302")] // and the place it points to is not asked
    [InlineData(404, "HTTP_404")]
    [InlineData(500, "HTTP_500")]
    public async Task OnlyASuccess_CountsAsDelivered(int status, string? error)
    {
        await using var site = await Site.StartAsync(answer: context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.Location = "/elsewhere";
            return Task.CompletedTask;
        });
        await using var services = Services();

        var result = await SendAsync(services, site.Url, onTheInternetOnly: false);

        Assert.Equal((error is null, error), (result.Succeeded, result.Error));
        Assert.Single(site.Received);
    }

    [Fact]
    public async Task WhatAMerchantChose_IsNotCalled_WhenItIsOnTheGatewaysOwnNetwork()
    {
        await using var site = await Site.StartAsync();
        await using var services = Services();

        foreach (var host in new[] { "127.0.0.1", "localhost" })
        {
            var url = new UriBuilder(site.Url) { Host = host }.Uri;
            var result = await SendAsync(services, url, onTheInternetOnly: true);
            Assert.Equal((host, false, "ADDRESS_NOT_PUBLIC"), (host, result.Succeeded, result.Error));
        }

        Assert.Empty(site.Received);
        Assert.True((await SendAsync(services, site.Url, onTheInternetOnly: false)).Succeeded); // what is in the settings may be there
    }

    [Fact]
    public async Task WhereANotificationGoes_IsNotWrittenInTheLog()
    {
        await using var site = await Site.StartAsync();
        using var logs = new CapturedLogs();
        await using var services = Services(logs: logs);
        var url = new Uri(site.Url, "of-a-merchant");

        Assert.True((await SendAsync(services, url, onTheInternetOnly: false)).Succeeded);
        Assert.False((await SendAsync(services, url, onTheInternetOnly: true)).Succeeded);

        Assert.DoesNotContain(logs.Lines, line => line.Contains(url.AbsolutePath, StringComparison.Ordinal) || line.Contains(url.Authority, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheConnection_GoesToTheAddressesThatWereChecked_AndToNoOther()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // where 127.0.0.2 is not this machine until someone says so
        }

        await using var allowed = await Site.StartAsync("127.0.0.1");
        await using var notAllowed = await Site.StartAsync("127.0.0.2", allowed.Url.Port);
        var asked = new ConcurrentQueue<string>();
        using var handler = Handler(
            (name, _) =>
            {
                asked.Enqueue(name);
                return Task.FromResult(new[] { IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.1") });
            },
            address => address.Equals(IPAddress.Parse("127.0.0.1")));

        var result = await SendAsync(handler, new Uri($"http://shop.example.com:{allowed.Url.Port}/hooks"));

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(allowed.Received);
        Assert.Empty(notAllowed.Received);
        Assert.Equal("shop.example.com", Assert.Single(asked)); // once: another answer a moment later would change nothing
    }

    [Fact]
    public async Task ANameThatIsNobodys_IsAFailedConnection()
    {
        using var handler = Handler((_, _) => throw new SocketException((int)SocketError.HostNotFound), _ => true);

        Assert.Equal("CONNECTION_FAILED:NameResolutionError", (await SendAsync(handler, new Uri("http://shop.example.com/hooks"))).Error);
    }

    [Fact]
    public async Task ASiteNobodyAnswersAt_IsAFailedConnection()
    {
        Uri url;
        await using (var site = await Site.StartAsync())
        {
            url = site.Url;
        }

        using var handler = Handler((_, _) => Task.FromResult(new[] { IPAddress.Loopback }), _ => true);

        Assert.Equal("CONNECTION_FAILED:ConnectionError", (await SendAsync(handler, url)).Error);
    }

    [Fact]
    public async Task ASiteThatTakesTooLong_IsGivenUpOn()
    {
        await using var site = await Site.StartAsync(answer: context => Task.Delay(Timeout.Infinite, context.RequestAborted));
        await using var services = Services(timeoutSeconds: 1);

        Assert.Equal("TIMEOUT", (await SendAsync(services, site.Url, onTheInternetOnly: false)).Error);
    }

    [Fact]
    public async Task BothClients_WaitAsLong_FollowNoRedirects_AndKeepNoCookies_AndOneNeverUsesAProxy()
    {
        await using var services = Services(timeoutSeconds: 7);

        foreach (var client in new[] { HttpWebhookSender.ClientName, HttpWebhookSender.InternetOnlyClientName })
        {
            var primary = Primary(client);
            Assert.Equal((client, false, false), (client, primary.AllowAutoRedirect, primary.UseCookies));
            Assert.Equal(TimeSpan.FromSeconds(7), services.GetRequiredService<IHttpClientFactory>().CreateClient(client).Timeout);
        }

        Assert.True(Primary(HttpWebhookSender.ClientName).UseProxy);
        Assert.False(Primary(HttpWebhookSender.InternetOnlyClientName).UseProxy); // it would look the name up again, and go where that leads

        SocketsHttpHandler Primary(string client)
        {
            var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(client);
            while (handler is DelegatingHandler outer)
            {
                handler = outer.InnerHandler!;
            }

            return Assert.IsType<SocketsHttpHandler>(handler);
        }
    }

    private static SocketsHttpHandler Handler(Func<string, CancellationToken, Task<IPAddress[]>> lookUp, Func<IPAddress, bool> isPublic) =>
        new() { UseProxy = false, ConnectCallback = new InternetOnlyConnection(lookUp, isPublic).ConnectAsync };

    private static Task<WebhookDeliveryResult> SendAsync(HttpMessageHandler handler, Uri url) =>
        new HttpWebhookSender(new OneHandler(handler)).SendAsync(url, onTheInternetOnly: true, EventId, Body, Signature, None);

    private static Task<WebhookDeliveryResult> SendAsync(IServiceProvider services, Uri url, bool onTheInternetOnly) =>
        services.GetRequiredService<IWebhookSender>().SendAsync(url, onTheInternetOnly, EventId, Body, Signature, None);

    /// <summary>The sender as the gateway registers it.</summary>
    private static ServiceProvider Services(int timeoutSeconds = 10, CapturedLogs? logs = null)
    {
        var services = new ServiceCollection();
        if (logs is not null)
        {
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        }

        services.Configure<WebhookOptions>(options => options.SendTimeoutSeconds = timeoutSeconds);
        services.AddMerchantWebhookDelivery();
        return services.BuildServiceProvider();
    }

    private sealed class OneHandler(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>A merchant's web server on this machine, which notes what it is sent.</summary>
    private sealed class Site(WebApplication app, Uri url, ConcurrentQueue<(string, string, string?, string, string, string)> received) : IAsyncDisposable
    {
        public Uri Url => url;

        public IReadOnlyCollection<(string Method, string Path, string? ContentType, string Body, string Signature, string EventId)> Received => received;

        public static async Task<Site> StartAsync(string address = "127.0.0.1", int port = 0, Func<HttpContext, Task>? answer = null)
        {
            var received = new ConcurrentQueue<(string, string, string?, string, string, string)>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, $"http://{address}:{port}");
            var app = builder.Build();
            app.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                received.Enqueue((
                    context.Request.Method,
                    context.Request.Path + context.Request.QueryString,
                    context.Request.ContentType,
                    await reader.ReadToEndAsync(context.RequestAborted),
                    context.Request.Headers[HttpWebhookSender.SignatureHeader].ToString(),
                    context.Request.Headers[HttpWebhookSender.EventIdHeader].ToString()));
                await (answer?.Invoke(context) ?? Task.CompletedTask);
            });
            await app.StartAsync();
            return new Site(app, new Uri(app.Urls.Single()), received);
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
