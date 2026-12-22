using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// A real store with chosen calls made to fail, and every call noted. It does what the store it wraps does, until a test asks
/// for one of its methods to fail (by name, every overload) and until it is asked to work again. Make one with
/// <see cref="FaultyStores.Intercept{T}"/> and find it again with <see cref="FaultyStores.ControlOf{T}"/>.
/// </summary>
/// <typeparam name="T">The interface the store is used through.</typeparam>
public class Faulty<T> : DispatchProxy
    where T : class
{
    private readonly ConcurrentDictionary<string, Func<object?[], Exception?>> _failing = new(StringComparer.Ordinal);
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
                var inner = (T)(registered.ImplementationInstance
                    ?? registered.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!));
                var proxy = DispatchProxy.Create<T, Faulty<T>>();
                ((Faulty<T>)(object)proxy).Inner = inner;
                return proxy;
            },
            registered.Lifetime));
    }

    /// <summary>The control of a store that was registered through <see cref="Intercept{T}"/>.</summary>
    public static Faulty<T> ControlOf<T>(T store)
        where T : class => (Faulty<T>)(object)store;
}
