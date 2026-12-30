using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api;

/// <summary>
/// Periodically finishes what a crash or an outage left half done in the payment processor: ends attempts that ran out
/// of time, captures payments the network approved, records captured payments on their orders, sends merchants'
/// refunds the network could not take at first, closes the card disputes whose deadline passed without an answer (the
/// card network counts those as lost), and brings to an end what people began to add to their wallets with a card, and what
/// they sent back to one. Every step it calls is safe to repeat, so overlapping with a customer's or a merchant's own
/// request, or with another instance, is harmless. Each step stands alone: one that fails is logged and the others still
/// run, so a stuck refund can never keep a dispute from being closed on time.
/// </summary>
public sealed partial class PaymentProcessingWorker(
    PaymentProcessor processor,
    MerchantRefundService refunds,
    CardDisputeService disputes,
    TopUpService topUps,
    SendBackService sendBacks,
    IOptions<ProcessingOptions> options,
    IOptions<ProcessorOptions> processorOptions,
    TimeProvider time,
    ILogger<PaymentProcessingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.IntervalSeconds)), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunCycleAsync(stoppingToken);
        }
    }

    /// <summary>
    /// One pass of every sweep: the payments, then the merchants' refunds, then the disputes past their deadline, then the money
    /// on its way into wallets and out of them. It does not throw when a sweep fails (the failure is logged and the next pass
    /// tries again), only when it is cancelled.
    /// </summary>
    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        await RunStepAsync("payment sweep", async () =>
        {
            var result = await processor.SweepAsync(cancellationToken);
            if (result.Total > 0)
            {
                LogSwept(logger, result.Expired, result.Captured, result.Recorded, result.Lapsed, result.Credits, result.Failed);
            }
        }, cancellationToken);

        await RunStepAsync("refund sweep", async () =>
        {
            var refunded = await refunds.SendPendingAsync(cancellationToken);
            if (refunded.Refunded + refunded.StillPending > 0)
            {
                LogRefundsSwept(logger, refunded.Refunded, refunded.StillPending);
            }
        }, cancellationToken);

        // Each dispute it closes is logged by the dispute service itself.
        await RunStepAsync(
            "dispute deadline sweep",
            () => disputes.CloseExpiredAsync(processorOptions.Value.SweepBatchSize, cancellationToken),
            cancellationToken);

        await RunStepAsync("top-up sweep", async () =>
        {
            var finished = await topUps.SweepAsync(cancellationToken);
            if (finished.Total > 0)
            {
                LogTopUpsSwept(logger, finished.Added, finished.Ended, finished.Returned, finished.Failed);
            }
        }, cancellationToken);

        await RunStepAsync("send-back sweep", async () =>
        {
            var sent = await sendBacks.SweepAsync(cancellationToken);
            if (sent.Total > 0)
            {
                LogSendBacksSwept(logger, sent.Returned, sent.Failed);
            }
        }, cancellationToken);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed sweep is logged and retried on the next tick; the worker must keep running, and the other sweeps still run.")]
    private async Task RunStepAsync(string step, Func<Task> sweep, CancellationToken cancellationToken)
    {
        try
        {
            await sweep();
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogStepFailed(logger, step, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Payment sweep: {Expired} attempts ended, {Captured} payments captured, {Recorded} recorded on their orders, {Lapsed} approvals given up, {Credits} bank credit steps taken, {Failed} failed.")]
    private static partial void LogSwept(ILogger logger, int expired, int captured, int recorded, int lapsed, int credits, int failed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund sweep: {Refunded} refunds returned to customers, {StillPending} still waiting for the payment network.")]
    private static partial void LogRefundsSwept(ILogger logger, int refunded, int stillPending);

    [LoggerMessage(Level = LogLevel.Information, Message = "Top-up sweep: {Added} put into wallets, {Ended} ended with nothing taken, {Returned} given back to cards, {Failed} to try again.")]
    private static partial void LogTopUpsSwept(ILogger logger, int added, int ended, int returned, int failed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Send-back sweep: {Returned} given back to cards, {Failed} to try again.")]
    private static partial void LogSendBacksSwept(ILogger logger, int returned, int failed);

    [LoggerMessage(Level = LogLevel.Error, Message = "The {Step} failed; retrying on the next tick.")]
    private static partial void LogStepFailed(ILogger logger, string step, Exception exception);
}
