using System.Collections.Concurrent;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Tests;

/// <summary>Everything the processor logged, kept so a test can check that nothing a customer typed was written down.</summary>
public sealed class LogSink
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    public void Add(string line) => _lines.Enqueue(line);
}

public sealed class CapturingLogger<T>(LogSink sink) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        sink.Add($"{logLevel}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>
/// Watches the order locks of one test, which runs one thing at a time. It records which locks are held, and every time
/// an order's own lock is taken while that order's payment lock is held, or the other way round: two flows doing that in
/// opposite orders is how two locks deadlock.
/// </summary>
public sealed class LockWatch(IOrderLocks inner) : IOrderLocks
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, int> _held = [];
    private readonly Dictionary<Guid, int> _acquired = [];
    private readonly List<string> _nested = [];

    /// <summary>Each time an order's lock and its payment lock were held together.</summary>
    public IReadOnlyList<string> Nested
    {
        get
        {
            lock (_gate)
            {
                return [.. _nested];
            }
        }
    }

    public bool IsHeld(Guid key)
    {
        lock (_gate)
        {
            return _held.GetValueOrDefault(key) > 0;
        }
    }

    public int Acquisitions(Guid key)
    {
        lock (_gate)
        {
            return _acquired.GetValueOrDefault(key);
        }
    }

    public async Task<IAsyncDisposable> AcquireAsync(Guid orderId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var heldKeys = _held.Where(pair => pair.Value > 0).Select(pair => pair.Key).ToList();
            if (heldKeys.Contains(OrderLockKeys.Payment(orderId)) || heldKeys.Any(key => OrderLockKeys.Payment(key) == orderId))
            {
                _nested.Add($"Lock {orderId:N} was taken while the order's other lock was held.");
            }
        }

        var lease = await inner.AcquireAsync(orderId, cancellationToken);
        lock (_gate)
        {
            _held[orderId] = _held.GetValueOrDefault(orderId) + 1;
            _acquired[orderId] = _acquired.GetValueOrDefault(orderId) + 1;
        }

        return new Lease(this, lease, orderId);
    }

    private sealed class Lease(LockWatch watch, IAsyncDisposable inner, Guid key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            lock (watch._gate)
            {
                watch._held[key]--;
            }

            await inner.DisposeAsync();
        }
    }
}

/// <summary>The processor's records with a save that can be made to fail once, as a database outage would.</summary>
public sealed class FlakyAttemptStore(IPaymentAttemptStore inner) : IPaymentAttemptStore
{
    /// <summary>The next save of an attempt this matches fails, and then this is cleared.</summary>
    public Func<PaymentAttempt, bool>? FailNextSaveWhen { get; set; }

    public Task AddAsync(PaymentAttempt attempt, CancellationToken cancellationToken) => inner.AddAsync(attempt, cancellationToken);

    public Task SaveAsync(PaymentAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (FailNextSaveWhen is { } fails && fails(attempt))
        {
            FailNextSaveWhen = null;
            throw new TimeoutException("The database did not answer.");
        }

        return inner.SaveAsync(attempt, cancellationToken);
    }

    public Task<PaymentAttempt?> FindAsync(Guid attemptId, CancellationToken cancellationToken) => inner.FindAsync(attemptId, cancellationToken);

