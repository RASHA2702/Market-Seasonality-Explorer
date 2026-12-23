using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The simulated exchange that buys a customer's stablecoin for rupees. It pays the sandbox market rate less
/// <see cref="SlippageBasisPoints"/>, so a sale is a little short of the price the merchant's share was worked out from, as a real
/// one often is (the books show the difference as a loss on the exchange). Idempotent per payment: asked again, it returns the
/// original sale.
/// </summary>
public sealed class SandboxExchange(IPriceFeed prices, TimeProvider time) : IExchangeProvider
{
    public const string ProviderName = "sandbox-exchange";

    /// <summary>How far below the market the exchange pays, in basis points (10 is 0.1%).</summary>
    public const int SlippageBasisPoints = 10;

    private readonly ConcurrentDictionary<Guid, CryptoSale> _sales = new();

    public string Name => ProviderName;

    public int SaleCount => _sales.Count;

    /// <summary>Every sale made, as the exchange's own report lists them: its reference, the payment, what it paid in rupees, and when.</summary>
    public IReadOnlyList<SettlementLine> Movements() =>
        [.. _sales.Values.Select(sale => new SettlementLine(EntryKinds.CryptoSold, sale.ExecutionId, sale.PaymentId, sale.Proceeds, sale.ExecutedAt))];

    public async Task<CryptoSale> SellAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);
        if (_sales.TryGetValue(payment.PaymentId, out var existing))
        {
            return existing;
        }

        var terms = payment.Quote.Settlement as RupeeTerms
            ?? throw new InvalidOperationException("The exchange sells only for a payment settled in rupees.");
        var rupees = terms.Amount.Asset;
        var sold = payment.Quote.PayAmount;

        // The market is asked the way quotes ask it (coins for a rupee), and the sale divides by that, so a sale at a price the quote
        // was made from comes out exact instead of a paisa short from a rate that cannot be written in decimals.
        var route = await prices.GetRouteAsync(rupees.Id, sold.Asset.Id, cancellationToken);
        var coinsPerRupee = route.Aggregate(1m, (rate, observation) => rate * observation.Rate);
        var paid = sold.Amount * (10_000 - SlippageBasisPoints) / 10_000m / coinsPerRupee;
        var sale = new CryptoSale(
            ProviderName,
            $"sale_{payment.PaymentId:N}",
            payment.PaymentId,
            sold,
            Money.RoundDown(paid, rupees),
            (10_000 - SlippageBasisPoints) / 10_000m / coinsPerRupee,                                  // rupees for one unit of the coin
            time.GetUtcNow());
        return _sales.GetOrAdd(payment.PaymentId, sale);
    }
}

/// <summary>
/// The simulated payout network. It takes each rail's own time (UPI at once, IMPS a minute, RTGS five minutes, NEFT half an hour,
/// by the clock it is given) and charges what the default settings assume, and it fails payouts to the published test accounts
/// that fail (see <see cref="SandboxBeneficiaries"/>). Idempotent per payment and attempt: asked again, for whichever beneficiary, it
/// answers with the payout it took first. It forgets everything when the gateway restarts, like the other sandbox partners, so a
/// payout in flight then can no longer be followed.
/// </summary>
public sealed class SandboxPayoutNetwork(SandboxBeneficiaryDirectory beneficiaries, AssetCatalog catalog, TimeProvider time) : IPayoutNetwork
{
    public const string ProviderName = "sandbox-payout-network";

    private readonly Dictionary<string, Instruction> _instructions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public string Name => ProviderName;

    public int PayoutCount
    {
        get
        {
            lock (_gate)
            {
                return _instructions.Count;
            }
        }
    }

    /// <summary>How long each network takes before it says whether a payout went through.</summary>
    public static TimeSpan ProcessingTime(PayoutRail rail) => rail switch
    {
        PayoutRail.Upi => TimeSpan.Zero,
        PayoutRail.Imps => TimeSpan.FromMinutes(1),
        PayoutRail.Rtgs => TimeSpan.FromMinutes(5),
        PayoutRail.Neft => TimeSpan.FromMinutes(30),
        _ => throw new ArgumentOutOfRangeException(nameof(rail), rail, "Unknown payout network."),
    };

