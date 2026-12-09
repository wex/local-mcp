using System.Reflection;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Sessions;

/// <summary>
/// Runs one MCP session over a duplex stream whose handshake is already done: a DI scope and
/// a <see cref="ClientSession"/> for the connection, and an <see cref="McpServer"/> serving the
/// discovered tools until the stream closes or <c>cancellationToken</c> is cancelled.
/// </summary>
internal sealed partial class McpSessionRunner
{
    private static readonly string ServerVersion = GetServerVersion();

    private readonly IServiceScopeFactory _scopes;
    private readonly ToolCatalog _catalog;
    private readonly SessionRegistry _registry;
    private readonly IEnumerable<ISessionObserver> _observers;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<McpSessionRunner> _logger;

    public McpSessionRunner(
        IServiceScopeFactory scopes,
        ToolCatalog catalog,
        SessionRegistry registry,
        IEnumerable<ISessionObserver> observers,
        ILoggerFactory loggerFactory)
    {
        _scopes = scopes;
        _catalog = catalog;
        _registry = registry;
        _observers = observers;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<McpSessionRunner>();
    }

    public async Task RunAsync(Stream stream, string clientLabel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var session = scope.ServiceProvider.GetRequiredService<ClientSession>();
            session.Initialize(clientLabel);

            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = WellKnownNames.ServerName, Version = ServerVersion },
                ServerInstructions = ServerInstructions.Build(_catalog.Names),
                ToolCollection = _catalog.CreateCollection(),

                // Requests resolve services from the connection's scope, so scoped services
                // (the session first of all) are per connection, not per request.
                ScopeRequests = false,
            };

            var transport = new StreamServerTransport(stream, stream, WellKnownNames.ServerName, _loggerFactory);
            await using (transport.ConfigureAwait(false))
            {
                var server = McpServer.Create(transport, options, _loggerFactory, scope.ServiceProvider);
                await using (server.ConfigureAwait(false))
                {
                    session.Attach(server);
                    _registry.Add(session);
                    LogSessionStarted(session.SessionId, session.ClientLabel);
                    try
                    {
                        await server.RunAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Server shutting down.
                    }
                    finally
                    {
                        _registry.Remove(session);
                        await NotifyEndedAsync(session.SessionId).ConfigureAwait(false);
                        LogSessionEnded(session.SessionId);
                    }
                }
            }
        }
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
