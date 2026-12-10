using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>
/// The app sessions of remote clients (decision 0001, 4.5): one <see cref="ClientSession"/> per
/// principal (remote token or OAuth client), not per MCP session. It opens on the principal's
/// first request, and every legacy MCP session and every sessionless (2026-07-28) request of
/// that principal uses it, so its workspace survives the new MCP sessions a cloud client may
/// open per conversation. It ends after <see cref="IdleTimeout"/> without a request, when its
/// credential is revoked, or when the listener stops (the kill switch); the session observers
/// are told once, and the MCP servers running for it stop.
/// </summary>
internal sealed partial class RemoteSessionManager : IAsyncDisposable
{
    /// <summary>How often idle sessions are looked for, on the time provider.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(10);

    private readonly McpSessionRunner _runner;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Dictionary<Guid, AppSession> _sessions = [];
    private readonly Lock _lock = new();
    private readonly ITimer _sweep;
    private bool _closed;

    public RemoteSessionManager(McpSessionRunner runner, TimeProvider time, TimeSpan idleTimeout, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _runner = runner;
        _time = time;
        _logger = logger;
        IdleTimeout = idleTimeout;
        _sweep = time.CreateTimer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    public TimeSpan IdleTimeout { get; }

    /// <summary>App sessions currently open.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>
    /// Starts a request of <paramref name="principal"/>: opens its app session if it has none
    /// and holds it until the returned lease is disposed. A session with a request in progress
    /// (an open GET stream included) never ends by idleness. Fails with
    /// <see cref="InvalidOperationException"/> once the manager is closed.
    /// </summary>
    public Lease Enter(RemotePrincipal principal, RemoteRequestGuard.Source source)
    {
        ArgumentNullException.ThrowIfNull(principal);
        AppSession? opened = null;
        AppSession session;
        lock (_lock)
        {
            if (_closed)
            {
                throw new InvalidOperationException("Remote access is stopping.");
            }

            if (!_sessions.TryGetValue(principal.Id, out session!))
            {
                var identity = new SessionIdentity(principal.Label, ClientOrigin.Remote, principal.Id);
                session = new AppSession(principal, source, _runner.OpenSession(identity));
                _sessions[principal.Id] = session;
                opened = session;
            }

            session.InFlight++;
            session.LastActivity = _time.GetUtcNow();
        }

        if (opened is not null)
        {
            try
            {
                _runner.Register(opened.Scope);
                LogOpened(opened.Scope.Session.SessionId, principal.Label);
            }
            finally
            {
                opened.Registered.TrySetResult();
            }
        }

        return new Lease(this, session);
    }

    /// <summary>
    /// Runs an MCP server (one legacy MCP session, or one sessionless request) for
    /// <paramref name="session"/> until it ends by itself, <paramref name="cancellationToken"/>
    /// fires, or the app session ends.
    /// </summary>
    public static async Task RunServerAsync(AppSession session, McpServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(server);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Ending);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (session.Servers)
        {
            session.Servers.Add(done.Task);
        }

        try
        {
            await server.RunAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // The MCP session ended (idle, DELETE), or its app session ended.
        }
        finally
        {
            done.TrySetResult();
            lock (session.Servers)
            {
                session.Servers.Remove(done.Task);
            }
        }
    }

    /// <summary>Ends the app sessions whose principal <paramref name="isRevoked"/> says is no longer valid.</summary>
    public Task EndWhereAsync(Func<RemotePrincipal, RemoteRequestGuard.Source, bool> isRevoked, string reason)
    {
        ArgumentNullException.ThrowIfNull(isRevoked);
        List<AppSession> ending;
        lock (_lock)
        {
            ending = _sessions.Values.Where(s => isRevoked(s.Principal, s.Source)).ToList();
            foreach (var session in ending)
            {
                _sessions.Remove(session.Principal.Id);
            }
        }

        return Task.WhenAll(ending.Select(s => EndAsync(s, reason)));
    }

