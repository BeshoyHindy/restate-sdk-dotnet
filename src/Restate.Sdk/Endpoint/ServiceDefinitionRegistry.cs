using System.ComponentModel;

namespace Restate.Sdk.Endpoint;

/// <summary>
///     Registry for generated service definitions.
///     Source generators register service definitions at module initialization time.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ServiceDefinitionRegistry
{
    private static readonly Lock SyncRoot = new();
    private static Dictionary<Type, ServiceDefinition>? _definitions;

    /// <summary>
    ///     Registers a pre-built service definition for a given implementation type.
    ///     Called by generated code.
    /// </summary>
    public static void Register<TService>(ServiceDefinition definition)
    {
        lock (SyncRoot)
        {
            _definitions ??= [];
            _definitions[typeof(TService)] = definition;
        }
    }

    /// <summary>
    ///     Gets the service definition for <typeparamref name="TService" />.
    ///     Called by source-generated AOT registration code.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     Thrown when no definition is found for <typeparamref name="TService" />.
    /// </exception>
    public static ServiceDefinition Get<TService>()
    {
        lock (SyncRoot)
        {
            if (_definitions is not null && _definitions.TryGetValue(typeof(TService), out var def))
                return def;
        }

        throw NoGeneratedCode(typeof(TService));
    }

    internal static InvalidOperationException NoGeneratedCode(Type serviceType)
    {
        if (!serviceType.IsDefined(typeof(ServiceAttribute), false) &&
            !serviceType.IsDefined(typeof(VirtualObjectAttribute), false) &&
            !serviceType.IsDefined(typeof(WorkflowAttribute), false))
            return new InvalidOperationException(
                $"The class '{serviceType.FullName}' is not a Restate service, because it has no [Service], " +
                "[VirtualObject] or [Workflow] of its own. Put one of them on the class, and [Handler] on its methods.");

        return new InvalidOperationException(
            $"There is no generated code for the service '{serviceType.FullName}'. It has to be a C# class, not a record, " +
            "with [Service], [VirtualObject] or [Workflow]. The class has to be public, not abstract and not inside " +
            "another type. It needs a public method of its own with [Handler] or [SharedHandler]. Its project needs its " +
            "own reference to the package Restate.Sdk. The build reports more with a warning that starts with RESTATE, " +
            "or with CS8785.");
    }

    internal static ServiceDefinition? TryGet(Type implementationType)
    {
        lock (SyncRoot)
        {
            if (_definitions is null)
                return null;
            _definitions.TryGetValue(implementationType, out var def);
            return def;
        }
    }
}
