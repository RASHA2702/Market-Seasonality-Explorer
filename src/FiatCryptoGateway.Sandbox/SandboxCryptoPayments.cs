using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Orders;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The simulated custody partner for payments made in crypto. It allocates a deposit address per payment, reports what the
/// <see cref="SandboxChain"/> shows at it, and sends the settlement and refund transfers onto the same chain. Each send is
/// idempotent per payment: a retry returns the original transfer. It uses the same name as the sandbox custodian, so both
/// flows book crypto to the same hot-wallet account.
/// </summary>
public sealed class SandboxCryptoPaymentProvider(AssetCatalog catalog, SandboxChain chain) : ICryptoPaymentProvider
{
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    private readonly Dictionary<Guid, CryptoTransfer> _settlements = [];
    private readonly Dictionary<Guid, CryptoRefund> _refunds = [];
    private readonly Dictionary<string, Guid> _addresses = [];
    private readonly Lock _gate = new();

    public string Name => SandboxCustodyProvider.ProviderName;

    public Task<string> AllocateDepositAddressAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var network = payment.Quote.PayAmount.Asset.Id.Network
            ?? throw new GatewayRuleException("UNSUPPORTED_ASSET", $"{payment.Quote.PayAmount.Asset.Id} is not on a network.");
        var address = DepositAddress(payment.PaymentId, network);
        lock (_gate)
        {
            _addresses[address] = payment.PaymentId;
        }