    /// <summary>What each network charges for a payout, in rupees.</summary>
    public static decimal Charge(PayoutRail rail) => rail switch
    {
        PayoutRail.Upi => 0m,
        PayoutRail.Imps => 5m,
        PayoutRail.Rtgs => 25m,
        PayoutRail.Neft => 2m,
        _ => throw new ArgumentOutOfRangeException(nameof(rail), rail, "Unknown payout network."),
    };

    public Task<PayoutSent> SendAsync(PayoutRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Attempt, 1);
        var rupees = catalog.Get(AssetId.Fiat("INR"));
        if (request.Amount.Asset != rupees || !request.Amount.IsPositive)
        {
            throw new InvalidOperationException("The sandbox payout network pays only a positive amount of rupees.");
        }

        var beneficiary = beneficiaries.Describe(request.BeneficiaryReference)
            ?? throw new InvalidOperationException("The sandbox payout network does not know this beneficiary.");
        var kind = request.Rail == PayoutRail.Upi ? PayoutDestinationKind.UpiAddress : PayoutDestinationKind.BankAccount;
        if (beneficiary.Kind != kind)
        {
            throw new InvalidOperationException($"A {request.Rail} payout cannot go to a {beneficiary.Kind}.");
        }

        // The same payment and attempt always get the same reference, so asking again finds the payout that was sent.
        var reference = "UTR" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{request.PaymentId:N}\n{request.Attempt}")))[..12];
        lock (_gate)
        {
            if (!_instructions.TryGetValue(reference, out var instruction))
            {
                instruction = new Instruction(request, reference, time.GetUtcNow(), beneficiary.Behavior);
                _instructions[reference] = instruction;
            }

            return Task.FromResult(Sent(instruction, rupees));
        }
    }

    public Task<PayoutProgress> GetProgressAsync(string reference, CancellationToken cancellationToken)
    {
        Instruction instruction;
        lock (_gate)
        {
            instruction = _instructions.TryGetValue(reference, out var found)
                ? found
                : throw new InvalidOperationException("The sandbox payout network does not know this payout (it forgets everything when the gateway restarts).");
        }

        var due = instruction.InitiatedAt + ProcessingTime(instruction.Request.Rail);
        if (time.GetUtcNow() < due)
        {
            return Task.FromResult(new PayoutProgress(PayoutOutcome.Pending, null, null));
        }

        var failure = FailureOf(instruction);
        return Task.FromResult(failure is null
            ? new PayoutProgress(PayoutOutcome.Completed, due, null)
            : new PayoutProgress(PayoutOutcome.Failed, due, failure));
    }

    /// <summary>
    /// Every payout that went through, as the network's own report lists them, at the time the network says it did. One still on its
    /// way, or one that failed or came back, moved no money for good and is not listed.
    /// </summary>
    public IReadOnlyList<SettlementLine> Movements()
    {
        List<Instruction> instructions;
        lock (_gate)
        {
            instructions = [.. _instructions.Values];
        }

        var now = time.GetUtcNow();
        return [.. instructions
            .Select(instruction => (Instruction: instruction, Due: instruction.InitiatedAt + ProcessingTime(instruction.Request.Rail)))
            .Where(entry => entry.Due <= now && FailureOf(entry.Instruction) is null)
            .Select(entry => new SettlementLine(
                EntryKinds.RupeePayout, entry.Instruction.Reference, entry.Instruction.Request.PaymentId, entry.Instruction.Request.Amount, entry.Due))];
    }

    /// <summary>Why a payout fails, once its time is up: never for a normal account.</summary>
    private static string? FailureOf(Instruction instruction) => instruction.Behavior switch
    {
        PayoutBehavior.Returned => "BENEFICIARY_RETURNED",
        PayoutBehavior.FailsOnce when instruction.Request.Attempt == 1 => "NETWORK_TIMEOUT",
        _ => null,
    };

    private static PayoutSent Sent(Instruction instruction, Asset rupees) =>
        new(
            ProviderName,
            instruction.Reference,
            instruction.Request.BeneficiaryReference,
            new Money(Charge(instruction.Request.Rail), rupees),
            instruction.InitiatedAt);

    private sealed record Instruction(PayoutRequest Request, string Reference, DateTimeOffset InitiatedAt, PayoutBehavior Behavior);
}
