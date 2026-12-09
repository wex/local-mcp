using LocalMcp.App.Composition;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Composition;

public sealed class CompositionTests
{
    [Fact]
    public void Features_are_discovered_in_order()
    {
        var features = FeatureCatalog.Discover(typeof(AppComposition).Assembly);
        Assert.Contains(features, f => f.Title == "About");
        Assert.Equal(features.OrderBy(f => f.Order), features);
    }

    [Fact]
    public void Host_builds_with_overrides()
    {
        var paths = AppPaths.ForTemp();
        using var host = AppComposition.BuildHost([], s => s.AddSingleton(paths));
        Assert.Same(paths, host.Services.GetRequiredService<AppPaths>());
        Assert.NotEmpty(host.Services.GetRequiredService<IReadOnlyList<IFeatureModule>>());
    }
}
