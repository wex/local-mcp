using System.Windows;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Shell;
using LocalMcp.App.Shell.Tray;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The "Connect a client" page (WP 1K, 4A, 5D, SPEC 10): clients that start the bridge, the
/// HTTP transport and remote access for cloud clients.
/// </summary>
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
        services.TryAddSingleton<IReachabilityProbe, HttpReachabilityProbe>();
        services.TryAddSingleton<IRemoteAccessNotice, FileRemoteAccessNotice>();
        services.TryAddSingleton<IRemoteAccessPage, ShellRemoteAccessPage>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        // Created here, on the UI thread, and disposed by the view when it unloads: they
        // follow the listeners, the stores and the pairing window through events.
        var http = ActivatorUtilities.CreateInstance<HttpClientsViewModel>(services);
        _ = http.LoadAsync();

        // Remote access needs its settings store (WP 5A); the policy and OAuth client stores
        // (WP 5B, 5C) are optional and taken when registered.
        RemoteAccessViewModel? remote = null;
        if (services.GetService<IRemoteAccessSettings>() is not null)
        {
            remote = ActivatorUtilities.CreateInstance<RemoteAccessViewModel>(services);
            _ = remote.LoadAsync();
        }

        return new ClientsView(services.GetRequiredService<ClientsViewModel>(), http, remote);
    }
}

/// <summary>Opens the main window on the Clients page, for the tray's remote access item.</summary>
internal sealed class ShellRemoteAccessPage(IServiceProvider services) : IRemoteAccessPage
{
    public void Show()
    {
        services.GetService<IShellCommands>()?.ShowMainWindow();
        services.GetService<MainWindowViewModel>()?.NavigateTo<ClientsFeature>();
    }
}
