using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api;

/// <summary>
/// Posts a signed notification. Redirects are not followed (a redirect counts as a failure), cookies are not
/// kept, and the client's request logging is removed so merchant URLs stay out of the logs. What a merchant chose
/// itself goes through a client of its own, which connects to the public internet and nowhere else.
/// </summary>
public sealed class HttpWebhookSender(IHttpClientFactory clients) : IWebhookSender
{
    public const string ClientName = "merchant-webhooks";
    public const string InternetOnlyClientName = "merchant-webhooks-internet-only";
    public const string SignatureHeader = "X-Gateway-Signature";
    public const string EventIdHeader = "X-Gateway-Event-Id";

    public async Task<WebhookDeliveryResult> SendAsync(
        Uri url, bool onTheInternetOnly, Guid eventId, string body, string signature, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(SignatureHeader, signature);
        request.Headers.Add(EventIdHeader, eventId.ToString());
        try
        {
            using var client = clients.CreateClient(onTheInternetOnly ? InternetOnlyClientName : ClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode
                ? WebhookDeliveryResult.Success
                : WebhookDeliveryResult.Failed($"HTTP_{(int)response.StatusCode}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WebhookDeliveryResult.Failed("TIMEOUT");
        }
        catch (HttpRequestException exception) when (exception.InnerException is AddressNotPublicException)
        {
            return WebhookDeliveryResult.Failed("ADDRESS_NOT_PUBLIC");
        }
        catch (HttpRequestException exception)
        {
            return WebhookDeliveryResult.Failed($"CONNECTION_FAILED:{exception.HttpRequestError}");
        }
    }
}

/// <summary>
/// Connects to a site only at addresses on the public internet. The name is looked up here and the connection goes to the very addresses
/// that were checked: a check beside the connection could be told one address, and the connection another.
/// </summary>
public sealed class InternetOnlyConnection(
    Func<string, CancellationToken, Task<IPAddress[]>> lookUp, Func<IPAddress, bool> isPublic)
{
    public static InternetOnlyConnection Standard { get; } = new(Dns.GetHostAddressesAsync, PublicAddresses.IsPublic);

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var allowed = (await lookUp(context.DnsEndPoint.Host, cancellationToken)).Where(isPublic).ToArray();
        if (allowed.Length == 0)
        {
            throw new AddressNotPublicException();
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public sealed class AddressNotPublicException : IOException
{
    public AddressNotPublicException()
        : this("The site has no address on the public internet.")
    {
    }

    public AddressNotPublicException(string message)
        : base(message)
    {
    }

    public AddressNotPublicException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Sends due merchant notifications every few seconds, draining full batches before it waits.</summary>
public sealed partial class MerchantWebhookWorker(
    MerchantWebhookDispatcher dispatcher,
    IOptions<WebhookOptions> options,
    TimeProvider time,
    ILogger<MerchantWebhookWorker> logger) : BackgroundService
{
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed cycle is logged and retried on the next tick; the worker must keep running.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.IntervalSeconds), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (await dispatcher.DispatchDueAsync(stoppingToken) >= settings.BatchSize)
                {
                }
            }
            catch (Exception exception) when (!exception.IsCancellationBy(stoppingToken))
            {
                LogCycleFailed(logger, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A webhook delivery cycle failed; retrying on the next tick.")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}

public static class MerchantWebhookDeliveryExtensions
{
    public static IServiceCollection AddMerchantWebhookDelivery(this IServiceCollection services)
    {
        services.AddSingleton<IWebhookSender, HttpWebhookSender>();
        AddClient(services, HttpWebhookSender.ClientName, () => new SocketsHttpHandler());

        // Never through a proxy: the proxy would look the name up again, and connect to whatever it finds.
        AddClient(services, HttpWebhookSender.InternetOnlyClientName, () => new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = InternetOnlyConnection.Standard.ConnectAsync,
        });
        services.AddHostedService<MerchantWebhookWorker>();
        return services;
    }

    private static void AddClient(IServiceCollection services, string name, Func<SocketsHttpHandler> handler) =>
        services.AddHttpClient(name, (provider, client) =>
                client.Timeout = TimeSpan.FromSeconds(provider.GetRequiredService<IOptions<WebhookOptions>>().Value.SendTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var primary = handler();
                primary.AllowAutoRedirect = false;
                primary.UseCookies = false;
                primary.AutomaticDecompression = DecompressionMethods.None;
                return primary;
            })
            .RemoveAllLoggers();
}
