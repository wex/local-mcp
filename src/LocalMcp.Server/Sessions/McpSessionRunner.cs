using System.Reflection;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Sessions;

/// <summary>
/// Runs MCP sessions: a DI scope and a <see cref="ClientSession"/> per session, and an
/// <see cref="McpServer"/> serving the discovered tools until the session ends.
/// <see cref="RunAsync"/> does all of it for a pipe connection whose handshake is done; the
/// HTTP transport uses the parts (<see cref="OpenSession"/>, <see cref="ConfigureServerOptions"/>,
/// <see cref="ServeAsync"/>) because the MCP SDK creates its servers itself.
/// </summary>
internal sealed partial class McpSessionRunner
{
    private static readonly string ServerVersion = GetServerVersion();

    private readonly IServiceScopeFactory _scopes;
    private readonly ToolCatalog _catalog;
    private readonly SessionRegistry _registry;
    private readonly IEnumerable<ISessionObserver> _observers;
    private readonly SessionToolLists _toolLists;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<McpSessionRunner> _logger;

    public McpSessionRunner(
        IServiceScopeFactory scopes,
        ToolCatalog catalog,
        SessionRegistry registry,
        IEnumerable<ISessionObserver> observers,
        SessionToolLists toolLists,
        ILoggerFactory loggerFactory)
    {
        _scopes = scopes;
        _catalog = catalog;
        _registry = registry;
        _observers = observers;
        _toolLists = toolLists;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<McpSessionRunner>();
    }

    public async Task RunAsync(Stream stream, string clientLabel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var identity = SessionIdentity.Pipe(clientLabel);
        var session = OpenSession(identity);
        await using (session.ConfigureAwait(false))
        {
            var options = new McpServerOptions();
            ConfigureServerOptions(options, identity);

            var transport = new StreamServerTransport(stream, stream, WellKnownNames.ServerName, _loggerFactory);
            await using (transport.ConfigureAwait(false))
            {
                var server = McpServer.Create(transport, options, _loggerFactory, session.Services);
                await using (server.ConfigureAwait(false))
                {
                    await ServeAsync(session, server, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Opens a session's DI scope and its <see cref="ClientSession"/>. The caller runs the
    /// session's server with <see cref="ServeAsync"/> and disposes the result afterwards.
    /// </summary>
    /// <param name="identity">Who the session belongs to (label, origin, verified client).</param>
    public SessionScope OpenSession(SessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var scope = _scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ClientSession>();
        session.Initialize(identity);
        return new SessionScope(scope, session);
    }

    /// <summary>
    /// Fills the per-session server options every transport uses: server info, instructions
    /// and the tools <paramref name="identity"/> may see (every <see cref="IToolVisibility"/>
    /// must show a tool). Requests resolve services from the session's scope, so scoped
    /// services (the session first of all) are per session, not per request.
    /// </summary>
    /// <remarks>
    /// The tool collection is kept up to date by <see cref="SessionToolLists"/> while the session
    /// runs, and the SDK tells the client with <c>notifications/tools/list_changed</c> (PLAN 7i).
    /// The instructions are built from the tools visible now and sent once, at <c>initialize</c>;
    /// they do not change when the tool list does.
    /// </remarks>
    public void ConfigureServerOptions(McpServerOptions options, SessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(identity);
        var tools = _toolLists.Create(identity);
        options.ServerInfo = new Implementation { Name = WellKnownNames.ServerName, Version = ServerVersion };
        options.ServerInstructions = ServerInstructions.Build(_catalog.Names.Where(name => tools.TryGetPrimitive(name, out _)).ToList());
        options.ToolCollection = tools;
        options.ScopeRequests = false;
    }

    /// <summary>
    /// Runs <paramref name="server"/> for <paramref name="session"/> until it ends or
    /// <paramref name="cancellationToken"/> is cancelled: the session is in the
    /// <see cref="SessionRegistry"/> meanwhile, and every <see cref="ISessionObserver"/> is told
    /// when it ends.
    /// </summary>
    public async Task ServeAsync(SessionScope session, McpServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(server);

        session.Session.Attach(server);
        Register(session);
        try
        {
            await server.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Server shutting down, or the session was ended (HTTP: idle, deleted, token revoked).
        }
        finally
        {
            _toolLists.Forget(server.ServerOptions.ToolCollection);
            await EndAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Puts a session that outlives any one MCP server in the <see cref="SessionRegistry"/>:
    /// a remote client's app session, which every MCP session and sessionless request of that
    /// client shares (decision 0001, 4.5). Pair with <see cref="EndAsync"/>.
    /// </summary>
    public void Register(SessionScope session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = session.Session;
        _registry.Add(client);
        LogSessionStarted(client.SessionId, client.ClientLabel);
    }

    /// <summary>
    /// Ends a session registered with <see cref="Register"/>: removes it from the registry and
    /// tells every <see cref="ISessionObserver"/>. Call once; the caller disposes the scope afterwards.
    /// </summary>
    public async Task EndAsync(SessionScope session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = session.Session;
        _registry.Remove(client);
        await NotifyEndedAsync(client.SessionId).ConfigureAwait(false);
        LogSessionEnded(client.SessionId);
    }

    private async Task NotifyEndedAsync(string sessionId)
    {
        foreach (var observer in _observers)
        {
            try
            {
                await observer.SessionEndedAsync(sessionId).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // An observer failing must not affect other observers or the listener.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogObserverFailed(ex, sessionId, observer.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session observer {Observer} failed for session {SessionId}.")]
    private partial void LogObserverFailed(Exception exception, string sessionId, string observer);

    private static string GetServerVersion()
    {
        var version = typeof(McpSessionRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? version[..plus] : version;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP session {SessionId} started for client {Client}.")]
    private partial void LogSessionStarted(string sessionId, string client);

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP session {SessionId} ended.")]
    private partial void LogSessionEnded(string sessionId);
}
