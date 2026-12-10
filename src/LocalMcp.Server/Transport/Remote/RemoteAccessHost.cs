using System.Net.Sockets;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>
/// The remote listener (decision 0001, 4.3) as a hosted service, next to the pipe and the local
/// HTTP listener, which it leaves alone. It follows <see cref="IRemoteAccessSettings"/>: off by
/// default; when the user turns remote access on, or changes its settings, it (re)starts a
/// <see cref="RemoteMcpEndpoint"/>; turning it off is the kill switch, which stops the listener
/// and ends every remote app session at once. Revoking a remote token
/// (<see cref="IClientTokenStore.Changed"/>) or an OAuth client
/// (<see cref="IOAuthClientStore.Changed"/>) ends that principal's app session.
/// </summary>
/// <remarks>
/// A listener that cannot start (port in use) does not stop the app: the reason is in
/// <see cref="RemoteAccessStatus"/>. In a host without the Core clients module (the server's
/// unit tests) there are no settings, and remote access stays off.
/// </remarks>
internal sealed partial class RemoteAccessHost : IHostedService, IAsyncDisposable
{
    private readonly IRemoteAccessSettings? _settings;
    private readonly IClientTokenStore? _tokens;
    private readonly IOAuthClientStore? _oauthClients;
    private readonly IRemoteAuthExtension? _extension;
    private readonly McpSessionRunner _runner;
    private readonly RemoteAccessStatus _status;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<RemoteAccessHost> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private RemoteMcpEndpoint? _endpoint;
    private RemoteAccessOptions? _running;
    private bool _started;
    private bool _stopped;
    private int _disposed;

    public RemoteAccessHost(
        IEnumerable<IRemoteAccessSettings> settings,
        IEnumerable<IClientTokenStore> tokens,
        IEnumerable<IOAuthClientStore> oauthClients,
        IEnumerable<IRemoteAuthExtension> extensions,
        McpSessionRunner runner,
        RemoteAccessStatus status,
        ILoggerFactory loggerFactory,
        TimeProvider time)
    {
        _settings = settings.LastOrDefault();
        _tokens = tokens.LastOrDefault();
        _oauthClients = oauthClients.LastOrDefault();
        _extension = extensions.LastOrDefault();
        _runner = runner;
        _status = status;
        _loggerFactory = loggerFactory;
        _time = time;
        _logger = loggerFactory.CreateLogger<RemoteAccessHost>();
        Lockout = new FailedAuthLockout(time);
        Lockout.Locked += (_, _) => _status.SetLockedUntil(Lockout.LockedUntil);
    }

    /// <summary>The failed-authentication lockout; it outlives listener restarts.</summary>
    public FailedAuthLockout Lockout { get; }

    /// <summary>The port the listener is bound to, or null when it is not running.</summary>
    public int? ListeningPort => _endpoint?.Port;