    public Task<IReadOnlyList<PaymentAttempt>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) => inner.ListForOrderAsync(orderId, cancellationToken);

    public Task<PaymentAttempt?> FindCapturedForOrderAsync(Guid orderId, CancellationToken cancellationToken) => inner.FindCapturedForOrderAsync(orderId, cancellationToken);

    public Task<PaymentAttempt?> FindBankTransferByAccountAsync(string accountNumber, CancellationToken cancellationToken) =>
        inner.FindBankTransferByAccountAsync(accountNumber, cancellationToken);

    public Task<IReadOnlyList<PaymentAttempt>> ListCapturedByRailReferenceAsync(PaymentMethod method, string railReference, CancellationToken cancellationToken) =>
        inner.ListCapturedByRailReferenceAsync(method, railReference, cancellationToken);

    public Task<IReadOnlyList<PaymentAttempt>> ListCapturedNotRecordedAsync(int limit, CancellationToken cancellationToken) =>
        inner.ListCapturedNotRecordedAsync(limit, cancellationToken);

    public Task<IReadOnlyList<PaymentAttempt>> ListStuckAuthorizedAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken) =>
        inner.ListStuckAuthorizedAsync(cutoff, limit, cancellationToken);

    public Task<IReadOnlyList<PaymentAttempt>> ListLapsedAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken) =>
        inner.ListLapsedAsync(since, limit, cancellationToken);

    public Task<InstrumentActivity> GetInstrumentActivityAsync(PaymentMethod method, string instrumentLabel, DateTimeOffset since, CancellationToken cancellationToken) =>
        inner.GetInstrumentActivityAsync(method, instrumentLabel, since, cancellationToken);

    public Task<int> CountDeclinesAsync(PaymentMethod method, string instrumentLabel, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken) =>
        inner.CountDeclinesAsync(method, instrumentLabel, since, until, cancellationToken);

    /// <summary>
    /// Called after the processor has read what a merchant has been doing and before it acts on it, so a test can make two
    /// payments overlap: both read the same day before either has saved its attempt.
    /// </summary>
    public Func<Task>? OnMerchantActivity { get; set; }

    public async Task<MerchantActivity> GetMerchantActivityAsync(
        string clientId, AssetId amountAsset, DateTimeOffset triesSince, DateTimeOffset volumeSince, CancellationToken cancellationToken)
    {
        var activity = await inner.GetMerchantActivityAsync(clientId, amountAsset, triesSince, volumeSince, cancellationToken);
        if (OnMerchantActivity is { } hook)
        {
            await hook();
        }

        return activity;
    }

    public Task<IReadOnlyList<PaymentAttempt>> ListPendingExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
        inner.ListPendingExpiredAsync(now, limit, cancellationToken);

    public Task<IReadOnlyList<PaymentAttempt>> ListSettledBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        inner.ListSettledBetweenAsync(windowStart, windowEnd, cancellationToken);
}

/// <summary>The exchange, which can be made to fail, and which tells a test when the order flow reaches it.</summary>
public sealed class ProbingLiquidity(ILiquidityProvider inner) : ILiquidityProvider
{
    /// <summary>How many of the next purchases fail, with <see cref="Failure"/>.</summary>
    public int FailBuys { get; set; }

    /// <summary>What a failing purchase throws: a network error, unless a test sets another.</summary>
    public Func<Exception> Failure { get; set; } = () => new HttpRequestException("The exchange did not answer.");

    /// <summary>Called as the order flow reaches the exchange.</summary>
    public Action<PaymentOrder>? OnBuy { get; set; }

    public string Name => inner.Name;

    public Task<LiquidityExecution> BuyAsync(PaymentOrder order, CancellationToken cancellationToken)
    {
        OnBuy?.Invoke(order);
        if (FailBuys > 0)
        {
            FailBuys--;
            throw Failure();
        }

        return inner.BuyAsync(order, cancellationToken);
    }
}

/// <summary>A payment rail that can be made to fail when capturing, tells a test when it is asked, and counts captures.</summary>
public sealed class FlakyRail(IPaymentRail inner) : IPaymentRail
{
    private int _captureCalls;
    private int _refundCalls;

    /// <summary>How many of the next captures fail, with <see cref="Failure"/>.</summary>
    public int FailCaptures { get; set; }

    /// <summary>How many of the next refunds fail, with <see cref="Failure"/>.</summary>
    public int FailRefunds { get; set; }

    /// <summary>What a failing call throws: a network error, unless a test sets another.</summary>
    public Func<Exception> Failure { get; set; } = () => new HttpRequestException("The payment network did not answer.");

    /// <summary>Called as the processor asks the network to start a payment.</summary>
    public Action? OnStart { get; set; }

    /// <summary>
    /// Makes the network slow to answer a start: the payment stays registered but unanswered for as long as this takes, which
    /// is what a real network does, and what lets a test put a second payment in that gap.
    /// </summary>
    public Func<Task>? BeforeStartAnswers { get; set; }

