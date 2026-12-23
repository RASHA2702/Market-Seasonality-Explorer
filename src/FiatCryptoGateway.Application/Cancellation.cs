namespace FiatCryptoGateway.Application;

/// <summary>Tells a call that was given up by its caller from one that gave up by itself.</summary>
public static class Cancellation
{
    /// <summary>
    /// Whether <paramref name="exception"/> means that the caller itself gave up. Only the caller's own token,
    /// <paramref name="cancellationToken"/>, can tell: the type of the exception cannot, because <see cref="HttpClient"/> reports its own
    /// timeout as a <see cref="TaskCanceledException"/> too. Nobody asked for that one: the partner did not answer, and it is handled as
    /// any other failure. Code that catches every failure lets through only what this picks out:
    /// <c>catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))</c>.
    /// </summary>
    public static bool IsCancellationBy(this Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
}
