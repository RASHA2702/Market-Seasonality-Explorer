using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static FiatCryptoGateway.Api.Tests.DisputeFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// What the gateway's payment worker does on every pass: sweeps the payments, sends the refunds the card network could not
/// take at first, closes the card disputes whose deadline passed without an answer, and finishes what people began to add to
/// their wallets or to send back out of them. A dispute the merchant never answered is lost on the network's clock, so the
/// gateway has to close it on time even when another sweep is failing.
/// </summary>
public sealed class PaymentSweepTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task APass_ClosesTheDisputesWhoseDeadlinePassedUnanswered_AndNoOthers_AndAnotherPassChangesNothing()
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs);
        using var merchant = Merchant(host);
        var unanswered = await OpenedDisputeAsync(host, merchant); // due 1 December at 12:00
        var answered = await OpenedDisputeAsync(host, merchant); // due then too, but the merchant answers it
        using (var answer = await AnswerAsync(merchant, answered.DisputeId, """{ "text": "Delivered on 12 February." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        clock.Advance(TimeSpan.FromDays(3));
        var withTimeLeft = await OpenedDisputeAsync(host, merchant); // due 4 December
        clock.Advance(TimeSpan.FromDays(4) + TimeSpan.FromHours(1)); // 1 December, 13:00: an hour past the first two deadlines

        await Worker(host).RunCycleAsync(CancellationToken.None);

        Assert.Equal(("Lost", "DEADLINE_PASSED"), await StateAsync(merchant, unanswered.DisputeId));
        Assert.Equal(("UnderReview", "EVIDENCE_SUBMITTED"), await StateAsync(merchant, answered.DisputeId));
        Assert.Equal(("Open", "DISPUTE_OPENED"), await StateAsync(merchant, withTimeLeft.DisputeId));
        var lost = await ReadDisputeAsync(merchant, unanswered.DisputeId);

        await Worker(host).RunCycleAsync(CancellationToken.None);

        Assert.Equal(lost, await ReadDisputeAsync(merchant, unanswered.DisputeId));
        Assert.Equal(("UnderReview", "EVIDENCE_SUBMITTED"), await StateAsync(merchant, answered.DisputeId));
        Assert.Equal(("Open", "DISPUTE_OPENED"), await StateAsync(merchant, withTimeLeft.DisputeId));
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task APass_ClosesNoMoreDisputesThanTheSweepBatch_TheOneWithTheOldestDeadlineFirst_AndTheNextPassTheRest()
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs, batchSize: "2");
        using var merchant = Merchant(host);
        var first = await OpenedDisputeAsync(host, merchant);
        clock.Advance(TimeSpan.FromHours(1));
        var second = await OpenedDisputeAsync(host, merchant);
        clock.Advance(TimeSpan.FromHours(1));
        var third = await OpenedDisputeAsync(host, merchant);
        clock.Advance(TimeSpan.FromDays(8)); // all three are past their deadlines

        await Worker(host).RunCycleAsync(CancellationToken.None);

        Assert.Equal(
            new[] { "Lost", "Lost", "Open" },
            new[] { (await StateAsync(merchant, first.DisputeId)).Status, (await StateAsync(merchant, second.DisputeId)).Status, (await StateAsync(merchant, third.DisputeId)).Status });

        await Worker(host).RunCycleAsync(CancellationToken.None);

        Assert.Equal(("Lost", "DEADLINE_PASSED"), await StateAsync(merchant, third.DisputeId));
    }

    [Theory]
    [InlineData("payment sweep", typeof(InvalidOperationException))]
    [InlineData("refund sweep", typeof(InvalidOperationException))]
    [InlineData("dispute deadline sweep", typeof(InvalidOperationException))]
    [InlineData("top-up sweep", typeof(InvalidOperationException))]
    [InlineData("send-back sweep", typeof(InvalidOperationException))]
    [InlineData("payment sweep", typeof(TaskCanceledException))] // how an HTTP client reports its own timeout: nobody cancelled the pass
    [InlineData("refund sweep", typeof(TaskCanceledException))]
    [InlineData("dispute deadline sweep", typeof(TaskCanceledException))]
    [InlineData("top-up sweep", typeof(TaskCanceledException))]
    [InlineData("send-back sweep", typeof(TaskCanceledException))]
    public async Task ASweepThatFails_IsLoggedAsAnError_AndTheOtherSweepsStillRun_AndItIsTriedAgainOnTheNextPass(string failing, Type error)
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs);
        using var merchant = Merchant(host);
        var dispute = await OpenedDisputeAsync(host, merchant);
        clock.Advance(TimeSpan.FromDays(8)); // past its deadline
        var attempts = FaultyStores.ControlOf(host.Services.GetRequiredService<IPaymentAttemptStore>());
        var refunds = FaultyStores.ControlOf(host.Services.GetRequiredService<IMerchantRefundStore>());
        var disputes = FaultyStores.ControlOf(host.Services.GetRequiredService<ICardDisputeStore>());
        var topUps = FaultyStores.ControlOf(host.Services.GetRequiredService<ITopUpStore>());
        var sendBacks = FaultyStores.ControlOf(host.Services.GetRequiredService<ISendBackStore>());
        const string PaymentSweepCall = nameof(IPaymentAttemptStore.ListPendingExpiredAsync);
        const string RefundSweepCall = nameof(IMerchantRefundStore.ListPendingAsync);
        const string DisputeSweepCall = nameof(ICardDisputeStore.ListOpenPastDeadlineAsync);
        const string TopUpSweepCall = nameof(ITopUpStore.ListUnfinishedAsync);
        const string SendBackSweepCall = nameof(ISendBackStore.ListUnfinishedAsync);
        (int Payments, int Refunds, int Disputes, int TopUps, int SendBacks) Asked() =>
            (attempts.CountOf(PaymentSweepCall), refunds.CountOf(RefundSweepCall), disputes.CountOf(DisputeSweepCall), topUps.CountOf(TopUpSweepCall),
                sendBacks.CountOf(SendBackSweepCall));
        Exception Failure() => (Exception)Activator.CreateInstance(error)!;
        Action arm = failing switch
        {
            "payment sweep" => () => attempts.Fail(PaymentSweepCall, Failure),
            "refund sweep" => () => refunds.Fail(RefundSweepCall, Failure),
            "top-up sweep" => () => topUps.Fail(TopUpSweepCall, Failure),
            "send-back sweep" => () => sendBacks.Fail(SendBackSweepCall, Failure),
            _ => () => disputes.Fail(DisputeSweepCall, Failure),
        };
        Action mend = failing switch
        {
            "payment sweep" => () => attempts.Mend(PaymentSweepCall),
            "refund sweep" => () => refunds.Mend(RefundSweepCall),
            "top-up sweep" => () => topUps.Mend(TopUpSweepCall),
            "send-back sweep" => () => sendBacks.Mend(SendBackSweepCall),
            _ => () => disputes.Mend(DisputeSweepCall),
        };
        var before = Asked();
        arm();

        await Worker(host).RunCycleAsync(CancellationToken.None); // does not throw

        var after = Asked();
        Assert.Equal( // every sweep was tried
            (1, 1, 1, 1, 1),
            (after.Payments - before.Payments, after.Refunds - before.Refunds, after.Disputes - before.Disputes, after.TopUps - before.TopUps,
                after.SendBacks - before.SendBacks));
        var failures = logs.Entries.Where(entry => entry.Level == LogLevel.Error && entry.Category.EndsWith(nameof(PaymentProcessingWorker), StringComparison.Ordinal)).ToList();
        Assert.Equal([$"The {failing} failed; retrying on the next tick."], failures.Select(entry => entry.Message));
        Assert.All(failures, entry => Assert.IsType(error, entry.Exception));
        Assert.Equal(failing == "dispute deadline sweep" ? "Open" : "Lost", (await StateAsync(merchant, dispute.DisputeId)).Status);

        mend();
        await Worker(host).RunCycleAsync(CancellationToken.None);

        Assert.Equal(("Lost", "DEADLINE_PASSED"), await StateAsync(merchant, dispute.DisputeId));
        Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Error); // nothing more went wrong
    }

    [Theory]
    [InlineData("payment sweep", 1, 0, 0, 0, 0)]
    [InlineData("refund sweep", 1, 1, 0, 0, 0)]
    [InlineData("dispute deadline sweep", 1, 1, 1, 0, 0)]
    [InlineData("top-up sweep", 1, 1, 1, 1, 0)]
    [InlineData("send-back sweep", 1, 1, 1, 1, 1)]
    public async Task APassThatIsCancelled_StopsThere_WithoutCallingItAFailure_AndTheSweepsAfterItAreNotTried(
        string underWay, int paymentSweeps, int refundSweeps, int disputeSweeps, int topUpSweeps, int sendBackSweeps)
    {
        using var logs = new CapturedLogs();
        using var host = Host(new ManualTimeProvider(Start), logs);
        var attempts = FaultyStores.ControlOf(host.Services.GetRequiredService<IPaymentAttemptStore>());
        var refunds = FaultyStores.ControlOf(host.Services.GetRequiredService<IMerchantRefundStore>());
        var disputes = FaultyStores.ControlOf(host.Services.GetRequiredService<ICardDisputeStore>());
        var topUps = FaultyStores.ControlOf(host.Services.GetRequiredService<ITopUpStore>());
        var sendBacks = FaultyStores.ControlOf(host.Services.GetRequiredService<ISendBackStore>());
        var waiting = underWay switch
        {
            "payment sweep" => attempts.Hang(nameof(IPaymentAttemptStore.ListPendingExpiredAsync)),
            "refund sweep" => refunds.Hang(nameof(IMerchantRefundStore.ListPendingAsync)),
            "top-up sweep" => topUps.Hang(nameof(ITopUpStore.ListUnfinishedAsync)),
            "send-back sweep" => sendBacks.Hang(nameof(ISendBackStore.ListUnfinishedAsync)),
            _ => disputes.Hang(nameof(ICardDisputeStore.ListOpenPastDeadlineAsync)),
        };
        using var stop = new CancellationTokenSource();
        var pass = Worker(host).RunCycleAsync(stop.Token);
        await waiting.WaitAsync(TimeSpan.FromSeconds(30)); // the sweep has begun, and waits for an answer

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
        Assert.Equal(
            (paymentSweeps, refundSweeps, disputeSweeps, topUpSweeps, sendBackSweeps),
            (attempts.CountOf(nameof(IPaymentAttemptStore.ListPendingExpiredAsync)),
                refunds.CountOf(nameof(IMerchantRefundStore.ListPendingAsync)),
                disputes.CountOf(nameof(ICardDisputeStore.ListOpenPastDeadlineAsync)),
                topUps.CountOf(nameof(ITopUpStore.ListUnfinishedAsync)),
                sendBacks.CountOf(nameof(ISendBackStore.ListUnfinishedAsync))));
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AWorkerThatIsOn_RunsThePassesOnItsOwnTimer_SoADisputeLeftUnansweredIsClosedWithoutAnyoneAsking()
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs);
        using var merchant = Merchant(host);
        var dispute = await OpenedDisputeAsync(host, merchant);
        clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        var worker = Worker(host, new ProcessingOptions { Enabled = true, IntervalSeconds = 1 });

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var watch = Stopwatch.StartNew();
            var state = await StateAsync(merchant, dispute.DisputeId);
            while (state.Status != "Lost" && watch.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                state = await StateAsync(merchant, dispute.DisputeId);
            }

            Assert.Equal(("Lost", "DEADLINE_PASSED"), state);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task APassThatOnlyTookStepsOnTheBanksMoney_SaysHowManyAndThatNothingFailed()
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs);
        var rupees = host.Services.GetRequiredService<AssetCatalog>().Get(AssetId.Fiat("INR"));
        host.Services.GetRequiredService<SandboxBankTransferRail>().Send("9200999999999999", new Money(300m, rupees), TransferNetwork.Imps, null); // an account that is none of ours

        await Worker(host).RunCycleAsync(CancellationToken.None);

        var swept = Assert.Single(logs.Entries, entry => entry.Message.StartsWith("Payment sweep:", StringComparison.Ordinal));
        Assert.Equal(
            "Payment sweep: 0 attempts ended, 0 payments captured, 0 recorded on their orders, 0 approvals given up, 3 bank credit steps taken, 0 failed.",
            swept.Message); // kept, held, and sent back
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task APass_EndsWhatNobodyGaveTheBanksCodeFor_AndSaysSoOnce()
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs);
        using var app = host.ClientWith((await host.SignUpAndBeApprovedAsync(WalletFlows.NewEmail())).Token);
        using var offering = await app.PostAsJsonAsync(At("/v1/wallet/top-ups"), new { amount = "5000", currency = "EUR" });
        var path = $"/v1/wallet/top-ups/{(await offering.Content.ReadFromJsonAsync<WalletTopUpResponse>())!.TopUpId}";
        using var paying = await app.PostAsJsonAsync(At(path + "/card"), new WalletCardRequest("4000002760003184", 12, 2029, "123"));
        Assert.Equal("AwaitingCode", (await paying.Content.ReadFromJsonAsync<WalletTopUpResponse>())!.Status);
        await Worker(host).RunCycleAsync(CancellationToken.None);
        Assert.DoesNotContain(logs.Entries, entry => entry.Message.StartsWith("Top-up sweep:", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromMinutes(10));
        await Worker(host).RunCycleAsync(CancellationToken.None);
        await Worker(host).RunCycleAsync(CancellationToken.None);

        var ended = (await app.GetFromJsonAsync<WalletTopUpResponse>(At(path)))!;
        Assert.Equal(("NotTaken", "TIMED_OUT"), (ended.Status, ended.Reason!.Code));
        Assert.Equal(
            "Top-up sweep: 0 put into wallets, 1 ended with nothing taken, 0 given back to cards, 0 to try again.",
            Assert.Single(logs.Entries, entry => entry.Message.StartsWith("Top-up sweep:", StringComparison.Ordinal)).Message);
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);

        static Uri At(string path) => new(path, UriKind.Relative);
    }

    [Fact]
    public async Task APass_BringsWhatDidNotGetThereAtFirstBackToTheCard_AndSaysSoOnce()
    {
        var clock = new ManualTimeProvider(Start);
        using var logs = new CapturedLogs();
        using var host = Host(clock, logs);
        using var app = host.ClientWith((await host.SignUpAndBeApprovedAsync(WalletFlows.NewEmail())).Token);
        await WalletFlows.AddByCardAsync(app, "4000008260000000", "GBP", "5000");
        using var offering = await app.PostAsync(WalletFlows.At("/v1/wallet/send-backs"), content: null);
        var path = $"/v1/wallet/send-backs/{(await offering.Content.ReadFromJsonAsync<WalletSendBackResponse>())!.OfferId}";
        var store = FaultyStores.ControlOf(host.Services.GetRequiredService<ISendBackStore>());
        store.Fail(nameof(ISendBackStore.SaveReturnedAsync), () => new InvalidOperationException("The database is not there."));

        // The person agreed, and the money has left their wallet. They are told that it is on its way, not that something failed.
        using var agreeing = await app.PostAsync(WalletFlows.At(path + "/confirm"), content: null);
        Assert.Equal((HttpStatusCode.OK, "Returning"), (agreeing.StatusCode, (await agreeing.Content.ReadFromJsonAsync<WalletSendBackResponse>())!.Status));
        clock.Advance(TimeSpan.FromMinutes(10));
        await Worker(host).RunCycleAsync(CancellationToken.None);
        Assert.Equal("Send-back sweep: 0 given back to cards, 1 to try again.", Swept()[^1]);

        store.Mend(nameof(ISendBackStore.SaveReturnedAsync));
        await Worker(host).RunCycleAsync(CancellationToken.None);
        await Worker(host).RunCycleAsync(CancellationToken.None);

        Assert.Equal("Returned", (await app.GetFromJsonAsync<WalletSendBackResponse>(WalletFlows.At(path)))!.Status);
        Assert.Equal(
            ["Send-back sweep: 0 given back to cards, 1 to try again.", "Send-back sweep: 1 given back to cards, 0 to try again."], Swept());
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Error);

        List<string> Swept() =>
            [.. logs.Entries.Select(entry => entry.Message).Where(message => message.StartsWith("Send-back sweep:", StringComparison.Ordinal))];
    }

    [Fact]
    public async Task AWorkerThatIsOff_ReturnsAtOnce_AndOneThatIsOn_KeepsRunningUntilItIsStopped()
    {
        using var logs = new CapturedLogs();
        using var host = Host(new ManualTimeProvider(Start), logs);
        var off = Worker(host, new ProcessingOptions { Enabled = false });
        var on = Worker(host, new ProcessingOptions { Enabled = true, IntervalSeconds = 1 });

        await off.StartAsync(CancellationToken.None);
        await on.StartAsync(CancellationToken.None);

        await off.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)); // it may start on another thread, but it ends without looping
        Assert.True(off.ExecuteTask.IsCompletedSuccessfully);
        Assert.False(on.ExecuteTask!.IsCompleted);
        await on.StopAsync(CancellationToken.None);
        Assert.True(on.ExecuteTask.IsCompleted);
    }

    private static async Task<(string Status, string Cause)> StateAsync(HttpClient merchant, Guid disputeId)
    {
        var dispute = await ReadDisputeAsync(merchant, disputeId);
        return (dispute.Status, dispute.Cause);
    }

    private static async Task<DisputeResponse> ReadDisputeAsync(HttpClient merchant, Guid disputeId) =>
        (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{disputeId}", UriKind.Relative)))!;

    /// <summary>The worker the host registered, or, given settings, one made from the host's services with those settings.</summary>
    private static PaymentProcessingWorker Worker(WebApplicationFactory<Program> host, ProcessingOptions? processing = null) =>
        processing is null
            ? host.Services.GetServices<IHostedService>().OfType<PaymentProcessingWorker>().Single()
            : new PaymentProcessingWorker(
                host.Services.GetRequiredService<PaymentProcessor>(),
                host.Services.GetRequiredService<MerchantRefundService>(),
                host.Services.GetRequiredService<CardDisputeService>(),
                host.Services.GetRequiredService<TopUpService>(),
                host.Services.GetRequiredService<SendBackService>(),
                Options.Create(processing),
                host.Services.GetRequiredService<IOptions<ProcessorOptions>>(),
                host.Services.GetRequiredService<TimeProvider>(),
                NullLogger<PaymentProcessingWorker>.Instance);

    private WebApplicationFactory<Program> Host(ManualTimeProvider clock, CapturedLogs logs, string? batchSize = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Fiat:Provider", "Processor");
            if (batchSize is not null)
            {
                builder.UseSetting("Gateway:Processor:SweepBatchSize", batchSize);
            }

            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.Intercept<IPaymentAttemptStore>();
                services.Intercept<IMerchantRefundStore>();
                services.Intercept<ICardDisputeStore>();
                services.Intercept<ITopUpStore>();
                services.Intercept<ISendBackStore>();
            });
        });

    private static HttpClient Merchant(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GatewayApiFactory.ClientAKey);
        return client;
    }
}
