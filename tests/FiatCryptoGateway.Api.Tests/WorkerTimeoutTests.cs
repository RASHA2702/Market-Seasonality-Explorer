using System.Diagnostics;
using FiatCryptoGateway.Api.Alerts;
using FiatCryptoGateway.Application.Alerts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// The background workers when a call gives up waiting. An HTTP client reports its own timeout as a cancelled call, so to a worker a
/// cancellation is its stop signal only when it really was told to stop: any other is a failed pass. A worker that takes one for the
/// other ends, and the host then stops the whole API, so every worker runs here in the real API, on its own timer.
/// </summary>
public sealed class WorkerTimeoutTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(nameof(OrderProcessingWorker), "An order-processing cycle failed; retrying on the next tick.")]
    [InlineData(nameof(PaymentProcessingWorker), "The payment sweep failed; retrying on the next tick.")]
    [InlineData(nameof(ReconciliationWorker), "A reconciliation check failed; retrying on the next tick.")]
    [InlineData(nameof(MerchantWebhookWorker), "A webhook delivery cycle failed; retrying on the next tick.")]
    [InlineData(nameof(AlertWorker), "An alert check or email failed; retrying on the next tick.")]
    public async Task ACallThatGivesUpWaiting_IsLoggedAsAFailure_AndTheNextPassStillRuns(string name, string failure)
    {
        using var logs = new CapturedLogs();
        using var host = Host(name, logs);
        var worker = Worker(host, name);
        var failures = () => logs.Entries.Where(entry => entry.Level >= LogLevel.Error).ToList();

        CallOf(name, host).Fail(() => new TaskCanceledException("The client gave up waiting.", new TimeoutException()));
        await UntilAsync(() => failures().Count >= 2 || worker.ExecuteTask!.IsCompleted); // the second one is the next pass

        Assert.False(worker.ExecuteTask!.IsCompleted, "The timeout ended the worker, and that stops the API.");
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        Assert.True(failures().Count >= 2);
        Assert.All(failures(), entry =>
        {
            Assert.Equal((LogLevel.Error, failure), (entry.Level, entry.Message));
            Assert.EndsWith(name, entry.Category, StringComparison.Ordinal);
            Assert.IsType<TaskCanceledException>(entry.Exception);
        });
    }

    [Theory]
    [InlineData(nameof(OrderProcessingWorker))]
    [InlineData(nameof(PaymentProcessingWorker))]
    [InlineData(nameof(ReconciliationWorker))]
    [InlineData(nameof(MerchantWebhookWorker))]
    [InlineData(nameof(AlertWorker))]
    public async Task AStopDuringACall_EndsTheWorker_AndIsNotLoggedAsAFailure(string name)
    {
        using var logs = new CapturedLogs();
        using var host = Host(name, logs);
        var worker = Worker(host, name);
        await CallOf(name, host).Hang().WaitAsync(Patience); // the worker is in the middle of a pass, waiting for an answer

        await host.Services.GetRequiredService<IHost>().StopAsync(); // what a stop signal does; it throws when a worker does not end

        Assert.True(worker.ExecuteTask!.IsCompleted);
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    private static BackgroundService Worker(WebApplicationFactory<Program> host, string name) =>
        host.Services.GetServices<IHostedService>().OfType<BackgroundService>().Single(worker => worker.GetType().Name == name);

    /// <summary>A call the worker makes on every pass, with nothing between the two that would catch its failure.</summary>
    private static (Action<Func<Exception>> Fail, Func<Task> Hang) CallOf(string worker, WebApplicationFactory<Program> host)
    {
        return worker switch
        {
            nameof(OrderProcessingWorker) => To<IOrderStore>(nameof(IOrderStore.FindByStatusAsync)),
            nameof(PaymentProcessingWorker) => To<IPaymentAttemptStore>(nameof(IPaymentAttemptStore.ListPendingExpiredAsync)),
            nameof(ReconciliationWorker) => To<IReconciliationStore>(nameof(IReconciliationStore.ListAsync)),
            nameof(MerchantWebhookWorker) => To<IOutbox>(nameof(IOutbox.ClaimDueAsync)),
            _ => To<IAlertSource>(nameof(IAlertSource.FindAsync)),
        };

        (Action<Func<Exception>> Fail, Func<Task> Hang) To<T>(string method)
            where T : class
        {
            var control = FaultyStores.ControlOf(host.Services.GetRequiredService<T>());
            return (error => control.Fail(method, error), () => control.Hang(method));
        }
    }

    private static async Task UntilAsync(Func<bool> reached)
    {
        var watch = Stopwatch.StartNew();
        while (!reached() && watch.Elapsed < Patience)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    /// <summary>The API with this worker on, and the others off: they use some of the same stores. Orders and payments share a switch.</summary>
    private WebApplicationFactory<Program> Host(string worker, CapturedLogs logs) =>
        factory.WithWebHostBuilder(builder =>
        {
            var (setting, on) = worker switch
            {
                nameof(ReconciliationWorker) => ("Gateway:Reconciliation:Enabled", "true"),
                nameof(MerchantWebhookWorker) => ("Gateway:Webhooks:Enabled", "true"),
                nameof(AlertWorker) => ("Gateway:Alerts:To", "ops@example.com"),
                _ => ("Gateway:Processing:Enabled", "true"),
            };
            builder.UseSetting(setting, on);
            builder.UseSetting("Gateway:Alerts:From", "gateway@example.com");
            builder.UseSetting("Gateway:Alerts:Smtp:Host", "127.0.0.1");
            builder.UseSetting("Gateway:Alerts:Smtp:Security", "None");
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(new QuickTimers());
                services.Intercept<IOrderStore>();
                services.Intercept<IPaymentAttemptStore>();
                services.Intercept<IReconciliationStore>();
                services.Intercept<IOutbox>();
                services.Intercept<IAlertSource>();
            });
        });

    /// <summary>A clock that stands still, with timers that tick every few milliseconds, however long the wait they are set to.</summary>
    private sealed class QuickTimers : TimeProvider
    {
        private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(20);

        public override DateTimeOffset GetUtcNow() => new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Tick, Tick);
    }
}