    /// <summary>The running listener's app sessions, or null when it is not running.</summary>
    internal RemoteSessionManager? Sessions => _endpoint?.Sessions;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_settings is null || _tokens is null)
        {
            return;
        }

        _settings.Changed += OnSettingsChanged;
        _tokens.Changed += OnCredentialsChanged;
        if (_oauthClients is not null)
        {
            _oauthClients.Changed += OnCredentialsChanged;
        }

        _started = true;
        await ApplyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started)
        {
            return;
        }

        _settings!.Changed -= OnSettingsChanged;
        _tokens!.Changed -= OnCredentialsChanged;
        if (_oauthClients is not null)
        {
            _oauthClients.Changed -= OnCredentialsChanged;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopped = true;
            await StopEndpointAsync().ConfigureAwait(false);
            _status.Set(RemoteAccessState.Off, null, null, "Remote access is off.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>Brings the listener in line with the current settings. Serialised; safe to call at any time.</summary>
    internal async Task ApplyAsync(CancellationToken cancellationToken)
    {
        if (_settings is null || _tokens is null)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped)
            {
                return;
            }

            var wanted = _settings.Current;

            // The lockout thresholds apply live: they never restart the listener or end sessions.
            if (wanted.Check().Count == 0)
            {
                Lockout.Configure(wanted.MaxFailedAuth, wanted.FailedAuthWindow, wanted.LockDuration);
            }

            if (!wanted.Enabled || wanted.PublicBaseUrl is null || wanted.Check().Count > 0)
            {
                await StopEndpointAsync().ConfigureAwait(false);
                _status.Set(
                    RemoteAccessState.Off,
                    null,
                    null,
                    _settings.Problem ?? "Remote access is off. Cloud clients cannot reach this computer; local clients are not affected.");
                return;
            }

            if (_endpoint is not null && SameOptions(wanted, _running))
            {
                return;
            }

            await StopEndpointAsync().ConfigureAwait(false);
            var sessions = new RemoteSessionManager(_runner, _time, wanted.IdleTimeout, _logger);
            try
            {
                _endpoint = await RemoteMcpEndpoint.StartAsync(
                    wanted, sessions, _tokens, _extension, Lockout, _runner, _loggerFactory, _time, cancellationToken).ConfigureAwait(false);
                _running = wanted;
                var publicEndpoint = _endpoint.Guard.Resource.AbsoluteUri;
                var local = RemoteMcpEndpoint.LocalUrl(wanted.Port);
                _status.Set(
                    RemoteAccessState.Listening,
                    publicEndpoint,
                    local,
                    $"Remote access is on at {publicEndpoint}. Point the tunnel at {local} (this computer only).");
            }
            catch (Exception ex) when (ex is IOException or SocketException or AddressInUseException or InvalidOperationException)
            {
                await sessions.CloseAsync().ConfigureAwait(false);
                LogStartFailed(ex, wanted.Port);
                _status.Set(
                    RemoteAccessState.Failed,
                    null,
                    null,
                    $"Remote access could not start on port {wanted.Port}: the port may be in use by another program. Choose another port.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends the app sessions of remote tokens and OAuth clients that no longer exist.</summary>
    internal async Task EndRevokedSessionsAsync()
    {
        var sessions = _endpoint?.Sessions;
        if (sessions is null || sessions.Count == 0)
        {
            return;
        }

        var principals = sessions.Principals();
        HashSet<Guid>? tokens = null;
        HashSet<Guid>? oauth = null;
        if (principals.Any(p => p.Source == RemoteRequestGuard.Source.Token))
        {
            tokens = (await _tokens!.ListAsync().ConfigureAwait(false))
                .Where(t => t.Kind == ClientTokenKind.Remote)
                .Select(t => t.Id)
                .ToHashSet();
        }

        if (_oauthClients is not null && principals.Any(p => p.Source == RemoteRequestGuard.Source.OAuth))
        {
            oauth = (await _oauthClients.ListAsync().ConfigureAwait(false)).Select(c => c.Id).ToHashSet();
        }

        await sessions.EndWhereAsync(
            (principal, source) => source switch
            {
                RemoteRequestGuard.Source.Token => tokens is not null && !tokens.Contains(principal.Id),
                RemoteRequestGuard.Source.OAuth => oauth is not null && !oauth.Contains(principal.Id),
                _ => false,
            },
            "its credential was revoked").ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the running listener already serves <paramref name="a"/>. Only what the listener is
    /// built from counts: the lockout thresholds (<see cref="FailedAuthLockout.Configure"/>) and the
    /// extra redirect hosts (read at every OAuth request) change without a restart.
    /// </summary>
    private static bool SameOptions(RemoteAccessOptions a, RemoteAccessOptions? b) =>
        b is not null
        && a.Enabled == b.Enabled
        && a.Port == b.Port
        && a.IdleTimeout == b.IdleTimeout
        && string.Equals(a.PublicBaseUrl, b.PublicBaseUrl, StringComparison.Ordinal)
        && a.AllowedHostRewrites.SequenceEqual(b.AllowedHostRewrites, StringComparer.Ordinal);

    private async Task StopEndpointAsync()
    {
        var endpoint = _endpoint;
        _endpoint = null;
        _running = null;
        if (endpoint is not null)
        {
            await endpoint.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => _ = RunInBackgroundAsync(() => ApplyAsync(CancellationToken.None));

    private void OnCredentialsChanged(object? sender, EventArgs e) => _ = RunInBackgroundAsync(EndRevokedSessionsAsync);

    private async Task RunInBackgroundAsync(Func<Task> work)
    {
        try
        {
            await Task.Run(work).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // An event handler must not crash the app; the failure is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogBackgroundFailed(ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The remote listener could not start on port {Port}.")]
    private partial void LogStartFailed(Exception exception, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "Updating the remote listener failed.")]
    private partial void LogBackgroundFailed(Exception exception);
}