    /// <summary>Called as the processor asks the network to capture a payment.</summary>
    public Action? OnCapture { get; set; }

    public int CaptureCalls => Volatile.Read(ref _captureCalls);

    public int RefundCalls => Volatile.Read(ref _refundCalls);

    public string Name => inner.Name;

    public PaymentMethod Method => inner.Method;

    public bool IsSandbox => inner.IsSandbox;

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now) => inner.Check(input, now);

    public async Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken)
    {
        OnStart?.Invoke();
        if (BeforeStartAnswers is { } wait)
        {
            await wait();
        }

        return await inner.StartAsync(request, cancellationToken);
    }

    public Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken) =>
        inner.CompleteAuthenticationAsync(railReference, response, cancellationToken);

    public Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _captureCalls);
        OnCapture?.Invoke();
        if (FailCaptures > 0)
        {
            FailCaptures--;
            throw Failure();
        }

        return inner.CaptureAsync(railReference, amount, cancellationToken);
    }

    public Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _refundCalls);
        if (FailRefunds > 0)
        {
            FailRefunds--;
            throw Failure();
        }

        return inner.RefundAsync(railReference, amount, idempotencyKey, cancellationToken);
    }
}

/// <summary>
/// The store of bank credits, which can fail on demand, answer a conflict as if another sweep had changed the credit, and let a test
/// act between the moment the sweep lists credits and the moment it reads each one again, as a second sweep would.
/// </summary>
public sealed class FlakyBankCreditStore(IBankCreditStore inner) : IBankCreditStore
{
    public Task<BankCredit?> FindLatestHeldForOrderAsync(Guid orderId, CancellationToken cancellationToken) => inner.FindLatestHeldForOrderAsync(orderId, cancellationToken);

    /// <summary>How many of the next attempts to keep a credit fail, with <see cref="Failure"/>.</summary>
    public int FailAdds { get; set; }

    /// <summary>How many of the next lists of credits fail, with <see cref="Failure"/>.</summary>
    public int FailLists { get; set; }

    /// <summary>The next save of a credit this matches fails, with <see cref="Failure"/>, and then this is cleared.</summary>
    public Func<BankCredit, bool>? FailNextSaveWhen { get; set; }

    /// <summary>What a failing call throws: the database not answering, unless a test sets another.</summary>
    public Func<Exception> Failure { get; set; } = () => new TimeoutException("The database did not answer.");

    /// <summary>The next save of a credit this matches is refused as a change made since it was read, and then this is cleared.</summary>
    public Func<BankCredit, bool>? ConflictNextSaveWhen { get; set; }

    /// <summary>Runs after a list of credits with that status was read, before the sweep looks at any of them.</summary>
    public Func<BankCreditStatus, IReadOnlyList<BankCredit>, Task>? AfterList { get; set; }

    public Task<BankCreditAdded> AddIfNewAsync(BankCredit credit, CancellationToken cancellationToken)
    {
        if (FailAdds > 0)
        {
            FailAdds--;
            throw Failure();
        }

        return inner.AddIfNewAsync(credit, cancellationToken);
    }

    public Task SaveAsync(BankCredit credit, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credit);
        if (FailNextSaveWhen is { } fails && fails(credit))
        {
            FailNextSaveWhen = null;
            throw Failure();
        }

        if (ConflictNextSaveWhen is { } conflicts && conflicts(credit))
        {
            ConflictNextSaveWhen = null;
            throw new BankCreditConcurrencyException();
        }

