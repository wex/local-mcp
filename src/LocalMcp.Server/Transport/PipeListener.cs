using System.Collections.Concurrent;
using System.IO.Pipes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Transport;

/// <summary>
/// Accepts bridge connections on the named pipe (SPEC 4.1). The pipe admits only the current
/// user (<see cref="PipeOptions.CurrentUserOnly"/>). Each connection sends the bridge
/// handshake line, gets <c>OK</c> or <c>ERR</c>, and then carries one MCP session. Any
/// number of connections can be open at once. Handshakes succeed while the server is paused;
/// tool calls then fail with <c>PAUSED</c>.
/// </summary>
internal sealed partial class PipeListener : IHostedService, IAsyncDisposable
{
    private readonly PipeServerOptions _options;
    private readonly McpSessionRunner _runner;
    private readonly ILogger<PipeListener> _logger;
    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private CancellationTokenSource? _stopping;
    private Task? _acceptLoop;
    private long _nextConnectionId;
    private int _disposed;

    public PipeListener(PipeServerOptions options, McpSessionRunner runner, ILogger<PipeListener> logger)
    {
        _options = options;
        _runner = runner;
        _logger = logger;
    }

    /// <summary>
    /// Creates the first pipe instance before returning, so the pipe exists as soon as the
    /// host has started, then accepts connections in the background.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_acceptLoop is not null)
        {
            throw new InvalidOperationException("The pipe listener is already started.");
        }

        NamedPipeServerStream first;
        try
        {
            first = CreateInstance(firstInstance: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogPipeInUse(ex, _options.PipeName);
            throw new InvalidOperationException(
                $"Cannot listen on the pipe '{_options.PipeName}': another process already does (is local-mcp already running?).", ex);
        }

        _stopping = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(first, _stopping.Token), CancellationToken.None);
        LogListening(_options.PipeName);
        return Task.CompletedTask;
    }

    /// <summary>Stops accepting, ends every session and waits for them to finish.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopping is null || _acceptLoop is null)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _acceptLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(_connections.Values).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stopping?.Dispose();
    }

    private NamedPipeServerStream CreateInstance(bool firstInstance) =>
        OperatingSystem.IsWindows()
            ? PipeAccess.CreateServer(_options.PipeName, firstInstance)
            : new(
                _options.PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    private async Task AcceptLoopAsync(NamedPipeServerStream first, CancellationToken stopping)
    {
        NamedPipeServerStream? pipe = first;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                pipe ??= CreateInstance(firstInstance: false);
                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A failed accept must not end the listener.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogAcceptFailed(ex);
                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    pipe = null;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            var id = Interlocked.Increment(ref _nextConnectionId);
            var connected = pipe;
            pipe = null;
            var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _connections[id] = Task.Run(
                async () =>
                {
                    await registered.Task.ConfigureAwait(false); // so the entry exists before ServeConnectionAsync removes it
                    await ServeConnectionAsync(id, connected, stopping).ConfigureAwait(false);
                },
                CancellationToken.None);
            registered.SetResult();
        }

        if (pipe is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ServeConnectionAsync(long id, NamedPipeServerStream pipe, CancellationToken stopping)
    {
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                // The ACL already admits only this user; this is the second check.
                if (OperatingSystem.IsWindows() && !PipeAccess.ClientIsCurrentUser(pipe))
                {
                    LogForeignClient(id);
                    return;
                }

                var label = await HandshakeAsync(pipe, stopping).ConfigureAwait(false);
                if (label is not null)
                {
                    await _runner.RunAsync(pipe, label, stopping).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // One broken connection must not affect the others.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogConnectionFailed(ex, id);
        }
        finally
        {
            _connections.TryRemove(id, out _);
        }
    }

    /// <summary>Returns the client label after answering <c>OK</c>, or null after refusing the connection.</summary>
    private async Task<string?> HandshakeAsync(NamedPipeServerStream pipe, CancellationToken stopping)
    {
        string? line;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            timeout.CancelAfter(_options.HandshakeTimeout);
            try
            {
                line = await HandshakeLine.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                await HandshakeLine.WriteErrorAsync(pipe, ErrorCode.Usage, "No handshake received in time.", stopping).ConfigureAwait(false);
                return null;
            }
        }

        if (line is null || !BridgeHandshake.TryParseHello(line, out var label))
        {
            LogHandshakeRefused();
            await HandshakeLine.WriteErrorAsync(
                pipe,
                ErrorCode.Usage,
                "Expected the local-mcp bridge handshake. Connect through local-mcp-bridge.",
                stopping).ConfigureAwait(false);
            return null;
        }

        await HandshakeLine.WriteOkAsync(pipe, stopping).ConfigureAwait(false);
        return label;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening for MCP clients on pipe {PipeName}.")]
    private partial void LogListening(string pipeName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cannot create the pipe {PipeName}.")]
    private partial void LogPipeInUse(Exception exception, string pipeName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Accepting a pipe connection failed.")]
    private partial void LogAcceptFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipe connection {ConnectionId} failed.")]
    private partial void LogConnectionFailed(Exception exception, long connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused pipe connection {ConnectionId}: the client does not run as this user.")]
    private partial void LogForeignClient(long connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a pipe connection without a valid bridge handshake.")]
    private partial void LogHandshakeRefused();
}