        return Task.FromResult(address);
    }

    /// <summary>
    /// Everything this partner did for payments in crypto, as its daily report lists it: every transfer that reached a deposit
    /// address it handed out (not only the one that decided a payment), what it sent to merchants, and what it sent back.
    /// </summary>
    public IReadOnlyList<SettlementLine> Movements()
    {
        Dictionary<string, Guid> addresses;
        List<CryptoTransfer> settlements;
        List<CryptoRefund> refunds;
        lock (_gate)
        {
            addresses = new Dictionary<string, Guid>(_addresses, StringComparer.Ordinal);
            settlements = [.. _settlements.Values];
            refunds = [.. _refunds.Values];
        }

        var lines = new List<SettlementLine>();
        lines.AddRange(chain.Transfers()
            .Where(transfer => addresses.ContainsKey(transfer.To))
            .Select(transfer => new SettlementLine(EntryKinds.CryptoReceived, transfer.Hash, addresses[transfer.To], transfer.Amount, transfer.SeenAt)));
        lines.AddRange(settlements.Select(transfer => new SettlementLine(EntryKinds.CryptoSent, transfer.TransactionHash, transfer.OrderId, transfer.Amount, transfer.BroadcastAt)));
        lines.AddRange(refunds.Select(refund => new SettlementLine(EntryKinds.CryptoRefunded, refund.TransactionHash, refund.PaymentId, refund.Amount, refund.RefundedAt)));
        return lines.AsReadOnly();
    }

    public Task<IReadOnlyList<ObservedDeposit>> ListDepositsAsync(string address, Asset asset, CancellationToken cancellationToken)
    {
        IReadOnlyList<ObservedDeposit> deposits = chain.TransfersTo(address, asset)
            .Select(transfer => new ObservedDeposit(transfer.Hash, transfer.From, transfer.Amount, transfer.SeenAt, transfer.Confirmations))
            .ToList()
            .AsReadOnly();
        return Task.FromResult(deposits);
    }

    public Task<int> GetConfirmationsAsync(string transactionHash, CancellationToken cancellationToken) =>
        Task.FromResult(chain.Find(transactionHash)?.Confirmations ?? 0);

    public Task<CryptoTransfer> SettleAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var terms = payment.Quote.Settlement as StablecoinTerms
            ?? throw new InvalidOperationException("Only a payment settled in a stablecoin is settled this way.");
        var address = payment.DepositAddress ?? throw new InvalidOperationException("The payment has no deposit address.");
        lock (_gate)
        {
            if (!_settlements.TryGetValue(payment.PaymentId, out var transfer))
            {
                // What is left of the settlement after anything taken for what the merchant owed the gateway.
                var amount = payment.AmountToSend;
                var sent = chain.Send(address, payment.MerchantAddress, amount);
                transfer = new CryptoTransfer(
                    Name, sent.Hash, payment.PaymentId, amount, payment.MerchantAddress, NetworkFee(terms.Amount.Asset), sent.SeenAt);
                _settlements.Add(payment.PaymentId, transfer);
            }

            return Task.FromResult(transfer);
        }
    }

    public Task<CryptoRefund> RefundAsync(CryptoPaymentOrder payment, Money feeKept, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(feeKept);
        var deposit = payment.Deposit ?? throw new InvalidOperationException("The payment has no deposit to refund.");
        var address = payment.DepositAddress ?? throw new InvalidOperationException("The payment has no deposit address.");
        lock (_gate)
        {
            if (!_refunds.TryGetValue(payment.PaymentId, out var refund))
            {
                var amount = deposit.Amount.Subtract(feeKept);
                var sent = chain.Send(address, deposit.FromAddress, amount);
                refund = new CryptoRefund(
                    Name, sent.Hash, payment.PaymentId, amount, feeKept, deposit.FromAddress, NetworkFee(deposit.Amount.Asset), sent.SeenAt);
                _refunds.Add(payment.PaymentId, refund);
            }

            return Task.FromResult(refund);
        }
    }

    /// <summary>
    /// The deposit address for a payment: the same one every time for the same payment, and in the format of its network
    /// (so the sandbox's own address check accepts it). It is made up; nothing controls it.
    /// </summary>
    internal static string DepositAddress(Guid paymentId, string network)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(network);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"deposit\n{network}\n{paymentId:N}"));
        return network switch
        {
            "ethereum" or "polygon" => "0x" + Convert.ToHexStringLower(bytes.AsSpan(0, 20)),
            "solana" => Base58(bytes),
            "tron" => "T" + Base58(bytes)[..33],
            _ => throw new GatewayRuleException("UNSUPPORTED_ASSET", $"The sandbox cannot make deposit addresses on {network}."),
        };
    }

    /// <summary>A made-up wallet a test customer pays from, in the format of each network. Nothing controls it.</summary>
    public static string TestPayerAddress(string network)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(network);
        return network switch
        {
            "ethereum" or "polygon" => "0x2222222222222222222222222222222222222222",
            "solana" => "7EcDhSYGxXyscszYEp35KHN8vvw3svAuLKTzXwCFLtV",
            "tron" => "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH",
            _ => throw new GatewayRuleException("UNSUPPORTED_ASSET", $"The sandbox has no test wallet on {network}."),
        };
    }

    private Money NetworkFee(Asset asset)
    {
        var feeAsset = catalog.Get(asset.NetworkFeeAsset ?? throw new InvalidOperationException("A crypto asset needs a fee asset."));
        return new Money(SandboxCustodyProvider.GasPaid(feeAsset), feeAsset);
    }

    private static string Base58(byte[] bytes)
    {
        var number = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        var text = new StringBuilder();
        while (number > 0)
        {
            number = BigInteger.DivRem(number, 58, out var remainder);
            text.Insert(0, Base58Alphabet[(int)remainder]);
        }

        // Each leading zero byte is written as the alphabet's first character, as Base58 does.
        text.Insert(0, new string(Base58Alphabet[0], bytes.TakeWhile(value => value == 0).Count()));
        return text.ToString();
    }
}

/// <summary>
/// Process-memory store for payments made in crypto, with the same rules as the PostgreSQL one: a change is saved with its ledger
/// entries and the merchant notifications it caused.
/// </summary>
public sealed class InMemoryCryptoPaymentStore(InMemoryLedgerStore ledger, InMemoryOutbox outbox) : ICryptoPaymentStore
{
    private static readonly CryptoPaymentStatus[] WaitingOnTheGatewayOrTheNetwork =
    [
        CryptoPaymentStatus.AwaitingDeposit,
        CryptoPaymentStatus.Confirming,
        CryptoPaymentStatus.Received,
        CryptoPaymentStatus.ReadyToSettle,
        CryptoPaymentStatus.SettlementSent,
        CryptoPaymentStatus.RefundPending,
        CryptoPaymentStatus.Sold,
        CryptoPaymentStatus.PayoutInitiated,
        CryptoPaymentStatus.PayoutFailed,                     // looked at again when its retry is due; it waits for a person after that
    ];

    private readonly ConcurrentDictionary<Guid, CryptoPaymentOrder> _payments = new();
    private readonly ConcurrentDictionary<Guid, int> _storedEvents = new();
    private readonly Lock _saveGate = new();

