namespace FiatCryptoGateway.Tests;

/// <summary>What a call that gets no answer throws in a test, made when the call is.</summary>
internal static class Failures
{
    /// <summary>The call fails with an error of this type.</summary>
    public static Func<Exception> Of(Type error) => () => (Exception)Activator.CreateInstance(error)!;

    /// <summary>The call is still waiting for its answer when the caller, who holds <paramref name="caller"/>, gives up.</summary>
    public static Func<Exception> GivenUpBy(CancellationTokenSource caller) => () =>
    {
        caller.Cancel();
        return new OperationCanceledException(caller.Token);
    };
}
