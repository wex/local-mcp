using System.Reflection;

namespace LocalMcp.App.Composition;

/// <summary>Finds <see cref="IFeatureModule"/> implementations.</summary>
public static class FeatureCatalog
{
    public static IReadOnlyList<IFeatureModule> Discover(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        return assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IFeatureModule).IsAssignableFrom(t))
            .Select(t => (IFeatureModule)Activator.CreateInstance(t, nonPublic: true)!)
            .OrderBy(m => m.Order)
            .ThenBy(m => m.Title, StringComparer.Ordinal)
            .ToList();
    }
}