    /// <summary>The merchant that owns the payment, or null if there is no such payment.</summary>
    internal string? ClientOf(Guid paymentId) => _payments.TryGetValue(paymentId, out var payment) ? payment.ClientId : null;

    /// <summary>The merchant's payments in crypto, in no order.</summary>
    internal IEnumerable<CryptoPaymentOrder> OfMerchant(string clientId) =>
        _payments.Values.Where(payment => string.Equals(payment.ClientId, clientId, StringComparison.Ordinal));

    /// <summary>
    /// The earliest time one of the merchant's payments in a stablecoin, approved and not yet sent, falls due to be paid: null if none
    /// waits, and one the gateway has not yet looked at, which has no time, is not counted.
    /// </summary>
    internal DateTimeOffset? NextSettlementDue(string clientId) =>
        _payments.Values
            .Where(payment => payment.Status == CryptoPaymentStatus.ReadyToSettle && string.Equals(payment.ClientId, clientId, StringComparison.Ordinal))
            .Min(payment => payment.SettlementDueAt);

    public Task AddAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        lock (_saveGate)
        {
            if (!_payments.TryAdd(payment.PaymentId, payment))
            {
                throw new InvalidOperationException($"Payment {payment.PaymentId} already exists.");
            }

            outbox.Enqueue(CryptoPaymentNotifications.ForNewEvents(payment, storedEvents: 0));
            _storedEvents[payment.PaymentId] = payment.Events.Count;
        }

        return Task.CompletedTask;
    }

    public Task<CryptoPaymentOrder?> FindAsync(Guid paymentId, CancellationToken cancellationToken) =>
        Task.FromResult(_payments.TryGetValue(paymentId, out var payment) ? payment : null);

    // Payments are held by reference, so only the journal entries need recording, together with the change.
    public Task SaveAsync(CryptoPaymentOrder payment, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(journalEntries);
        lock (_saveGate)
        {
            if (!_payments.ContainsKey(payment.PaymentId))
            {
                throw new InvalidOperationException($"Payment {payment.PaymentId} was never added.");
            }

            ledger.AppendAll(journalEntries);
            outbox.Enqueue(CryptoPaymentNotifications.ForNewEvents(payment, _storedEvents[payment.PaymentId]));
            _storedEvents[payment.PaymentId] = payment.Events.Count;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<CryptoPaymentStatus> statuses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        IReadOnlyList<Guid> matches = _payments.Values
            .Where(payment => statuses.Contains(payment.Status))
            .Select(payment => payment.PaymentId)
            .ToList()
            .AsReadOnly();
        return Task.FromResult(matches);
    }

    public Task<IReadOnlyList<Guid>> ListActionableAsync(DateTimeOffset expiredSince, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> matches = _payments.Values
            .Where(payment => WaitingOnTheGatewayOrTheNetwork.Contains(payment.Status) ||
                              (payment.Status == CryptoPaymentStatus.Expired && payment.PayBy >= expiredSince))
            .Select(payment => payment.PaymentId)
            .ToList()
            .AsReadOnly();
        return Task.FromResult(matches);
    }

    public Task<CustomerVolume> GetCustomerVolumeAsync(
        string clientId,
        string customerId,
        AssetId pivotCurrency,
        DateTimeOffset daySince,
        DateTimeOffset monthSince,
        Guid excludeOrderId,
        CancellationToken cancellationToken)
    {
        var counted = _payments.Values
            .Where(payment => payment.PaymentId != excludeOrderId &&
                              string.Equals(payment.ClientId, clientId, StringComparison.Ordinal) &&
                              string.Equals(payment.CustomerId, customerId, StringComparison.Ordinal) &&
                              payment.Status is not (CryptoPaymentStatus.Expired or CryptoPaymentStatus.Refunded) &&
                              payment.Quote.PivotAmount.Asset.Id == pivotCurrency)
            .ToList();
        return Task.FromResult(new CustomerVolume(
            counted.Where(payment => payment.CreatedAt >= daySince).Sum(payment => payment.Quote.PivotAmount.Amount),
            counted.Where(payment => payment.CreatedAt >= monthSince).Sum(payment => payment.Quote.PivotAmount.Amount)));
    }
}
