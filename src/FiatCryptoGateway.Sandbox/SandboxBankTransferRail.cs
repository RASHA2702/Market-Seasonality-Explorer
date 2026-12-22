using System.Globalization;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The sandbox's simulated bank transfer: an account is made for each payment, money "sent" to any account arrives in the feed the
/// gateway reads, and money the gateway sends back is answered with a reference. Nothing the customer types and no bank login is
/// involved, and the bank's side is kept in memory (lost on restart). The limits and delays are placeholders for the partner bank's
/// real ones (A17 in the compliance backlog): IMPS carries up to ₹5,00,000, RTGS from ₹2,00,000, NEFT any amount but only in half-hourly
/// batches.
/// </summary>
public sealed class SandboxBankTransferRail(TimeProvider time) : IBankTransferRail
{
    /// <summary>The most IMPS carries, in rupees.</summary>
    public const decimal ImpsLimit = 500_000m;

    /// <summary>The least RTGS carries, in rupees.</summary>
    public const decimal RtgsMinimum = 200_000m;

    /// <summary>NEFT credits arrive at the next multiple of this many minutes past the hour.</summary>
    public const int NeftBatchMinutes = 30;

    public const string BeneficiaryName = "GATEWAY PROCESSOR (SANDBOX)";

    public const string Ifsc = "SBXB0000001";

    public const string BankName = "Sandbox Bank";

    private static readonly AssetId Rupees = AssetId.Fiat("INR");

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _accountOfAttempt = [];
    private readonly Dictionary<string, SentCredit> _credits = new(StringComparer.Ordinal);

    public string Name => "sandbox-bank-transfer-network";

    public PaymentMethod Method => PaymentMethod.BankTransfer;

