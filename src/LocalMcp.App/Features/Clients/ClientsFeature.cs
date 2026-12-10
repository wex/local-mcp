using System.Windows;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Tunnel;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;
using LocalMcp.App.Shell.Tray;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The "Connect a client" page (WP 1K, 4A, 5D, 6E, SPEC 10): clients that start the bridge, the
/// HTTP transport and remote access for cloud clients, with the tunnel panel (WP 6A).
/// </summary>
internal sealed class ClientsFeature : IFeatureModule
{
    public string Title => T.Get("Clients.Title");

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
        services.TryAddSingleton<IExternalLauncher, ShellExternalLauncher>();
    }

    public FrameworkElement CreateView(IServiceProvider services) => CreateClientsView(services);

    /// <summary>The page; internal so tests can check what it contains.</summary>
    internal static ClientsView CreateClientsView(IServiceProvider services)
    {
        // Created here, on the UI thread, and disposed by the view when it unloads: they
        // follow the listeners, the stores and the pairing window through events.
        var http = ActivatorUtilities.CreateInstance<HttpClientsViewModel>(services);
        _ = http.LoadAsync();

        // Remote access needs its settings store (WP 5A); the policy and OAuth client stores
        // (WP 5B, 5C) and the tunnel (WP 6A) are optional and taken when registered.
        RemoteAccessViewModel? remote = null;
        FrameworkElement? tunnel = null;
        if (services.GetService<IRemoteAccessSettings>() is not null)
        {
            remote = ActivatorUtilities.CreateInstance<RemoteAccessViewModel>(services);
            _ = remote.LoadAsync();
            tunnel = TunnelPanel.Create(services);
        }

        return new ClientsView(services.GetRequiredService<ClientsViewModel>(), http, remote, tunnel);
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
