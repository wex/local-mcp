using System.Collections.Concurrent;
using LocalMcp.Server.Sessions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Transport.Http;

/// <summary>
/// Turns each Streamable HTTP session of the MCP SDK into one <see cref="ClientSession"/> with
/// its own DI scope, like a pipe connection (SPEC 4.1): session observers, workspaces and the
/// activity log work unchanged.
/// </summary>
/// <remarks>
/// <para>The SDK creates each session's <see cref="McpServer"/> itself, from the HTTP host's
/// services. <see cref="ConfigureSessionOptionsAsync"/> (called once, on <c>initialize</c>)
/// fills the options as the pipe path does and adds a call-tool filter that points every tool
/// call at the session's scope in the app's container. <see cref="RunSessionAsync"/> (the
/// SDK's run-session hook) opens that scope and runs the server through
/// <see cref="McpSessionRunner.ServeAsync"/>, which registers the session and tells the
/// observers when it ends: on <c>DELETE</c>, after the idle timeout, when its token is
/// revoked, or when the listener stops.</para>
/// <para>The session's label is the label of the client token that authenticated the
/// <c>initialize</c> request; the SDK binds the session to that token's id, so another token
/// cannot use it.</para>
/// </remarks>
internal sealed partial class HttpSessionBinder
{
    private const string ItemKey = "local-mcp/http-session";

    private readonly McpSessionRunner _runner;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<HttpSession, byte> _live = new();

    public HttpSessionBinder(McpSessionRunner runner, ILogger logger)
    {
        _runner = runner;
        _logger = logger;
    }

    /// <summary>Sessions currently running.</summary>
    public int Count => _live.Count;

    public Task ConfigureSessionOptionsAsync(HttpContext context, McpServerOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);

        // The guard admits only authenticated requests, so both are present.
        var label = HttpRequestGuard.Label(context.User);
        var tokenId = HttpRequestGuard.TokenId(context.User);
        if (label is null || tokenId is null)
        {
            throw new InvalidOperationException("An HTTP session was started by a request without a client token.");
        }

        var session = new HttpSession(tokenId.Value, label);
        _runner.ConfigureServerOptions(options, session.Identity);
        options.Filters.Request.CallToolFilters.Add(next => (request, token) =>
        {
            request.Services = session.Services
                ?? throw new InvalidOperationException("A tool was called on an HTTP session that is not running.");
            return next(request, token);
        });
        context.Items[ItemKey] = session;
        return Task.CompletedTask;
    }

    public async Task RunSessionAsync(HttpContext context, McpServer server, CancellationToken sessionClosed)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(server);
        if (context.Items[ItemKey] is not HttpSession session)
        {
            throw new InvalidOperationException("The HTTP session was not configured.");
        }

        context.Items.Remove(ItemKey);
        try
        {
            var scope = _runner.OpenSession(session.Identity);
            await using (scope.ConfigureAwait(false))
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionClosed, session.Ending.Token);
                session.Services = scope.Services;
                _live[session] = 0;
                try
                {
                    await _runner.ServeAsync(scope, server, linked.Token).ConfigureAwait(false);
                }
                finally
                {
                    _live.TryRemove(session, out _);
                    session.Services = null;
                }
            }
        }
        finally
        {
            session.Ended.TrySetResult();
            session.Ending.Dispose();
        }
    }

    /// <summary>Ends the sessions of tokens that are no longer valid (revoked).</summary>
    public void EndSessionsExcept(IReadOnlySet<Guid> validTokenIds)
    {
        ArgumentNullException.ThrowIfNull(validTokenIds);
        foreach (var session in _live.Keys)
        {
            if (!validTokenIds.Contains(session.TokenId))
            {
                LogRevoked(session.Label);
                session.End();
            }
        }
    }

    /// <summary>Ends every session and waits until each has told the observers (at most <paramref name="timeout"/>).</summary>
    public async Task EndAllAsync(TimeSpan timeout)
    {
        var sessions = _live.Keys.ToList();
        foreach (var session in sessions)
        {
            session.End();
        }

        try
        {
            await Task.WhenAll(sessions.Select(s => s.Ended.Task)).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogEndTimedOut(sessions.Count(s => !s.Ended.Task.IsCompleted));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ending an HTTP session of client {Client}: its token was revoked.")]
    private partial void LogRevoked(string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} HTTP sessions did not end in time.")]
    private partial void LogEndTimedOut(int count);

    private sealed class HttpSession(Guid tokenId, string label)
    {
        public Guid TokenId { get; } = tokenId;

        public string Label { get; } = label;

        public SessionIdentity Identity => new(Label, LocalMcp.Core.Contracts.ClientOrigin.Http, TokenId);

        public CancellationTokenSource Ending { get; } = new();

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The session's scope in the app's container while it runs.</summary>
        public volatile IServiceProvider? Services;

        public void End()
        {
            try
            {
                Ending.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already ended.
            }
        }
    }
}
