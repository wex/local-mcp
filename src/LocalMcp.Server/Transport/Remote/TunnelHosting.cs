using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>The remote listener as the tunnel sees it (WP 6A): <see cref="RemoteAccessStatus"/> read through <see cref="IRemoteListenerState"/>.</summary>
internal sealed class RemoteListenerState : IRemoteListenerState, IDisposable
{
    private readonly RemoteAccessStatus _status;

    public RemoteListenerState(RemoteAccessStatus status)
    {
        _status = status;
        _status.Changed += OnChanged;
    }

    public event EventHandler? Changed;

    public bool IsListening => _status.State == RemoteAccessState.Listening;

    public bool HasFailed => _status.State == RemoteAccessState.Failed;

    public void Dispose() => _status.Changed -= OnChanged;

    private void OnChanged(object? sender, EventArgs e) => Changed?.Invoke(this, e);
}

/// <summary>
/// Attaches <see cref="ITunnelService"/> to the host: it starts following remote access when
/// the app starts and stops the agent when the app stops (the agent's job object also kills
/// it if the app dies). Registered after <see cref="RemoteAccessHost"/>, so the remote listener
/// starts first.
/// </summary>
internal sealed class TunnelHostedService(IEnumerable<ITunnelService> tunnels) : IHostedService
{
    private readonly ITunnelService? _tunnel = tunnels.LastOrDefault();

    public Task StartAsync(CancellationToken cancellationToken) =>
        _tunnel?.AttachAsync(cancellationToken) ?? Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) =>
        _tunnel?.DetachAsync(cancellationToken) ?? Task.CompletedTask;
}

/// <summary>Registers the listener state for the tunnel and the hosted service that runs it (WP 6A).</summary>
internal sealed class TunnelHostingModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<RemoteAccessStatus>();
        services.TryAddSingleton<IRemoteListenerState, RemoteListenerState>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TunnelHostedService>());
    }
}
