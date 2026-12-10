using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>
/// One run of the remote listener (decision 0001, 4.3-4.5): a minimal Kestrel host on
/// <c>127.0.0.1</c> and <c>[::1]</c> at <see cref="RemoteAccessOptions.Port"/>, which the
/// user's tunnel points at. It serves the MCP endpoint in the SDK's
/// <c>StatefulForInitializeClients</c> mode (legacy clients get MCP sessions, 2026-07-28
/// clients are served per request), the protected resource metadata and the OAuth
/// extension's endpoints when an <see cref="IRemoteAuthExtension"/> is registered.
/// </summary>
/// <remarks>
/// <para>Every request first passes the Host check (403) and the failed-attempt lockout (429).
/// The MCP endpoint then checks <c>Origin</c> (403) and the credential (401): a remote client
/// token in <c>Authorization: Bearer</c> or <c>X-Api-Key</c>, otherwise an access token the
/// extension accepts. Local tokens are refused. The metadata and the extension's endpoints
/// need no credential.</para>
/// <para>Each request of an authenticated principal holds that principal's app session
/// (<see cref="RemoteSessionManager"/>); every MCP server the SDK creates runs tool calls in
/// that session's scope in the app's container.</para>
/// </remarks>
internal sealed partial class RemoteMcpEndpoint : IAsyncDisposable
{
    private const string SessionItemKey = "local-mcp/remote-session";

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly WebApplication _app;
    private readonly ILogger _logger;

    private RemoteMcpEndpoint(WebApplication app, RemoteSessionManager sessions, RemoteRequestGuard guard, int port, ILogger logger)
    {
        _app = app;
        Sessions = sessions;
        Guard = guard;
        Port = port;
        _logger = logger;
    }

    public int Port { get; }

    public RemoteSessionManager Sessions { get; }

    public RemoteRequestGuard Guard { get; }

    /// <summary>The loopback URL the tunnel points at.</summary>
    public static string LocalUrl(int port) => $"http://127.0.0.1:{port}";

