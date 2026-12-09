using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.App.Composition;

/// <summary>
/// Builds the app's host. This is the only place the components are wired together, and it
/// does so by discovery, so work packages never edit it (PLAN 1). Integration steps may.
/// </summary>
public static class AppComposition
{
    /// <summary>Assemblies scanned for <see cref="Core.Contracts.IServiceModule"/>.</summary>
    public static System.Reflection.Assembly[] ModuleAssemblies =>
    [
        typeof(ServiceModules).Assembly,                    // LocalMcp.Core
        typeof(Server.ServerAssembly).Assembly,             // LocalMcp.Server
        typeof(Scripting.ScriptingAssembly).Assembly,       // LocalMcp.Scripting
        typeof(AppComposition).Assembly,                    // LocalMcp.App
    ];

    public static IHost BuildHost(string[] args, Action<IServiceCollection>? overrides = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ApplicationName = "LocalMcp",
            DisableDefaults = false,
        });

        // Test or integration overrides go first: modules use TryAdd for defaults.
        overrides?.Invoke(builder.Services);

        builder.Services.AddServiceModules(ModuleAssemblies);

        var features = FeatureCatalog.Discover(typeof(AppComposition).Assembly);
        builder.Services.AddSingleton<IReadOnlyList<IFeatureModule>>(features);
        foreach (var feature in features)
        {
            feature.ConfigureServices(builder.Services);
        }

        builder.Services.AddSingleton<Shell.MainWindowViewModel>();
        builder.Services.AddSingleton<Shell.MainWindow>();

        return builder.Build();
    }
}