        return inner.SaveAsync(credit, journalEntries, cancellationToken);
    }

    public Task<BankCredit?> FindAsync(Guid creditId, CancellationToken cancellationToken) => inner.FindAsync(creditId, cancellationToken);

    public Task<BankCredit?> FindByBankIdAsync(string bankCreditId, CancellationToken cancellationToken) => inner.FindByBankIdAsync(bankCreditId, cancellationToken);

    public Task<BankCredit?> FindMatchedForAttemptAsync(Guid attemptId, CancellationToken cancellationToken) =>
        inner.FindMatchedForAttemptAsync(attemptId, cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListUnfinishedAsync(int limit, CancellationToken cancellationToken) =>
        inner.ListUnfinishedAsync(limit, cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListLatestReturnedAsync(int limit, CancellationToken cancellationToken) =>
        inner.ListLatestReturnedAsync(limit, cancellationToken);

    public async Task<IReadOnlyList<BankCredit>> ListByStatusAsync(BankCreditStatus status, int limit, CancellationToken cancellationToken)
    {
        if (FailLists > 0)
        {
            FailLists--;
            throw Failure();
        }

        var listed = await inner.ListByStatusAsync(status, limit, cancellationToken);
        if (AfterList is { } after)
        {
            await after(status, listed);
        }

        return listed;
    }

    public Task<IReadOnlyList<BankCredit>> ListReceivedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        inner.ListReceivedBetweenAsync(windowStart, windowEnd, cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListHeldBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        inner.ListHeldBetweenAsync(windowStart, windowEnd, cancellationToken);

    public Task<IReadOnlyList<BankCredit>> ListReturnedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        inner.ListReturnedBetweenAsync(windowStart, windowEnd, cancellationToken);
}

/// <summary>
/// The bank-transfer network, which can be made to fail when it is read, acknowledged, asked to capture or asked to send money back,
/// to report credits the gateway cannot keep, and which counts how often it was asked to capture and to send money back.
/// </summary>
public sealed class FlakyTransferRail(SandboxBankTransferRail inner) : IBankTransferRail
{
    private int _captureCalls;
    private int _returnCalls;

    /// <summary>How many of the next captures fail, with <see cref="Failure"/>.</summary>
    public int FailCaptures { get; set; }

    /// <summary>How many of the next requests to send money back fail, with <see cref="Failure"/>.</summary>
    public int FailReturns { get; set; }

    /// <summary>How many of the next reads of the bank's credits fail, with <see cref="Failure"/>.</summary>
    public int FailPolls { get; set; }

    /// <summary>How many of the next acknowledgements fail, with <see cref="Failure"/>.</summary>
    public int FailAcknowledgements { get; set; }

    /// <summary>What a failing call throws: a network error, unless a test sets another.</summary>
    public Func<Exception> Failure { get; set; } = () => new HttpRequestException("The bank did not answer.");

    /// <summary>Credits the bank reports besides the ones sent to it, until each is acknowledged: for credits the gateway cannot keep.</summary>
    public List<IncomingBankCredit> Injected { get; } = [];

    /// <summary>How far the bank's clock is from ours when it says when it captured a payment (negative: behind).</summary>
    public TimeSpan CaptureClockShift { get; set; }

    public int CaptureCalls => Volatile.Read(ref _captureCalls);

    public int ReturnCalls => Volatile.Read(ref _returnCalls);

    public string Name => inner.Name;

    public PaymentMethod Method => inner.Method;

    public bool IsSandbox => inner.IsSandbox;

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now) => inner.Check(input, now);

    public Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken) => inner.StartAsync(request, cancellationToken);

    public Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken) =>
        inner.CompleteAuthenticationAsync(railReference, response, cancellationToken);

    public Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _captureCalls);
        if (FailCaptures > 0)
        {
            FailCaptures--;
            throw Failure();
        }

        return ShiftedAsync(inner.CaptureAsync(railReference, amount, cancellationToken));
    }

    private async Task<DateTimeOffset> ShiftedAsync(Task<DateTimeOffset> captured) => await captured + CaptureClockShift;

    public Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken) =>
        inner.RefundAsync(railReference, amount, idempotencyKey, cancellationToken);

    public BankTransferInstructions InstructionsFor(string accountNumber, Money amount) => inner.InstructionsFor(accountNumber, amount);

    public Task<IReadOnlyList<SettlementLine>> GetStatementAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        inner.GetStatementAsync(windowStart, windowEnd, cancellationToken);

    public async Task<IReadOnlyList<IncomingBankCredit>> PollCreditsAsync(int limit, CancellationToken cancellationToken)
    {
        if (FailPolls > 0)
        {
            FailPolls--;
            throw Failure();
        }

        var reported = await inner.PollCreditsAsync(limit, cancellationToken);
        return [.. reported, .. Injected];
    }

    public Task AcknowledgeCreditsAsync(IReadOnlyList<string> bankCreditIds, CancellationToken cancellationToken)
    {
        if (FailAcknowledgements > 0)
        {
            FailAcknowledgements--;
            throw Failure();
        }

        Injected.RemoveAll(credit => bankCreditIds.Contains(credit.BankCreditId));
        return inner.AcknowledgeCreditsAsync(bankCreditIds, cancellationToken);
    }

    public Task<BankCreditReturn> ReturnCreditAsync(string bankCreditId, Money amount, string reason, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _returnCalls);
        if (FailReturns > 0)
        {
            FailReturns--;
            throw Failure();
        }

        return inner.ReturnCreditAsync(bankCreditId, amount, reason, cancellationToken);
    }
}

