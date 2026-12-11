using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>
/// One run's end of the pipe to the <c>localmcp</c> module (PLAN 7h). The pipe has one
/// instance and accepts one client, once: the first frame must carry the run's token
/// (compared in constant time) within <see cref="PythonHostBridgeFactory.HandshakeTimeout"/>,
/// and the client must run as the current user. A refused client, a client that leaves, or a
/// protocol violation (a frame over <see cref="BridgeFrames.MaxFrameBytes"/>) closes the pipe
/// for good. Requests are then answered one at a time, in order.
/// </summary>
/// <remarks>
/// Protocol: the module sends <c>{"token", "protocol"}</c> and gets <c>{"ok": true, "protocol",
/// "args"}</c>; each request <c>{"id", "method", ...}</c> gets <c>{"id", "result"}</c> or
/// <c>{"id", "error": {"code", "message"}}</c> with a wire code (<see cref="BridgeDispatcher"/>
/// lists the methods). A result larger than a frame is answered with
/// <see cref="ErrorCode.LimitExceeded"/>; host results are already capped well below it.
/// </remarks>
internal sealed partial class PythonHostBridge : IPythonHostBridge
{
    public const int Protocol = 1;

    private const int MaxHandshakeBytes = 4096;

    private readonly NamedPipeServerStream _pipe;
    private readonly byte[] _token;
    private readonly JsonArray _args;
    private readonly BridgeDispatcher _dispatcher;
    private readonly TimeSpan _handshakeTimeout;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;
    private int _disposed;

    public PythonHostBridge(
        NamedPipeServerStream pipe,
        string pipeName,
        string token,
        string moduleDirectory,
        IReadOnlyList<JsonNode?> args,
        BridgeDispatcher dispatcher,
        TimeSpan handshakeTimeout,
        TimeProvider time,
        ILogger logger)
    {
        _pipe = pipe;
        PipeName = pipeName;
        Token = token;
        _token = Encoding.UTF8.GetBytes(token);
        ModuleDirectory = moduleDirectory;
        _args = new JsonArray([.. args.Select(a => a?.DeepClone())]);
        _dispatcher = dispatcher;
        _handshakeTimeout = handshakeTimeout;
        _time = time;
        _logger = logger;
    }

    public string PipeName { get; }

    public string Token { get; }

    public string ModuleDirectory { get; }

    public JsonNode? Output => _dispatcher.Output;

    /// <summary>Starts waiting for the script's connection.</summary>
    public void Start() => _loop = Task.Run(() => RunAsync(_stopping.Token));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            await _pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
            if (await AcceptAsync(stopping).ConfigureAwait(false))
            {
                await ServeAsync(stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Disposed: the run has ended.
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The script went away, or the pipe was closed under a write.
        }
#pragma warning disable CA1031 // The loop must never fault: the run's end awaits it.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogLoopFailed(_logger, e);
        }
        finally
        {
            // The one instance goes with it, so no other client can connect to this run.
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> AcceptAsync(CancellationToken stopping)
    {
        (FrameStatus Status, byte[]? Body) first;
        using (var timeout = new CancellationTokenSource(_handshakeTimeout, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token))
        {
            try
            {
                first = await BridgeFrames.ReadAsync(_pipe, MaxHandshakeBytes, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                LogRefused(_logger, PipeName, "no token in time");
                return false;
            }
        }

        if (first.Status != FrameStatus.Frame)
        {
            LogRefused(_logger, PipeName, first.Status == FrameStatus.Ended ? "the client left before sending the token" : "the first frame is not a token");
            return false;
        }

        // Checked once data has been read: a client that opened the pipe at impersonation level
        // (Python's open() does) cannot be impersonated before that.
        if (OperatingSystem.IsWindows() && !PipeAccess.ClientIsCurrentUser(_pipe))
        {
            LogRefused(_logger, PipeName, "the client is not the current user");
            return false;
        }

        var hello = BridgeFrames.Parse(first.Body!);
        var token = hello?["token"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        if (token is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), _token))
        {
            LogRefused(_logger, PipeName, "a wrong or missing token");
            return false;
        }

        var welcome = new JsonObject
        {
            ["ok"] = true,
            ["protocol"] = Protocol,
            ["args"] = _args.DeepClone(),
        };
        await BridgeFrames.WriteAsync(_pipe, BridgeFrames.Encode(welcome), stopping).ConfigureAwait(false);
        return true;
    }

    private async Task ServeAsync(CancellationToken stopping)
    {
        while (true)
        {
            var (status, body) = await BridgeFrames.ReadAsync(_pipe, BridgeFrames.MaxFrameBytes, stopping).ConfigureAwait(false);
            if (status == FrameStatus.Ended)
            {
                return;
            }

            if (status == FrameStatus.BadLength)
            {
                LogRefused(_logger, PipeName, "a frame over the size limit");
                return;
            }

            var request = BridgeFrames.Parse(body!);
            var response = request is null
                ? Error(null, ErrorCode.Usage, $"The request is not a JSON object, or nests more than {BridgeFrames.MaxDepth} levels deep.")
                : await HandleAsync(request, stopping).ConfigureAwait(false);
            var frame = BridgeFrames.Encode(response);
            if (frame.Length - 4 > BridgeFrames.MaxFrameBytes)
            {
                frame = BridgeFrames.Encode(Error(
                    request?["id"]?.DeepClone(),
                    ErrorCode.LimitExceeded,
                    $"The result is {frame.Length - 4} bytes; at most {BridgeFrames.MaxFrameBytes} bytes can be passed to the script. Ask for less, or use the workspace."));
            }

            await BridgeFrames.WriteAsync(_pipe, frame, stopping).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> HandleAsync(JsonObject request, CancellationToken stopping)
    {
        var id = request["id"]?.DeepClone();
        try
        {
            // Returns when the run ends even if a host call ignores the token.
            var result = await _dispatcher.DispatchAsync(request, stopping).WaitAsync(stopping).ConfigureAwait(false);
            return new JsonObject { ["id"] = id, ["result"] = result };
        }
        catch (LocalMcpException e)
        {
            return Error(id, e.Code, e.Message);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            return Error(id, ErrorCode.Cancelled, "The host call was cancelled.");
        }
#pragma warning disable CA1031 // Any other failure is a bug: the script gets INTERNAL, the log the details.
        catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogHostCallFailed(_logger, e);
            return Error(id, ErrorCode.Internal, "A host call failed unexpectedly.");
        }
    }

    private static JsonObject Error(JsonNode? id, ErrorCode code, string message) => new()
    {
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code.ToWire(), ["message"] = message },
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "A connection to the Python bridge {Pipe} was refused: {Reason}. The bridge accepts no further connections for this run.")]
    private static partial void LogRefused(ILogger logger, string pipe, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "A host call from a Python script failed unexpectedly.")]
    private static partial void LogHostCallFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The Python bridge stopped unexpectedly.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);
}
