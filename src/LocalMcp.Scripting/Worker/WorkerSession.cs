using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;
using LocalMcp.Scripting.Ipc;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// The worker's side of one run (<see cref="IpcProtocol"/>): says hello, reads the
/// <c>run</c> message, runs the engine with a <see cref="WorkerHostProxy"/>, and writes
/// <c>done</c> or <c>failed</c>. Runs in the worker process; independent of how its streams
/// were obtained, so it can also be tested in-process.
/// </summary>
internal sealed class WorkerSession
{
    /// <summary>Exit code after a run that ended with <c>done</c> or <c>failed</c>.</summary>
    public const int ExitCompleted = 0;

    /// <summary>Exit code when the app went away before the run finished.</summary>
    public const int ExitAppGone = 2;

    /// <summary>Exit code when the app's messages broke the protocol.</summary>
    public const int ExitProtocolError = 3;

    private readonly IpcChannel _channel;
    private readonly Func<string, IScriptEngine?> _engines;

    public WorkerSession(Stream input, Stream output, Func<string, IScriptEngine?> engines)
    {
        _channel = new IpcChannel(input, output, IpcProtocol.MaxAppFrameBytes);
        _engines = engines;
    }

    public int Run()
    {
        try
        {
            _channel.Write(IpcMessage.Create(IpcProtocol.Hello));
            var run = _channel.Read();
            if (run is null)
            {
                return ExitAppGone;
            }

            string engineName;
            ScriptRequest request;
            try
            {
                (engineName, request) = ReadRun(run);
            }
            catch (IpcProtocolException ex)
            {
                WriteFailed(ErrorCode.Internal, $"The worker could not read the run request: {ex.Message}");
                return ExitProtocolError;
            }

            var engine = _engines(engineName);
            if (engine is null)
            {
                WriteFailed(ErrorCode.Internal, $"The worker has no script engine named '{IpcMessage.Shorten(engineName)}'.");
                return ExitCompleted;
            }

            Execute(engine, request);
            return ExitCompleted;
        }
        catch (WorkerChannelClosedException)
        {
            return ExitAppGone;
        }
        catch (IOException)
        {
            return ExitAppGone;
        }
        catch (IpcProtocolException ex)
        {
            Console.Error.WriteLine($"local-mcp script worker: protocol error: {ex.Message}");
            return ExitProtocolError;
        }
    }

    private void Execute(IScriptEngine engine, ScriptRequest request)
    {
        JsonObject final;
        try
        {
            var result = engine.RunAsync(request, new WorkerHostProxy(_channel), CancellationToken.None).GetAwaiter().GetResult();
            final = Done(result, request.Limits);
        }
        catch (LocalMcpException ex)
        {
            // A failed run keeps the console it captured (SPEC 9.1), capped like done's.
            final = ScriptFailure.ReadConsole(ex) is { } console
                ? Failed(ex.Code, ex.Message, console.Console, console.Truncated, request.Limits)
                : Failed(ex.Code, ex.Message);
        }
        catch (OutOfMemoryException)
        {
            final = Failed(ErrorCode.LimitExceeded, $"The script used more memory than its limit of {request.Limits.MaxMemoryBytes / (1024 * 1024)} MiB.");
        }
        catch (InsufficientExecutionStackException)
        {
            final = Failed(ErrorCode.LimitExceeded, "The script nested calls too deeply.");
        }
        catch (Exception ex) when (ex is not (WorkerChannelClosedException or IpcProtocolException or IOException))
        {
            // An engine bug. The app logs this text and shows the agent a generic message.
            final = Failed(ErrorCode.Internal, $"{ex.GetType().FullName}: {ex.Message}");
        }

        _channel.Write(final);
    }

    private static (string Engine, ScriptRequest Request) ReadRun(JsonObject run)
    {
        if (IpcMessage.TypeOf(run) != IpcProtocol.Run)
        {
            throw new IpcProtocolException("Expected a run message.");
        }

        IpcMessage.AllowOnly(run, "engine", "source", "args", "limits");
        var engine = IpcMessage.RequiredString(run, "engine");
        var source = IpcMessage.RequiredString(run, "source");
        var limits = IpcValues.DecodeLimits(IpcMessage.RequiredObject(run, "limits"));
        var argsArray = IpcMessage.OptionalArray(run, "args");
        var args = new List<JsonNode?>(argsArray.Count);
        foreach (var arg in argsArray)
        {
            args.Add(arg?.DeepClone());
        }

        return (engine, new ScriptRequest(source, args, limits));
    }

    /// <summary>
    /// The <c>done</c> message. The engine enforces the output and console caps; they are
    /// checked again here so that the app's checks are a second line, not the only one.
    /// </summary>
    private static JsonObject Done(ScriptResult result, ScriptLimits limits)
    {
        var output = result.Output?.DeepClone();
        if (output is not null && JsonSerializer.SerializeToUtf8Bytes(output, IpcJson.Options).Length > limits.MaxOutputBytes)
        {
            return Failed(
                ErrorCode.LimitExceeded,
                $"The value passed to output() is larger than {limits.MaxOutputBytes} bytes.",
                result.Console,
                result.ConsoleTruncated,
                limits);
        }

        var (console, truncated) = Cap(result.Console, result.ConsoleTruncated, limits);
        var message = IpcMessage.Create(IpcProtocol.Done);
        message["output"] = output;
        message["console"] = console;
        message["console_truncated"] = truncated;
        return message;
    }

    private static JsonObject Failed(ErrorCode code, string text)
    {
        var message = IpcMessage.Create(IpcProtocol.Failed);
        message["code"] = code.ToWire();
        message["message"] = text;
        return message;
    }

    /// <summary>A <c>failed</c> message that also carries the console captured before the failure, when there is any.</summary>
    private static JsonObject Failed(ErrorCode code, string text, string? console, bool truncated, ScriptLimits limits)
    {
        var message = Failed(code, text);
        if (!string.IsNullOrEmpty(console) || truncated)
        {
            var (capped, cut) = Cap(console, truncated, limits);
            message["console"] = capped;
            message["console_truncated"] = cut;
        }

        return message;
    }

    private static (string Console, bool Truncated) Cap(string? console, bool truncated, ScriptLimits limits)
    {
        var text = console ?? string.Empty;
        return Encoding.UTF8.GetByteCount(text) > limits.MaxConsoleBytes
            ? (Utf8Text.Truncate(text, limits.MaxConsoleBytes), true)
            : (text, truncated);
    }

    private void WriteFailed(ErrorCode code, string text) => _channel.Write(Failed(code, text));
}
