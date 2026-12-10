using System.Net;
using System.Net.Sockets;
using LocalMcp.Core.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;

namespace LocalMcp.Server.Transport.Http;

/// <summary>
/// One run of the HTTP listener: a minimal Kestrel host on <c>127.0.0.1</c> and <c>[::1]</c>
/// at one port, serving the MCP SDK's Streamable HTTP endpoint at
/// <see cref="HttpTransportOptions.EndpointPath"/> behind <see cref="HttpRequestGuard"/>.
/// </summary>
/// <remarks>
/// The host has its own small container (Kestrel, routing, the SDK's HTTP handler) and reads
/// no configuration, environment variables or <c>ASPNETCORE_URLS</c>: only the addresses set
/// here are bound. Tools never run in that container; <see cref="HttpSessionBinder"/> points
/// each tool call at its session's scope in the app's container. A changed port or a restart
/// creates a new endpoint.
/// </remarks>
internal sealed partial class LoopbackMcpEndpoint : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly WebApplication _app;
    private readonly HttpSessionBinder _sessions;
    private readonly ILogger _logger;

    private LoopbackMcpEndpoint(WebApplication app, HttpSessionBinder sessions, int port, ILogger logger)
    {
        _app = app;
        _sessions = sessions;
        Port = port;
        _logger = logger;
    }

    public int Port { get; }

    public HttpSessionBinder Sessions => _sessions;

    /// <summary>Builds and starts the listener. Throws <see cref="IOException"/> when an address cannot be bound (port in use).</summary>
    public static async Task<LoopbackMcpEndpoint> StartAsync(
        HttpTransportOptions options,
        HttpSessionBinder sessions,
        IClientTokenStore tokens,
        ILoggerFactory loggerFactory,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        var port = options.Port;
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = "LocalMcp.Http",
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

        builder.Services.AddRoutingCore();
        builder.Services
            .AddMcpServer()
            .WithHttpTransport(http =>
            {
                // Stateful: one MCP session per client, so a session keeps its workspace
                // between calls, as on the pipe. The 2026-07-28 protocol revision dropped
                // HTTP sessions (SEP-2567) and the SDK marks this mode back-compat only: a
                // client on that revision is answered -32022 and falls back to the
                // initialize handshake, which every current client still speaks.
#pragma warning disable MCP9006
                http.SessionMode = HttpServerSessionMode.Stateful;
                http.IdleTimeout = options.IdleTimeout;
#pragma warning restore MCP9006
                http.TimeProvider = time;
                http.ConfigureSessionOptions = sessions.ConfigureSessionOptionsAsync;
#pragma warning disable MCPEXP002 // The run-session hook is how a session gets its scope and ends with the observers told.
                http.RunSessionHandler = sessions.RunSessionAsync;
#pragma warning restore MCPEXP002
            });

        var app = builder.Build();
        var logger = loggerFactory.CreateLogger<LoopbackMcpEndpoint>();
        app.Use(async (context, next) =>
        {
            var verdict = HttpRequestGuard.CheckOrigin(context, port);
            if (verdict == HttpRequestGuard.Verdict.Allowed)
            {
                verdict = await AuthenticateAsync(context, tokens, logger).ConfigureAwait(false);
            }

            if (verdict != HttpRequestGuard.Verdict.Allowed)
            {
                LogRefused(logger, verdict, context.Request.Method, context.Request.Path.Value ?? "/");
                await HttpRequestGuard.RefuseAsync(context, verdict).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });
        app.MapMcp(HttpTransportOptions.EndpointPath);

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var endpoint = new LoopbackMcpEndpoint(app, sessions, port, logger);
        LogListening(logger, options.EndpointUrl);
        return endpoint;
    }

    /// <summary>Stops listening, ends every session and waits for the observers.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _sessions.EndAllAsync(StopTimeout).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(StopTimeout);
            await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);

            // Sessions that the SDK closed while stopping.
            await _sessions.EndAllAsync(StopTimeout).ConfigureAwait(false);
            LogStopped(_logger, Port);
        }
    }

    private static async Task<HttpRequestGuard.Verdict> AuthenticateAsync(HttpContext context, IClientTokenStore tokens, ILogger logger)
    {
        var authorization = context.Request.Headers.Authorization;
        var presented = authorization.Count == 1 ? HttpRequestGuard.ReadBearer(authorization[0]) : null;
        if (presented is null)
        {
            return HttpRequestGuard.Verdict.Unauthorized;
        }

        ClientToken? token;
        try
        {
            token = await tokens.VerifyAsync(presented, context.RequestAborted).ConfigureAwait(false);
        }
        catch (LocalMcpException ex)
        {
            // An unusable token file refuses everyone; the message names the file, not a token.
            LogTokenStoreFailed(logger, ex);
            return HttpRequestGuard.Verdict.Unauthorized;
        }

        if (token is null)
        {
            return HttpRequestGuard.Verdict.Unauthorized;
        }

        if (token.Kind != ClientTokenKind.Local)
        {
            // Credentials do not cross (decision 0001, 4.3): a remote token works only on the remote listener.
            LogRemoteTokenRefused(logger, token.Label);
            return HttpRequestGuard.Verdict.Unauthorized;
        }

        context.User = HttpRequestGuard.Principal(token);
        return HttpRequestGuard.Verdict.Allowed;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening for MCP clients over HTTP at {Url} (loopback only).")]
    private static partial void LogListening(ILogger logger, string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped listening for HTTP clients on port {Port}.")]
    private static partial void LogStopped(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused an HTTP request ({Verdict}): {Method} {Path}.")]
    private static partial void LogRefused(ILogger logger, HttpRequestGuard.Verdict verdict, string method, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused the remote client token of {Client} on the local HTTP port: remote tokens work only through the remote listener.")]
    private static partial void LogRemoteTokenRefused(ILogger logger, string client);

    [LoggerMessage(Level = LogLevel.Error, Message = "The client token store cannot be used; HTTP requests are refused.")]
    private static partial void LogTokenStoreFailed(ILogger logger, Exception exception);

    /// <summary>Sends the HTTP host's logs to the app's logger factory.</summary>
    private sealed class ForwardingLoggerProvider(ILoggerFactory target) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => target.CreateLogger(categoryName);

        public void Dispose()
        {
            // The app owns the target factory.
        }
    }
}
