using System.Collections.Concurrent;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The sandbox's simulated netbanking: the customer is sent to their bank, which approves or declines the payment there. The
/// gateway never sees a bank login (in the sandbox there is none to type), and the bank's side is kept in memory (lost on restart).
/// </summary>
public sealed class SandboxNetbankingRail(TimeProvider time) : INetbankingRail
{
    private readonly ConcurrentDictionary<string, BankTransaction> _transactions = new(StringComparer.Ordinal);

    public string Name => "sandbox-netbanking-network";

    public PaymentMethod Method => PaymentMethod.Netbanking;

    public bool IsSandbox => true;

    public IReadOnlyList<NetbankingBank> Banks { get; } = [.. SandboxTestInstruments.Banks.Select(bank => new NetbankingBank(bank.Code, bank.Name))];

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now)
    {
        if (input is not NetbankingInput netbanking)
        {
            return InstrumentCheck.Refuse("INVALID_INSTRUMENT", "A bank is needed to pay by netbanking.");
        }

        if (!SandboxTestInstruments.TryGetBank(netbanking.BankCode, out var bank))
        {
            return InstrumentCheck.Refuse(
                "TEST_BANK_ONLY", "This is a sandbox: only the listed test banks work. Your choice was not accepted and nothing was kept.");
        }

        return InstrumentCheck.Accept(new PaymentInstrument(PaymentMethod.Netbanking, bank.Name));
    }

    public Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Input is not NetbankingInput input || !SandboxTestInstruments.TryGetBank(input.BankCode, out var bank))
        {
            return Task.FromResult(RailResponse.Declined(DeclineCodes.DoNotHonor));
        }

        if (bank.Scenario == BankScenario.Offline)
        {
            return Task.FromResult(RailResponse.Failed(DeclineCodes.RailUnavailable));
        }

        var reference = $"nb_{request.AttemptId:N}";
        _transactions[reference] = new BankTransaction(bank.Scenario);
        return Task.FromResult(RailResponse.ChallengeRequired(reference, ChallengeKind.BankApproval));
    }

    public Task<RailResponse> CompleteAuthenticationAsync(string railReference, AuthenticationResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!_transactions.TryGetValue(railReference, out var transaction) || response is not ApprovalResponse approval)
        {
            return Task.FromResult(RailResponse.Failed(DeclineCodes.RailUnavailable));
        }

        if (!approval.Approved)
        {
            return Task.FromResult(RailResponse.Declined(DeclineCodes.CustomerDeclined));
        }

        return Task.FromResult(transaction.Scenario switch
        {
            BankScenario.InsufficientFunds => RailResponse.Declined(DeclineCodes.InsufficientFunds),
            BankScenario.NeverAnswers => RailResponse.Declined(DeclineCodes.TimedOut),
            _ => RailResponse.Approved(railReference),
        });
    }

    // The bank takes the money when the customer approves, so capturing only confirms it.
    public Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken) =>
        Task.FromResult(Transaction(railReference).Money.Capture(amount, time.GetUtcNow()));

    public Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(Transaction(railReference).Money.Refund(idempotencyKey, amount, time.GetUtcNow()));

    private BankTransaction Transaction(string railReference) =>
        _transactions.TryGetValue(railReference, out var transaction)
            ? transaction
            : throw new InvalidOperationException("The sandbox netbanking network does not know that payment (it forgets them when the API restarts).");

    private sealed class BankTransaction(BankScenario scenario)
    {
        public BankScenario Scenario { get; } = scenario;

        public SandboxMoneyMoved Money { get; } = new();
    }
}