    /// <summary>The principals with an open app session.</summary>
    public IReadOnlyList<(RemotePrincipal Principal, RemoteRequestGuard.Source Source)> Principals()
    {
        lock (_lock)
        {
            return _sessions.Values.Select(s => (s.Principal, s.Source)).ToList();
        }
    }

    /// <summary>Ends every app session and refuses new ones; waits until the observers are told.</summary>
    public async Task CloseAsync()
    {
        List<AppSession> ending;
        lock (_lock)
        {
            _closed = true;
            ending = [.. _sessions.Values];
            _sessions.Clear();
        }

        await _sweep.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(ending.Select(s => EndAsync(s, "remote access was turned off"))).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private void Sweep()
    {
        List<AppSession> idle;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            idle = _sessions.Values.Where(s => s.InFlight == 0 && now - s.LastActivity >= IdleTimeout).ToList();
            foreach (var session in idle)
            {
                _sessions.Remove(session.Principal.Id);
            }
        }

        foreach (var session in idle)
        {
            _ = Task.Run(() => EndAsync(session, "it was idle"));
        }
    }

    private void Leave(AppSession session)
    {
        lock (_lock)
        {
            session.InFlight--;
            session.LastActivity = _time.GetUtcNow();
        }
    }

    private async Task EndAsync(AppSession session, string reason)
    {
        if (!session.TryBeginEnd())
        {
            return;
        }

        // A session that ends at once (revoked while its first request was opening it) is
        // registered first, so the registry and the observers see a start and an end.
        await session.Registered.Task.ConfigureAwait(false);
        LogEnding(session.Scope.Session.SessionId, session.Principal.Label, reason);
        Task[] servers;
        lock (session.Servers)
        {
            servers = [.. session.Servers];
        }

        try
        {
            await Task.WhenAll(servers).WaitAsync(EndTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogServersTimedOut(session.Scope.Session.SessionId);
        }

        try
        {
            await _runner.EndAsync(session.Scope).ConfigureAwait(false);
        }
        finally
        {
            session.Services = null;
            await session.Scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Opened app session {SessionId} for remote client {Client}.")]
    private partial void LogOpened(string sessionId, string client);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ending app session {SessionId} of remote client {Client}: {Reason}.")]
    private partial void LogEnding(string sessionId, string client, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP servers of app session {SessionId} did not stop in time.")]
    private partial void LogServersTimedOut(string sessionId);

    /// <summary>One remote principal's app session.</summary>
    internal sealed class AppSession
    {
        private int _ended;

        public AppSession(RemotePrincipal principal, RemoteRequestGuard.Source source, SessionScope scope)
        {
            Principal = principal;
            Source = source;
            Scope = scope;
            Services = scope.Services;
            Ending = EndingSource.Token;
        }

        public RemotePrincipal Principal { get; }

        public RemoteRequestGuard.Source Source { get; }

        public SessionScope Scope { get; }

        /// <summary>The session's scope in the app's container while it is open; null once it ended.</summary>
        public volatile IServiceProvider? Services;

        /// <summary>Cancelled when the session ends.</summary>
        public CancellationToken Ending { get; }

        /// <summary>Not disposed: a token of it may still be linked by a request that raced the end.</summary>
        private CancellationTokenSource EndingSource { get; } = new();

        /// <summary>Completed once the session is in the registry.</summary>
        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>MCP servers running for this session (guarded by locking the list).</summary>
        public List<Task> Servers { get; } = [];

        /// <summary>Requests in progress (guarded by the manager's lock).</summary>
        public int InFlight { get; set; }

        /// <summary>When a request last started or finished (guarded by the manager's lock).</summary>
        public DateTimeOffset LastActivity { get; set; }

        public bool TryBeginEnd()
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return false;
            }

            EndingSource.Cancel();
            return true;
        }
    }

    /// <summary>A request's hold on its app session.</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly RemoteSessionManager _owner;
        private int _disposed;

        public Lease(RemoteSessionManager owner, AppSession session)
        {
            _owner = owner;
            Session = session;
        }

        public AppSession Session { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.Leave(Session);
            }
        }
    }
}
