using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Identity;

namespace Restate.Sdk.Hosting;

/// <summary>
///     Extension methods for registering Restate services with dependency injection.
/// </summary>
public static class RestateServiceCollectionExtensions
{
    /// <summary>
    ///     Adds Restate services to the dependency injection container. Call it as often as you need:
    ///     each call adds to the services of the earlier ones. A class with the service name of an
    ///     earlier one replaces it.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two classes in one call have the same service name.</exception>
    /// <seealso href="https://beshoyhindy.github.io/restate-sdk-dotnet/guide/hosting.html#aspnet-core">Hosting guide</seealso>
    [RequiresUnreferencedCode("AddRestate uses reflection-based DI registration.")]
    public static IServiceCollection AddRestate(
        this IServiceCollection services,
        Action<RestateOptions> configure
    )
    {
        var options = new RestateOptions();
        configure(options);

        AddDefinitions(services, options.ServiceTypes.Select(ServiceRegistry.GetDefinition));
        if (!TryMergeTelemetry(services, options.Telemetry))
            services.TryAddSingleton(options.Telemetry);

        if (options.IdentityKeys.Count > 0)
            services.AddSingleton(RequestIdentityVerifier.FromKeys(options.IdentityKeys));

        foreach (var type in options.ServiceTypes)
            services.TryAddScoped(type);

        return services;
    }

    /// <summary>
    ///     Registers Restate services using pre-built <see cref="ServiceDefinition" /> instances.
    ///     This method is AOT-safe and is called by the source-generated <c>AddRestateGenerated()</c> extension.
    ///     Unlike <see cref="AddRestate" />, this overload does not use reflection and is compatible with NativeAOT publishing.
    ///     Service type DI registration is handled by the generated code using generic <c>TryAddScoped&lt;T&gt;()</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="definitions">Service definitions resolved from the source-generated registry.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IServiceCollection AddRestateAot(
        this IServiceCollection services,
        ServiceDefinition[] definitions
    )
    {
        AddDefinitions(services, definitions);

        return services;
    }

    /// <summary>
    ///     Turns on in the telemetry options of an earlier call what these turn on. Returns false when
    ///     there are none, or when a factory creates them.
    /// </summary>
    internal static bool TryMergeTelemetry(IServiceCollection services, RestateTelemetryOptions telemetry)
    {
        if (FindInstance<RestateTelemetryOptions>(services) is not { } earlier)
            return false;

        earlier.EnableOperationActivities |= telemetry.EnableOperationActivities;
        return true;
    }

    /// <summary>
    ///     Replaces the registry with one that also holds <paramref name="definitions" />. They take the
    ///     place of earlier ones with the same name, so that a test can replace a service of the app.
    /// </summary>
    private static void AddDefinitions(IServiceCollection services, IEnumerable<ServiceDefinition> definitions)
    {
        var added = definitions.Distinct().ToList();
        var names = added.Select(definition => definition.Name).ToHashSet(StringComparer.Ordinal);
        var earlier = FindInstance<ServiceRegistry>(services)?.Services ?? [];
        var registry = new ServiceRegistry();
        foreach (var definition in earlier.Where(definition => !names.Contains(definition.Name)).Concat(added))
            registry.Register(definition);
        registry.Freeze();

        services.Replace(ServiceDescriptor.Singleton(registry));
        services.TryAddSingleton<InvocationHandler>();
    }

    private static T? FindInstance<T>(IServiceCollection services) where T : class
    {
        return services.LastOrDefault(service => service.ServiceType == typeof(T) && !service.IsKeyedService)
            ?.ImplementationInstance as T;
    }
}