/// <summary>Merchants' refunds with a save that can be made to fail once, as a database outage would.</summary>
public sealed class FlakyRefundStore(IMerchantRefundStore inner) : IMerchantRefundStore
{
    /// <summary>The next save fails, and then this is cleared.</summary>
    public bool FailNextSave { get; set; }

    public Task AddAsync(MerchantRefund refund, CancellationToken cancellationToken) => inner.AddAsync(refund, cancellationToken);

    public Task SaveAsync(MerchantRefund refund, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        if (FailNextSave)
        {
            FailNextSave = false;
            throw new TimeoutException("The database did not answer.");
        }

        return inner.SaveAsync(refund, journalEntries, cancellationToken);
    }

    public Task<MerchantRefund?> FindAsync(Guid refundId, CancellationToken cancellationToken) => inner.FindAsync(refundId, cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) => inner.ListForOrderAsync(orderId, cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListForMerchantAsync(string clientId, ListPosition? after, int limit, CancellationToken cancellationToken) =>
        inner.ListForMerchantAsync(clientId, after, limit, cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListPendingAsync(int limit, CancellationToken cancellationToken) => inner.ListPendingAsync(limit, cancellationToken);

    public Task<IReadOnlyList<MerchantRefund>> ListRefundedBetweenAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) =>
        inner.ListRefundedBetweenAsync(windowStart, windowEnd, cancellationToken);

    public Task<decimal> GetPendingAmountAsync(string clientId, AssetId asset, CancellationToken cancellationToken) =>
        inner.GetPendingAmountAsync(clientId, asset, cancellationToken);
}

/// <summary>
/// The gateway's own processor with the real services, the sandbox networks (wrapped so a capture can be made to fail)
/// and in-memory storage, on a clock the test moves.
/// </summary>
public sealed class ProcessorHarness : IDisposable
{
    public const string Client = "client-a";
    public const string Address = "0x1111111111111111111111111111111111111111";