    public bool IsSandbox => true;

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now) =>
        input is BankTransferInput
            ? InstrumentCheck.Accept(new PaymentInstrument(PaymentMethod.BankTransfer, "Bank transfer"))
            : InstrumentCheck.Refuse("INVALID_INSTRUMENT", "Nothing is needed to pay by bank transfer.");

    /// <summary>Makes the account for this payment (the same one if asked again for the same attempt) and waits for the money.</summary>
    public Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Input is not BankTransferInput)
        {
            return Task.FromResult(RailResponse.Declined(DeclineCodes.DoNotHonor));
        }

        string account;
        lock (_gate)
        {
            if (!_accountOfAttempt.TryGetValue(request.AttemptId, out account!))
            {
                account = IssueAccount(request.AttemptId);
                _accountOfAttempt[request.AttemptId] = account;
                _accounts[account] = new Account();
            }
        }

        return Task.FromResult(RailResponse.ChallengeRequired(account, ChallengeKind.BankTransfer));
    }

    /// <summary>A bank transfer is answered by the money arriving, never by the customer, so nothing can answer it here.</summary>
    public Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A bank transfer is answered by the money arriving, not by the customer.");

    // The money was taken when it arrived, so capturing only confirms it.
    public Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken) =>
        Task.FromResult(AccountOf(railReference).Money.Capture(amount, time.GetUtcNow()));

    public Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(AccountOf(railReference).Money.Refund(idempotencyKey, amount, time.GetUtcNow()));

    /// <summary>The network a customer would use for <paramref name="rupees"/> without choosing one: IMPS, or RTGS above what IMPS carries.</summary>
    public static TransferNetwork UsualNetworkFor(decimal rupees) => rupees <= ImpsLimit ? TransferNetwork.Imps : TransferNetwork.Rtgs;

    public BankTransferInstructions InstructionsFor(string accountNumber, Money amount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountNumber);
        ArgumentNullException.ThrowIfNull(amount);
        return new BankTransferInstructions(
            BeneficiaryName,
            accountNumber,
            Ifsc,
            BankName,
            amount,
            [.. new[] { TransferNetwork.Imps, TransferNetwork.Neft, TransferNetwork.Rtgs }.Where(network => Carries(network, amount.Amount))]);
    }

    /// <summary>
    /// Plays the part of a customer's bank: sends <paramref name="amount"/> to <paramref name="accountNumber"/> over
    /// <paramref name="network"/>, and returns the credit the gateway's bank will report. Any account will do, ours or not, as at a real
    /// bank. IMPS and RTGS credit at once; NEFT at the next batch. Refused if the network cannot carry the amount.
    /// </summary>
    public IncomingBankCredit Send(string accountNumber, Money amount, TransferNetwork network, string? senderLabel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountNumber);
        ArgumentNullException.ThrowIfNull(amount);
        if (!Enum.IsDefined(network))
        {
            throw new GatewayRuleException("TRANSFER_NETWORK_UNKNOWN", "That payment network is not one the sandbox bank has.");
        }

        if (amount.Asset.Id != Rupees || !amount.IsPositive)
        {
            throw new GatewayRuleException("TRANSFER_AMOUNT_INVALID", "The sandbox bank carries positive amounts in rupees only.");
        }

        if (!Carries(network, amount.Amount))
        {
            throw new GatewayRuleException(
                "TRANSFER_NETWORK_LIMIT",
                network == TransferNetwork.Imps
                    ? "IMPS carries up to ₹5,00,000. Use NEFT or RTGS for more."
                    : "RTGS carries ₹2,00,000 and more. Use IMPS or NEFT for less.");
        }

        var now = time.GetUtcNow();
        var credit = new IncomingBankCredit(
            $"SBXCR-{Guid.NewGuid():N}", accountNumber, amount, network, senderLabel, network == TransferNetwork.Neft ? NextNeftBatch(now) : now);
        lock (_gate)
        {
            _credits[credit.BankCreditId] = new SentCredit(credit);
        }

        return credit;
    }

    public Task<IReadOnlyList<IncomingBankCredit>> PollCreditsAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var now = time.GetUtcNow();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<IncomingBankCredit>>(
                [.. _credits.Values
                    .Where(sent => !sent.Acknowledged && sent.Credit.ReceivedAt <= now)
                    .Select(sent => sent.Credit)
                    .OrderBy(credit => credit.ReceivedAt)
                    .ThenBy(credit => credit.BankCreditId, StringComparer.Ordinal)
                    .Take(limit)]);
        }
    }

    public Task AcknowledgeCreditsAsync(IReadOnlyList<string> bankCreditIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bankCreditIds);
        lock (_gate)
        {
            foreach (var id in bankCreditIds)
            {
                if (_credits.TryGetValue(id, out var sent))
                {
                    sent.Acknowledged = true;
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<BankCreditReturn> ReturnCreditAsync(string bankCreditId, Money amount, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(amount);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
        {
            if (bankCreditId is null || !_credits.TryGetValue(bankCreditId, out var sent))
            {
                throw new InvalidOperationException("The sandbox bank does not know that credit (it forgets them when the API restarts).");
            }

            if (amount != sent.Credit.Amount)
            {
                throw new InvalidOperationException("The sandbox bank sends a credit back whole, and only the amount it received.");
            }

            return Task.FromResult(sent.Returned ??= new BankCreditReturn($"SBXRET-{Guid.NewGuid():N}", time.GetUtcNow()));
        }
    }

    public Task<IReadOnlyList<SettlementLine>> GetStatementAsync(DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        bool Within(DateTimeOffset at) => at >= windowStart && at < windowEnd;
        var lines = new List<SettlementLine>();
        lock (_gate)
        {
            foreach (var sent in _credits.Values)
            {
                // A NEFT credit is not on the statement before its batch has run.
                if (sent.Credit.ReceivedAt <= now && Within(sent.Credit.ReceivedAt))
                {
                    lines.Add(new SettlementLine(BankStatementKinds.CreditReceived, sent.Credit.BankCreditId, null, sent.Credit.Amount, sent.Credit.ReceivedAt));
                }

                if (sent.Returned is { } returned && Within(returned.ReturnedAt))
                {
                    lines.Add(new SettlementLine(EntryKinds.BankCreditReturned, returned.ReturnReference, null, sent.Credit.Amount, returned.ReturnedAt));
                }
            }

            foreach (var account in _accounts.Values)
            {
                foreach (var (key, at, amount) in account.Money.Refunds())
                {
                    if (Within(at))
                    {
                        lines.Add(new SettlementLine(EntryKinds.FiatRefunded, key, null, amount, at));
                    }
                }
            }
        }

        return Task.FromResult<IReadOnlyList<SettlementLine>>([.. lines.OrderBy(line => line.OccurredAt).ThenBy(line => line.Reference, StringComparer.Ordinal)]);
    }

    /// <summary>Whether <paramref name="network"/> can carry <paramref name="rupees"/>.</summary>
    private static bool Carries(TransferNetwork network, decimal rupees) =>
        network switch
        {
            TransferNetwork.Imps => rupees <= ImpsLimit,
            TransferNetwork.Rtgs => rupees >= RtgsMinimum,
            _ => true,
        };

    /// <summary>The start of the next NEFT batch: the next multiple of the batch length past the hour, always after <paramref name="now"/>.</summary>
    private static DateTimeOffset NextNeftBatch(DateTimeOffset now)
    {
        var batch = TimeSpan.FromMinutes(NeftBatchMinutes).Ticks;
        return new DateTimeOffset((now.UtcTicks / batch + 1) * batch, TimeSpan.Zero);
    }

    /// <summary>A 16-digit account number made from the attempt, the same for the same attempt, and never one already issued.</summary>
    private string IssueAccount(Guid attemptId)
    {
        var seed = BitConverter.ToUInt64(attemptId.ToByteArray(), 0);
        for (ulong salt = 0; ; salt++)
        {
            var account = "9200" + ((seed + salt) % 1_000_000_000_000UL).ToString("D12", CultureInfo.InvariantCulture);
            if (!_accounts.ContainsKey(account))
            {
                return account;
            }
        }
    }

    private Account AccountOf(string railReference)
    {
        lock (_gate)
        {
            return _accounts.TryGetValue(railReference, out var account)
                ? account
                : throw new InvalidOperationException("The sandbox bank transfer network does not know that account (it forgets them when the API restarts).");
        }
    }

    private sealed class Account
    {
        public SandboxMoneyMoved Money { get; } = new();
    }

    private sealed class SentCredit(IncomingBankCredit credit)
    {
        public IncomingBankCredit Credit { get; } = credit;

        public bool Acknowledged { get; set; }

        public BankCreditReturn? Returned { get; set; }
    }
}
