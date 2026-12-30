using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// A real store with chosen calls made to fail or to wait for ever, and every call noted. It does what the store it wraps does, until a
/// test asks for one of its methods to fail (by name, every overload) and until it is asked to work again. Make one with
/// <see cref="FaultyStores.Intercept{T}"/> and find it again with <see cref="FaultyStores.ControlOf{T}"/>.
/// </summary>
/// <typeparam name="T">The interface the store is used through.</typeparam>
public class Faulty<T> : DispatchProxy
    where T : class
{
    private readonly ConcurrentDictionary<string, Func<object?[], Exception?>> _failing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _hanging = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Method, object?[] Arguments)> _calls = new();

    internal T? Inner { get; set; }

    /// <summary>Every call to <paramref name="method"/> throws until <see cref="Mend"/>.</summary>
    public void Fail(string method) => Fail(method, () => new InvalidOperationException($"{method} was made to fail by the test."));

    /// <summary>Every call to <paramref name="method"/> throws the error <paramref name="error"/> makes, until <see cref="Mend"/>.</summary>
    public void Fail(string method, Func<Exception> error)
    {
        ArgumentNullException.ThrowIfNull(error);
        _failing[method] = _ => error();
    }

    /// <summary>Calls to <paramref name="method"/> whose arguments <paramref name="when"/> picks throw, until <see cref="Mend"/>.</summary>
    public void FailWhen(string method, Func<object?[], bool> when)
    {
        ArgumentNullException.ThrowIfNull(when);
        _failing[method] = arguments => when(arguments) ? new InvalidOperationException($"{method} was made to fail by the test.") : null;
    }

    public void Mend(string method) => _failing.TryRemove(method, out _);

    /// <summary>
    /// Every call to <paramref name="method"/> waits for an answer that never comes, and ends only when the token it was given is
    /// cancelled. The task returned is done as soon as a call is waiting.
    /// </summary>
    public Task Hang(string method) =>
        _hanging.GetOrAdd(method, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>How many times <paramref name="method"/> was called, failed or not.</summary>
    public int CountOf(string method) => _calls.Count(call => call.Method == method);

    /// <summary>The arguments of each call to <paramref name="method"/>, in order.</summary>
    public IReadOnlyList<object?[]> ArgumentsOf(string method) => [.. _calls.Where(call => call.Method == method).Select(call => call.Arguments)];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        _calls.Enqueue((targetMethod.Name, args ?? []));
        if (_failing.TryGetValue(targetMethod.Name, out var failure) && failure(args ?? []) is { } error)
        {
            throw error;
        }

        if (_hanging.TryGetValue(targetMethod.Name, out var waiting))
        {
            var answer = NeverAnswering(targetMethod.ReturnType, args!.OfType<CancellationToken>().Single());
            waiting.TrySetResult();
            return answer;
        }

        try
        {
            return targetMethod.Invoke(Inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    /// <summary>A task of the type the call returns, a <see cref="Task{TResult}"/>, that never has a result.</summary>
    private static object? NeverAnswering(Type returned, CancellationToken cancellationToken) =>
        typeof(Faulty<T>).GetMethod(nameof(NeverAsync), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(returned.GenericTypeArguments.Single())
            .Invoke(null, [cancellationToken]);

    private static async Task<TResult> NeverAsync<TResult>(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new UnreachableException();
    }
}

internal static class FaultyStores
{
    /// <summary>
    /// Registers the host's own <typeparamref name="T"/> again behind a <see cref="Faulty{T}"/>: what the host would have
    /// built is built as before and wrapped, so everything works as usual until a test makes a call fail.
    /// </summary>
    public static void Intercept<T>(this IServiceCollection services)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        var registered = services.Last(descriptor => descriptor.ServiceType == typeof(T));
        services.Remove(registered);
        services.Add(ServiceDescriptor.Describe(
            typeof(T),
            provider =>
            {
                return Wrap((T)(registered.ImplementationInstance
                    ?? registered.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!)));
            },
            registered.Lifetime));
    }

    /// <summary>
    /// Puts the network that cards are paid through behind a <see cref="Faulty{T}"/>, for the payments themselves. The other networks stay as they
    /// are. <see cref="CardNetworkOf"/> finds it again.
    /// </summary>
    public static void InterceptTheCardNetwork(this IServiceCollection services) =>
        services.AddSingleton(provider => new PaymentRailSet(
            provider.GetServices<IPaymentRail>().Select(rail => rail.Method == PaymentMethod.Card ? Wrap(rail) : rail)));

    public static Faulty<IPaymentRail> CardNetworkOf(this WebApplicationFactory<Program> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return ControlOf(host.Services.GetRequiredService<PaymentRailSet>().Require(PaymentMethod.Card));
    }

    /// <summary>The control of a store that was registered through <see cref="Intercept{T}"/>.</summary>
    public static Faulty<T> ControlOf<T>(T store)
        where T : class => (Faulty<T>)(object)store;

    private static T Wrap<T>(T inner)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Faulty<T>>();
        ((Faulty<T>)(object)proxy).Inner = inner;
        return proxy;
    }
}