    /// <summary>The settlement wallet of a second merchant, so two merchants never share one address.</summary>
    public const string OtherAddress = "0x2222222222222222222222222222222222222222";

    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>
    /// <paramref name="configure"/> adds to the services once everything else is registered, for a test that needs more of the gateway
    /// than card and UPI orders (payments made in crypto, say), next to the refunds and disputes that give a merchant a debt.
    /// </summary>
    public ProcessorHarness(
        IDictionary<string, string?>? settings = null, IConfiguredMerchants? terms = null, Action<IServiceCollection, IConfiguration>? configure = null)
    {
        // New settlement wallets are usable at once here; the cooling-off period has its own tests.
        var values = new Dictionary<string, string?> { ["Gateway:Settlement:CoolingOffHours"] = "0" };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        CardNetwork = new SandboxCardRail(Time);
        CardRail = new FlakyRail(CardNetwork);
        UpiRail = new FlakyRail(new SandboxUpiRail(Time));
        NetbankingRail = new FlakyRail(new SandboxNetbankingRail(Time));
        TransferNetwork = new SandboxBankTransferRail(Time);
        TransferRail = new FlakyTransferRail(TransferNetwork);
        Locks = new LockWatch(new InMemoryOrderLocks());
        AttemptStore = new FlakyAttemptStore(new InMemoryPaymentAttemptStore());
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(Logs);
        services.AddSingleton(typeof(ILogger<>), typeof(CapturingLogger<>));
        if (terms is not null)
        {
            services.AddSingleton(terms); // registered first, so the gateway's own default (any merchant, on the standard rules) is not used
        }

        services.AddGatewayCore(configuration);
        services.AddSandboxProviders(configuration);
        services.AddInMemoryStores();
        services.RemoveAll<IPaymentRail>();
        services.AddSingleton<IPaymentRail>(CardRail);
        services.AddSingleton<IPaymentRail>(UpiRail);
        services.AddSingleton<IPaymentRail>(NetbankingRail);
        services.AddSingleton<IPaymentRail>(TransferRail);
        services.RemoveAll<SandboxCardRail>();
        services.RemoveAll<SandboxBankTransferRail>();
        services.AddSingleton(CardNetwork); // the network the disputes simulator asks is the one that took the payments
        services.RemoveAll<IOrderLocks>();
        services.AddSingleton<IOrderLocks>(Locks);
        services.RemoveAll<IPaymentAttemptStore>();
        services.AddSingleton<IPaymentAttemptStore>(AttemptStore);
        services.RemoveAll<IBankCreditStore>();
        services.AddSingleton(provider => new FlakyBankCreditStore(new InMemoryBankCreditStore(provider.GetRequiredService<InMemoryLedgerStore>())));
        services.AddSingleton<IBankCreditStore>(provider => provider.GetRequiredService<FlakyBankCreditStore>());
        services.RemoveAll<IMerchantRefundStore>();
        services.AddSingleton<IMerchantRefundStore>(provider => new FlakyRefundStore(
            new InMemoryMerchantRefundStore(provider.GetRequiredService<InMemoryLedgerStore>(), provider.GetRequiredService<InMemoryOutbox>())));
        services.RemoveAll<ILiquidityProvider>();
        services.AddSingleton<ILiquidityProvider>(provider => new ProbingLiquidity(provider.GetRequiredService<SandboxLiquidityProvider>()));
        configure?.Invoke(services, configuration);
        Services = services.BuildServiceProvider(validateScopes: true);
    }

    public ManualTimeProvider Time { get; } = new(Fixtures.Start);

    public LogSink Logs { get; } = new();

    /// <summary>The sandbox card network itself, under <see cref="CardRail"/>.</summary>
    public SandboxCardRail CardNetwork { get; }

    public FlakyRail CardRail { get; }

    public FlakyRail UpiRail { get; }

    public FlakyRail NetbankingRail { get; }

    /// <summary>The sandbox bank itself, under <see cref="TransferRail"/>: money is "sent" to a bank transfer's account here.</summary>
    public SandboxBankTransferRail TransferNetwork { get; }

    public FlakyTransferRail TransferRail { get; }

    public LockWatch Locks { get; }

    public FlakyAttemptStore AttemptStore { get; }

    public ServiceProvider Services { get; }

    public ProbingLiquidity Liquidity => (ProbingLiquidity)Services.GetRequiredService<ILiquidityProvider>();

    public PaymentProcessor Processor => Services.GetRequiredService<PaymentProcessor>();

    public GatewayProcessorProvider Provider => Services.GetRequiredService<GatewayProcessorProvider>();

    public IPaymentAttemptStore Attempts => AttemptStore;

    public IOrderStore Orders => Services.GetRequiredService<IOrderStore>();

    public OnRampService OnRamp => Services.GetRequiredService<OnRampService>();

    public ILedgerStore Ledger => Services.GetRequiredService<ILedgerStore>();

    public IBankCreditStore Credits => Services.GetRequiredService<IBankCreditStore>();

    /// <summary>The store of bank credits, with its faults and races to switch on.</summary>
    public FlakyBankCreditStore CreditStore => Services.GetRequiredService<FlakyBankCreditStore>();

    public MerchantRefundService Refunds => Services.GetRequiredService<MerchantRefundService>();

    public FlakyRefundStore RefundStore => (FlakyRefundStore)Services.GetRequiredService<IMerchantRefundStore>();

