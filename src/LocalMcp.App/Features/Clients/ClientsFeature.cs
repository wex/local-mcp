using System.Windows;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Clients;

/// <summary>The "Connect a client" page (WP 1K, 4A, SPEC 10): clients that start the bridge, and the HTTP transport.</summary>
internal sealed class ClientsFeature : IFeatureModule
{
    public string Title => "Clients";

    public int Order => 300;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddTransient<ClientsViewModel>();
        services.TryAddSingleton<IClientConfigLocations, DefaultClientConfigLocations>();
        services.TryAddSingleton<IClipboardService, WpfClipboardService>();
        services.TryAddSingleton<IConfirmationPrompt, MessageBoxConfirmationPrompt>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        // Created here, on the UI thread, and disposed by the view when it unloads: it
        // follows the listener and the token store through events.
        var http = ActivatorUtilities.CreateInstance<HttpClientsViewModel>(services);
        _ = http.LoadAsync();
        return new ClientsView(services.GetRequiredService<ClientsViewModel>(), http);
    }
}