    /// <summary>Builds and starts the listener. Throws <see cref="IOException"/> when an address cannot be bound (port in use).</summary>
    public static async Task<RemoteMcpEndpoint> StartAsync(
        RemoteAccessOptions options,
        RemoteSessionManager sessions,
        IClientTokenStore tokens,
        IRemoteAuthExtension? extension,
        FailedAuthLockout lockout,
        McpSessionRunner runner,
        ILoggerFactory loggerFactory,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(lockout);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        var guard = new RemoteRequestGuard(options);
        var port = options.Port;
        var logger = loggerFactory.CreateLogger<RemoteMcpEndpoint>();
        var challenge = extension is null ? null : guard.ResourceMetadataUrl;

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = "LocalMcp.Remote",
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.AddProvider(new ForwardingLoggerProvider(loggerFactory));
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Listen(IPAddress.Loopback, port);
            if (Socket.OSSupportsIPv6)
            {
                kestrel.Listen(IPAddress.IPv6Loopback, port);
            }
        });

        // Full routing (not only the core), so the OAuth extension can map ordinary minimal APIs.
        builder.Services.AddRouting();
        builder.Services
            .AddMcpServer()
            .WithHttpTransport(http =>
            {
                // Legacy (initialize) clients get an MCP session; 2026-07-28 clients are served
                // per request. Either way every request of a principal uses its app session.
                http.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
#pragma warning disable MCP9006 // The idle timeout of legacy MCP sessions; the app session has its own.
                http.IdleTimeout = options.IdleTimeout;
#pragma warning restore MCP9006
                http.TimeProvider = time;
                http.ConfigureSessionOptions = (context, serverOptions, _) =>
                {
                    ConfigureServer(context, serverOptions, runner);
                    return Task.CompletedTask;
                };
#pragma warning disable MCPEXP002 // The run-session hook is how a server runs in its app session and stops with it.
                http.RunSessionHandler = RunServerAsync;
#pragma warning restore MCPEXP002
            });

        var app = builder.Build();

        // 1. Every request: the tunnel's Host, then the lockout.
        app.Use(async (context, next) =>
        {
            if (guard.CheckHost(context) != RemoteRequestGuard.Verdict.Allowed)
            {
                LogRefusedHost(logger, context.Request.Method, RemoteRequestGuard.ForLog(context.Request.Path.Value), RemoteRequestGuard.ForLog(context.Request.Headers.Host.ToString()));
                await RemoteRequestGuard.RefuseAsync(context, RemoteRequestGuard.Verdict.Forbidden, null).ConfigureAwait(false);
                return;
            }

            if (lockout.IsLocked(out var retryAfter))
            {
                LogRefusedLocked(logger, context.Request.Method, RemoteRequestGuard.ForLog(context.Request.Path.Value));
                await RemoteRequestGuard.RefuseLockedAsync(context, retryAfter).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });

        app.UseRouting();

        // 2. The MCP endpoint: Origin and credential, then the principal's app session.
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<McpEndpointMarker>() is null)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (guard.CheckOrigin(context) != RemoteRequestGuard.Verdict.Allowed)
            {
                LogRefusedOrigin(logger, context.Request.Method, RemoteRequestGuard.ForLog(context.Request.Headers.Origin.ToString()));
                await RemoteRequestGuard.RefuseAsync(context, RemoteRequestGuard.Verdict.Forbidden, null).ConfigureAwait(false);
                return;
            }

            var authenticated = await AuthenticateAsync(context, guard, tokens, extension, lockout, logger).ConfigureAwait(false);
            if (authenticated is not { } who)
            {
                await RemoteRequestGuard.RefuseAsync(context, RemoteRequestGuard.Verdict.Unauthorized, challenge).ConfigureAwait(false);
                return;
            }

            RemoteSessionManager.Lease lease;
            try
            {
                lease = sessions.Enter(who.Principal, who.Source);
            }
            catch (InvalidOperationException)
            {
                // The listener is stopping (the kill switch).
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            using (lease)
            {
                context.User = RemoteRequestGuard.ToClaims(who.Principal, who.Source);
                context.Items[SessionItemKey] = lease.Session;
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    // Which protocol era each cloud client speaks is an open question (decision 0001, 5).
                    var version = RemoteRequestGuard.ForLog(context.Request.Headers["MCP-Protocol-Version"].ToString());
                    var hasSession = context.Request.Headers.ContainsKey("Mcp-Session-Id");
                    LogAccepted(logger, context.Request.Method, who.Principal.Label, version, hasSession);
                }

                await next(context).ConfigureAwait(false);
            }
        });

        app.MapMcp(HttpTransportOptions.EndpointPath).WithMetadata(McpEndpointMarker.Instance);
        if (extension is not null)
        {
            var metadata = ResourceMetadata(guard, extension);
            app.MapGet(RemoteRequestGuard.ResourceMetadataPath, () => Results.Bytes(metadata, "application/json"));
            app.MapGet(RemoteRequestGuard.RootResourceMetadataPath, () => Results.Bytes(metadata, "application/json"));
            extension.MapEndpoints(app);
        }

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var localUrl = LocalUrl(port);
        var resource = guard.Resource.AbsoluteUri;
        LogListening(logger, localUrl, resource, extension is not null);
        return new RemoteMcpEndpoint(app, sessions, guard, port, logger);
    }

    /// <summary>Stops listening, ends every remote app session and waits for the observers.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await Sessions.CloseAsync().ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(StopTimeout);
            await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
            LogStopped(_logger, Port);
        }
    }

    /// <summary>The RFC 9728 document: built from the configured public URL, never from the request's Host.</summary>
    internal static byte[] ResourceMetadata(RemoteRequestGuard guard, IRemoteAuthExtension extension)
    {
        var issuer = extension.Issuer(guard.PublicBaseUrl);
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("resource", guard.Resource.AbsoluteUri);
            json.WriteStartArray("authorization_servers");
            json.WriteStringValue(issuer.OriginalString);
            json.WriteEndArray();
            json.WriteStartArray("bearer_methods_supported");
            json.WriteStringValue("header");
            json.WriteEndArray();
            json.WriteString("resource_name", WellKnownNames.ServerName);
            json.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static void ConfigureServer(HttpContext context, McpServerOptions options, McpSessionRunner runner)
    {
        // The MCP endpoint's guard admits only authenticated requests, with their app session.
        if (context.Items[SessionItemKey] is not RemoteSessionManager.AppSession session)
        {
            throw new InvalidOperationException("A remote MCP server was configured for a request without an app session.");
        }

        runner.ConfigureServerOptions(options, new SessionIdentity(session.Principal.Label, ClientOrigin.Remote, session.Principal.Id));
        options.Filters.Request.CallToolFilters.Add(next => (request, token) =>
        {
            request.Services = session.Services
                ?? throw new LocalMcpException(ErrorCode.Internal, "This remote session has ended. Reconnect to start a new one.");
            return next(request, token);
        });
    }

    private static Task RunServerAsync(HttpContext context, McpServer server, CancellationToken closed)
    {
        if (context.Items[SessionItemKey] is not RemoteSessionManager.AppSession session)
        {
            throw new InvalidOperationException("A remote MCP server was started for a request without an app session.");
        }

        return RemoteSessionManager.RunServerAsync(session, server, closed);
    }

    private static async Task<(RemotePrincipal Principal, RemoteRequestGuard.Source Source)?> AuthenticateAsync(
        HttpContext context,
        RemoteRequestGuard guard,
        IClientTokenStore tokens,
        IRemoteAuthExtension? extension,
        FailedAuthLockout lockout,
        ILogger logger)
    {
        var method = context.Request.Method;
        if (RemoteRequestGuard.ReadCredential(context.Request.Headers) is not { } credential)
        {
            // Not a failed attempt: an OAuth client's first request has no token, by design.
            LogRefusedNoCredential(logger, method);
            return null;
        }

        ClientToken? token;
        try
        {
            token = await tokens.VerifyAsync(credential.Value, context.RequestAborted).ConfigureAwait(false);
        }
        catch (LocalMcpException ex)
        {
            // An unusable token file refuses every token; the message names the file, not a token.
            LogTokenStoreFailed(logger, ex);
            token = null;
        }

        if (token is not null)
        {
            if (token.Kind == ClientTokenKind.Remote)
            {
                return (new RemotePrincipal(token.Id, token.Label), RemoteRequestGuard.Source.Token);
            }

            // Credentials do not cross (decision 0001, 4.3): a local token leaked through a vendor is useless here.
            LogRefusedLocalToken(logger, method, token.Label);
            Fail(lockout, logger);
            return null;
        }

        if (extension is not null && credential.IsBearer)
        {
            RemotePrincipal? principal = null;
            try
            {
                principal = await extension.ValidateAccessTokenAsync(credential.Value, guard.Resource, context.RequestAborted).ConfigureAwait(false);
            }
            catch (LocalMcpException ex)
            {
                LogExtensionFailed(logger, ex);
            }

            if (principal is not null)
            {
                return (principal, RemoteRequestGuard.Source.OAuth);
            }
        }

        LogRefusedBadCredential(logger, method, credential.IsBearer ? "Authorization" : RemoteRequestGuard.ApiKeyHeader);
        Fail(lockout, logger);
        return null;
    }

    private static void Fail(FailedAuthLockout lockout, ILogger logger)
    {
        if (lockout.RecordFailure())
        {
            LogLocked(logger, lockout.MaxFailures, lockout.LockDuration);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening for remote MCP clients at {LocalUrl} (loopback only, for the tunnel); public endpoint {Resource}; OAuth {OAuth}.")]
    private static partial void LogListening(ILogger logger, string localUrl, string resource, bool oauth);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped listening for remote clients on port {Port}.")]
    private static partial void LogStopped(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Remote request {Method} from {Client}: MCP-Protocol-Version {ProtocolVersion}, Mcp-Session-Id present {HasSession}.")]
    private static partial void LogAccepted(ILogger logger, string method, string client, string protocolVersion, bool hasSession);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a remote request {Method} {Path}: Host {Host} is neither the public host nor an allowed rewrite.")]
    private static partial void LogRefusedHost(ILogger logger, string method, string path, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a remote request {Method} {Path}: the listener is locked after repeated failed sign-ins.")]
    private static partial void LogRefusedLocked(ILogger logger, string method, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a remote request {Method}: Origin {Origin} is not the public origin.")]
    private static partial void LogRefusedOrigin(ILogger logger, string method, string origin);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a remote request {Method}: no credential.")]
    private static partial void LogRefusedNoCredential(ILogger logger, string method);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a remote request {Method}: the credential in {Header} is not valid.")]
    private static partial void LogRefusedBadCredential(ILogger logger, string method, string header);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a remote request {Method}: it presented the local client token of {Client}, which works only on the local port.")]
    private static partial void LogRefusedLocalToken(ILogger logger, string method, string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The remote listener is locked: {Count} failed sign-ins within a short time. It accepts requests again in {Duration}.")]
    private static partial void LogLocked(ILogger logger, int count, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "The client token store cannot be used; remote client tokens are refused.")]
    private static partial void LogTokenStoreFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The OAuth extension failed to validate an access token; it is refused.")]
    private static partial void LogExtensionFailed(ILogger logger, Exception exception);

    /// <summary>Marks the MCP endpoint, the one that needs a credential.</summary>
    private sealed class McpEndpointMarker
    {
        public static McpEndpointMarker Instance { get; } = new();
    }

    /// <summary>Sends the remote host's logs to the app's logger factory.</summary>
    private sealed class ForwardingLoggerProvider(ILoggerFactory target) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => target.CreateLogger(categoryName);

        public void Dispose()
        {
            // The app owns the target factory.
        }
    }
}