    public CardDisputeService Disputes => Services.GetRequiredService<CardDisputeService>();

    public ICardDisputeStore DisputeStore => Services.GetRequiredService<ICardDisputeStore>();

    public SandboxDisputeSimulator DisputeSimulator => Services.GetRequiredService<SandboxDisputeSimulator>();

    public void Dispose() => Services.Dispose();

    public static CardInput Card(string number, string securityCode = "737") => new(number, 12, 2028, securityCode, "Asha Verma");

    /// <summary>
    /// Creates an order paying out to <paramref name="address"/>, made the merchant's active wallet first. It belongs to
    /// <paramref name="client"/>, the harness's own merchant unless another is named.
    /// </summary>
    public async Task<PaymentOrder> CreateOrderAsync(decimal amount = 10_000m, string currency = "INR", string address = Address, string client = Client)
    {
        var settlement = Services.GetRequiredService<SettlementService>();
        var (wallet, _) = await settlement.RegisterAsync(client, "ethereum", address, null, None);
        if (wallet.Status == SettlementWalletStatus.UnderReview)
        {
            await settlement.ApproveAsync(wallet.WalletId, "officer", "Test wallet, approved for this scenario.", None);
        }

        var quote = await OnRamp.CreateQuoteAsync(client, new CreateQuoteCommand(currency, amount, "USDC@ethereum"), None);
        return await OnRamp.CreateOrderAsync(client, new CreateOrderCommand(quote.QuoteId, SandboxCustomerDirectory.Verified), None);
    }

    /// <summary>
    /// An order paid through the processor (by a card needing no code, by UPI or by netbanking) and completed: the crypto reached the
    /// merchant's wallet, or went to what the merchant owed the gateway, so the merchant has been paid for it.
    /// </summary>
    public async Task<PaymentOrder> CompletedOrderAsync(decimal amount = 10_000m, PaymentMethod method = PaymentMethod.Card, string client = Client)
    {
        var order = await CreateOrderAsync(amount, client: client, address: client == Client ? Address : OtherAddress);
        var paid = method switch
        {
            PaymentMethod.Card => await StartCardAsync(order, "4111 1111 1111 1111"),
            PaymentMethod.Netbanking => await ApproveAsync(order, await StartNetbankingAsync(order)),
            _ => await ApproveAsync(order, await StartUpiAsync(order)),
        };
        if (!paid.IsPaid)
        {
            throw new InvalidOperationException($"The test payment was not taken: {paid.Status}.");
        }

        var sent = await Orders.FindAsync(order.OrderId, None) ?? throw new InvalidOperationException("The order is not stored.");
        if (sent.Status == OrderStatus.Completed)
        {
            // What the merchant owed took the whole settlement: nothing was sent, and the merchant has been paid all the same.
            return sent;
        }

        var completed = await OnRamp.RecordConfirmationsAsync(client, order.OrderId, sent.Transfer!.TransactionHash, 100, None);
        return completed.Status == OrderStatus.Completed
            ? completed
            : throw new InvalidOperationException($"The test order did not complete: {completed.Status}.");
    }

    public Task<PaymentAttemptView> StartCardAsync(PaymentOrder order, string number, string securityCode = "737") =>
        Processor.StartAsync(order.OrderId, Card(number, securityCode), None);

    public Task<PaymentAttemptView> StartUpiAsync(PaymentOrder order, string address = SandboxTestInstruments.SuccessfulUpiAddress) =>
        Processor.StartAsync(order.OrderId, new UpiInput(address), None);

    public Task<PaymentAttemptView> StartNetbankingAsync(PaymentOrder order, string bank = "sandbox-bank") =>
        Processor.StartAsync(order.OrderId, new NetbankingInput(bank), None);

    public Task<PaymentAttemptView> StartTransferAsync(PaymentOrder order) => Processor.StartAsync(order.OrderId, new BankTransferInput(), None);

    /// <summary>The account the bank made for a bank transfer, as the gateway stored it.</summary>
    public async Task<string> AccountOfAsync(PaymentAttemptView transfer) => (await StoredAsync(transfer)).RailReference!;

