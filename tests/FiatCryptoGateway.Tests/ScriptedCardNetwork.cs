using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>The sandbox's card network, which writes down what it is asked and can be made to fail.</summary>
internal sealed class ScriptedCardNetwork(TimeProvider time) : IPaymentRail
{
    private readonly SandboxCardRail _rail = new(time);

    public List<string> Asked { get; } = [];

    /// <summary>What it answers instead of its own answer when a card is used.</summary>
    public RailResponse? Answer { get; set; }

    /// <summary>What it answers instead of its own answer when a code is typed.</summary>
    public RailResponse? AnswerToCode { get; set; }

    /// <summary>The country it says every card is from. Its own list says it while this is empty.</summary>
    public string? Country { get; set; } = string.Empty;

    /// <summary>What happens while it is asked about a card or a code.</summary>
    public Func<Task>? WhileAsked { get; set; }

    /// <summary>What happens, once, while it takes money.</summary>
    public Func<Task>? WhileCapturing { get; set; }

    public bool FailCaptures { get; set; }

    public string? FailCaptureOf { get; set; }

    public bool FailRefunds { get; set; }

    public string? FailRefundOf { get; set; }

    /// <summary>What happens while it gives money back.</summary>
    public Action? WhileRefunding { get; set; }

    /// <summary>When it says that it took money or gave it back, if its clock is not the gateway's.</summary>
    public DateTimeOffset? Clock { get; set; }

    public string Name => _rail.Name;

    public PaymentMethod Method => _rail.Method;

    public bool IsSandbox => true;

    public InstrumentCheck Check(PaymentInstrumentInput input, DateTimeOffset now) =>
        _rail.Check(input, now) is { Instrument: { } card } check && Country != string.Empty
            ? InstrumentCheck.Accept(new PaymentInstrument(card.Method, card.Label, card.Brand, card.Last4, Country))
            : _rail.Check(input, now);

    public async Task<RailResponse> StartAsync(RailPaymentRequest request, CancellationToken cancellationToken)
    {
        Assert.Equal(request.AttemptId, request.OrderId);
        Asked.Add($"start {request.AttemptId:N} {request.Amount}");
        if (WhileAsked is { } happens)
        {
            await happens();
        }

        return Answer ?? await _rail.StartAsync(request, cancellationToken);
    }

    public async Task<RailResponse> CompleteAuthenticationAsync(
        string railReference, AuthenticationResponse response, CancellationToken cancellationToken)
    {
        Asked.Add($"code {railReference}");
        if (WhileAsked is { } happens)
        {
            await happens();
        }

        return AnswerToCode ?? await _rail.CompleteAuthenticationAsync(railReference, response, cancellationToken);
    }

    public async Task<DateTimeOffset> CaptureAsync(string railReference, Money amount, CancellationToken cancellationToken)
    {
        if (FailCaptures || railReference == FailCaptureOf)
        {
            throw new HttpRequestException("unreachable");
        }

        Asked.Add($"capture {railReference} {amount}");
        if (WhileCapturing is { } happens)
        {
            WhileCapturing = null;
            await happens();
        }

        var takenAt = await _rail.CaptureAsync(railReference, amount, cancellationToken);
        return Clock ?? takenAt;
    }

    public async Task<DateTimeOffset> RefundAsync(string railReference, Money amount, string idempotencyKey, CancellationToken cancellationToken)
    {
        if (FailRefunds || railReference == FailRefundOf)
        {
            throw new HttpRequestException("unreachable");
        }

        WhileRefunding?.Invoke();
        Asked.Add($"refund {railReference} {amount} {idempotencyKey}");
        var returnedAt = await _rail.RefundAsync(railReference, amount, idempotencyKey, cancellationToken);
        return Clock ?? returnedAt;
    }
}
