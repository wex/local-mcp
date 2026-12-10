using System.Net.Sockets;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Transport.Http;

/// <summary>
/// The Streamable HTTP transport (SPEC 4.1) as a hosted service of the app's host, next to the
/// pipe listener, which it leaves alone. It follows <see cref="IHttpTransportSettings"/>:
/// off by default; when the user turns HTTP on, or changes the port or idle timeout, it
/// (re)starts a <see cref="LoopbackMcpEndpoint"/>; when they turn it off, it stops it and ends
/// its sessions. When a client token is revoked, that token's sessions end.
/// </summary>
/// <remarks>
/// A listener that cannot start (port in use) does not stop the app: the reason is in
/// <see cref="HttpTransportStatus"/> for the Clients page. In a host without the Core clients
/// module (the server's unit tests) there are no settings, and HTTP stays off.
/// </remarks>
internal sealed partial class HttpTransportHost : IHostedService, IAsyncDisposable
{
    private readonly IHttpTransportSettings? _settings;
    private readonly IClientTokenStore? _tokens;
    private readonly McpSessionRunner _runner;
    private readonly HttpTransportStatus _status;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<HttpTransportHost> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LoopbackMcpEndpoint? _endpoint;
    private HttpTransportOptions? _running;
    private bool _started;
    private bool _stopped;
    private int _disposed;

    public HttpTransportHost(
        IEnumerable<IHttpTransportSettings> settings,
        IEnumerable<IClientTokenStore> tokens,
        McpSessionRunner runner,
        HttpTransportStatus status,
        ILoggerFactory loggerFactory,
        TimeProvider time)
    {
        _settings = settings.LastOrDefault();
        _tokens = tokens.LastOrDefault();
        _runner = runner;
        _status = status;
        _loggerFactory = loggerFactory;
        _time = time;
        _logger = loggerFactory.CreateLogger<HttpTransportHost>();
    }

    /// <summary>The port the listener is bound to, or null when it is not running.</summary>
    public int? ListeningPort => _endpoint?.Port;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_settings is null || _tokens is null)
        {
            return;
        }

        _settings.Changed += OnSettingsChanged;
        _tokens.Changed += OnTokensChanged;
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
        _tokens!.Changed -= OnTokensChanged;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopped = true;
            await StopEndpointAsync().ConfigureAwait(false);
            _status.Set(HttpTransportState.Off, null, "HTTP is off.");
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
            if (!wanted.Enabled)
            {
                await StopEndpointAsync().ConfigureAwait(false);
                _status.Set(
                    HttpTransportState.Off,
                    null,
                    _settings.Problem ?? "HTTP is off. Clients that start a process (through the bridge) are not affected.");
                return;
            }

            if (_endpoint is not null && wanted == _running)
            {
                return;
            }

            await StopEndpointAsync().ConfigureAwait(false);
            try
            {
                var sessions = new HttpSessionBinder(_runner, _logger);
                _endpoint = await LoopbackMcpEndpoint.StartAsync(wanted, sessions, _tokens, _loggerFactory, _time, cancellationToken).ConfigureAwait(false);
                _running = wanted;
                _status.Set(HttpTransportState.Listening, wanted.EndpointUrl, $"Listening at {wanted.EndpointUrl} (this computer only).");
            }
            catch (Exception ex) when (ex is IOException or SocketException or AddressInUseException or InvalidOperationException)
            {
                LogStartFailed(ex, wanted.Port);
                _status.Set(
                    HttpTransportState.Failed,
                    null,
                    $"HTTP could not start on port {wanted.Port}: the port may be in use by another program. Choose another port.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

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

    private void OnTokensChanged(object? sender, EventArgs e) => _ = RunInBackgroundAsync(EndRevokedSessionsAsync);

    private async Task EndRevokedSessionsAsync()
    {
        var endpoint = _endpoint;
        if (endpoint is null || endpoint.Sessions.Count == 0)
        {
            return;
        }

        var valid = (await _tokens!.ListAsync().ConfigureAwait(false)).Select(t => t.Id).ToHashSet();
        endpoint.Sessions.EndSessionsExcept(valid);
    }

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

    [LoggerMessage(Level = LogLevel.Error, Message = "The HTTP listener could not start on port {Port}.")]
    private partial void LogStartFailed(Exception exception, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "Updating the HTTP listener failed.")]
    private partial void LogBackgroundFailed(Exception exception);
}
