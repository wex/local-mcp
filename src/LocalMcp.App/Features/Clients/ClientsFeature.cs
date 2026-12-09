using System.Windows;
using LocalMcp.App.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Clients;

/// <summary>The "Connect a client" page (WP 1K, SPEC 10).</summary>
internal sealed class ClientsFeature : IFeatureModule
{
    public string Title => "Clients";

    public int Order => 300;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<ClientsViewModel>();
        services.TryAddSingleton<IClientConfigLocations, DefaultClientConfigLocations>();
        services.TryAddSingleton<IClipboardService, WpfClipboardService>();
    }

    public FrameworkElement CreateView(IServiceProvider services) =>
        new ClientsView(services.GetRequiredService<ClientsViewModel>());
}