    public Task<PaymentAttemptView> AnswerAsync(PaymentOrder order, PaymentAttemptView attempt, AuthenticationResponse answer) =>
        Processor.AuthenticateAsync(order.OrderId, attempt.AttemptId, answer, None);

    public Task<PaymentAttemptView> EnterCodeAsync(PaymentOrder order, PaymentAttemptView attempt, string code = SandboxTestInstruments.Otp) =>
        AnswerAsync(order, attempt, new OtpResponse(code));

    public Task<PaymentAttemptView> ApproveAsync(PaymentOrder order, PaymentAttemptView attempt) =>
        AnswerAsync(order, attempt, new ApprovalResponse(approved: true));

    public async Task<PaymentAttempt> StoredAsync(PaymentAttemptView view) =>
        await Attempts.FindAsync(view.AttemptId, None) ?? throw new InvalidOperationException("The attempt is not stored.");

    public async Task<int> LedgerEntriesAsync(PaymentOrder order, string kind) =>
        (await Ledger.ListAsync(order.OrderId, None)).Count(entry => entry.Kind == kind);

    /// <summary>An attempt that ends captured but not recorded on its order, as if the process stopped between the two.</summary>
    public async Task<PaymentAttempt> SeedCapturedAsync(PaymentOrder order)
    {
        var attempt = NewAttempt(order);
        await Attempts.AddAsync(attempt, None);
        attempt.Authorize("upi_seeded", Time.GetUtcNow());
        attempt.Capture(PaymentIdentifiers.Payment(attempt.AttemptId), Time.GetUtcNow());
        await Attempts.SaveAsync(attempt, None);
        return attempt;
    }

    /// <summary>
    /// A card payment captured for <paramref name="order"/> under the network reference <paramref name="railReference"/>, stored
    /// without asking the network (which therefore knows nothing of it).
    /// </summary>
    public async Task<PaymentAttempt> SeedCapturedCardAsync(PaymentOrder order, string railReference)
    {
        var attempt = PaymentAttempt.Start(
            Guid.NewGuid(),
            order.OrderId,
            order.ClientId,
            order.Quote.SourceAmount,
            new PaymentInstrument(PaymentMethod.Card, "Visa ····1111", "Visa", "1111", "IN"),
            Time.GetUtcNow(),
            TimeSpan.FromMinutes(10));
        await Attempts.AddAsync(attempt, None);
        attempt.Authorize(railReference, Time.GetUtcNow());
        attempt.Capture(PaymentIdentifiers.Payment(attempt.AttemptId), Time.GetUtcNow());
        await Attempts.SaveAsync(attempt, None);
        return attempt;
    }

    /// <summary>
    /// An attempt the UPI network approved but that was never captured, as if the process stopped in between. With
    /// <paramref name="networkKnowsIt"/> false the network has no record of it, so capturing it always fails.
    /// </summary>
    public async Task<PaymentAttempt> SeedApprovedAsync(PaymentOrder order, bool networkKnowsIt = true)
    {
        var attempt = NewAttempt(order);
        await Attempts.AddAsync(attempt, None);
        var reference = "upi_unknown";
        if (networkKnowsIt)
        {
            var started = await UpiRail.StartAsync(new RailPaymentRequest(attempt.AttemptId, order.OrderId, attempt.Amount, new UpiInput("success@sandbox")), None);
            var approved = await UpiRail.CompleteAuthenticationAsync(started.RailReference!, new ApprovalResponse(approved: true), None);
            reference = approved.RailReference!;
        }

        attempt.Authorize(reference, Time.GetUtcNow());
        await Attempts.SaveAsync(attempt, None);
        return attempt;
    }

    private PaymentAttempt NewAttempt(PaymentOrder order) =>
        PaymentAttempt.Start(
            Guid.NewGuid(),
            order.OrderId,
            order.ClientId,
            order.Quote.SourceAmount,
            new PaymentInstrument(PaymentMethod.Upi, SandboxTestInstruments.SuccessfulUpiAddress),
            Time.GetUtcNow(),
            TimeSpan.FromMinutes(10));
}
