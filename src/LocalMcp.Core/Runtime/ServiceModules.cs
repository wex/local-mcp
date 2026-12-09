using System.Reflection;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Runtime;

/// <summary>Discovers and runs <see cref="IServiceModule"/> implementations.</summary>
public static class ServiceModules
{
    /// <summary>Registers every <see cref="IServiceModule"/> found in <paramref name="assemblies"/>, in a stable order.</summary>
    public static IServiceCollection AddServiceModules(this IServiceCollection services, params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        foreach (var type in FindModuleTypes(assemblies))
        {
            var module = (IServiceModule)Activator.CreateInstance(type, nonPublic: true)!;
            module.Register(services);
        }

        return services;
    }

    /// <summary>Module types in <paramref name="assemblies"/>, ordered by full name so registration order is deterministic.</summary>
    public static IReadOnlyList<Type> FindModuleTypes(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        return assemblies
            .Distinct()
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IServiceModule).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
    }
}
