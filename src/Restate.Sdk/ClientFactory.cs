using System.Collections.Immutable;
using System.ComponentModel;

namespace Restate.Sdk;

/// <summary>
///     Registry for generated typed client factories.
///     Source generators register their factory at module initialization time.
///     Every assembly with services registers one, and a client comes from the first that knows it.
///     Registration replaces the list as a whole, so invocations read it without a lock.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ClientFactory
{
    private static ImmutableArray<Func<Context, Type, string?, SendOptions?, object?>> _factories = [];

    /// <summary>
    ///     Registers a factory that creates typed clients for the given interface type.
    ///     Called by generated code.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(Func<Context, Type, string?, SendOptions?, object?> factory)
    {
        ImmutableInterlocked.Update(ref _factories, static (all, one) => all.Add(one), factory);
    }

    internal static TClient Create<TClient>(Context context, string? key = null, SendOptions? options = null)
        where TClient : class
    {
        foreach (var factory in _factories)
            if (factory(context, typeof(TClient), key, options) is TClient typed)
                return typed;

        throw new NotSupportedException(
            $"No typed client registered for {typeof(TClient).Name}. " +
            "Ensure the source generator is enabled.");
    }
}