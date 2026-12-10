using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;
using LocalMcp.Scripting.Ipc;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// The app's <see cref="IScriptRunner"/>: each run gets a fresh worker process in its own job
/// object (<see cref="WorkerProcess"/>, <see cref="JobObject"/>), talks to it over
/// <see cref="IpcProtocol"/>, executes the worker's host calls through the run's
/// <see cref="IScriptHost"/>, and kills the worker when the run ends, however it ends.
/// </summary>
/// <remarks>
/// <para><b>Timeout.</b> <see cref="ScriptLimits.Timeout"/> (plus
/// <see cref="WorkerOptions.TimeoutGrace"/>, so the engine can report its own timeout first)
/// counts the time the app waits for the worker. Time the app spends serving a host call
/// (a query, or an approval prompt for <c>conn.exec</c>) does not count: those calls have
/// their own limits, and a prompt the user answers within its two minutes must not time the
/// script out. Past the deadline the worker is killed: <see cref="ErrorCode.Timeout"/>.</para>
/// <para><b>Memory.</b> Reaching the job's cap kills the worker:
/// <see cref="ErrorCode.LimitExceeded"/>. So does an <see cref="OutOfMemoryException"/> the
/// worker reports itself.</para>
/// <para><b>Failures.</b> A worker that cannot start, crashes, or breaks the protocol:
/// <see cref="ErrorCode.Internal"/> with a generic message; the details go to the log.
/// Cancellation kills the worker and throws <see cref="OperationCanceledException"/>.</para>
/// <para><b>Console of a failed run.</b> A failure the worker reports itself carries the console
/// it captured in <see cref="LocalMcpException.Details"/> (<see cref="ScriptFailure"/>). A worker
/// killed by the app (timeout, memory cap) or one that crashed leaves no console.</para>
/// <para>A pool of pre-started workers was not worth it: a start costs about a tenth of a
/// second against script runs that call databases, and a fresh process per run means no state
/// survives from one script to the next.</para>
/// </remarks>
internal sealed partial class WorkerScriptRunner : IScriptRunner
{
    private const int MaxOutputDepth = 48;
    private const int MaxMessageChars = 4 * 1024;
    private const string CrashedMessage = "The script worker stopped unexpectedly. The details are in the app's log.";
    private const string ProtocolMessage = "The script worker sent an invalid message and was stopped. The details are in the app's log.";
    private const string InternalMessage = "The script engine failed. The details are in the app's log.";

    /// <summary>Upper bound of a run's worker time, so absurd limits cannot overflow a timer.</summary>
    private static readonly TimeSpan MaxDeadline = TimeSpan.FromDays(1);

    private static readonly TimeSpan MemoryVerdictWait = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StandardErrorWait = TimeSpan.FromSeconds(1);

    private readonly WorkerOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkerScriptRunner> _logger;

    public WorkerScriptRunner(WorkerOptions options, TimeProvider time, ILogger<WorkerScriptRunner> logger)
    {
        _options = options;
        _time = time;
        _logger = logger;
    }

    public async Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new LocalMcpException(ErrorCode.Internal, "Scripts run only on Windows.");
        }

        var started = _time.GetTimestamp();
        WorkerProcess worker;
        try
        {
            worker = await WorkerProcess.StartAsync(
                _options.ExecutablePath,
                _options.Environment(request.Limits),
                _options.JobMemoryLimitBytes(request.Limits),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
        {
            LogStartFailed(ex, _options.ExecutablePath);
            throw new LocalMcpException(ErrorCode.Internal, "The script worker could not be started. The details are in the app's log.", ex);
        }

        await using (worker.ConfigureAwait(false))
        {
            _options.OnStarted?.Invoke(worker.ProcessId);
            var run = new Run(this, worker, request, host);
            try
            {
                var result = await run.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                return result with { ElapsedMs = (long)_time.GetElapsedTime(started).TotalMilliseconds };
            }
            catch (IpcProtocolException ex)
            {
                worker.Kill();
                LogProtocolViolation(ex, worker.ProcessId);
                throw new LocalMcpException(ErrorCode.Internal, ProtocolMessage, ex);
            }
            finally
            {
                worker.Kill();
                _options.OnFinished?.Invoke(new WorkerRunStats(worker.ProcessId, run.StartMs, worker.Job.PeakMemoryBytes, _options.JobMemoryLimitBytes(request.Limits), worker.Job.MemoryLimitHit));
            }
        }
    }

    /// <summary>One run's conversation with its worker.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class Run
    {
        private readonly WorkerScriptRunner _runner;
        private readonly WorkerProcess _worker;
        private readonly ScriptRequest _request;
        private readonly IScriptHost _host;
        private TimeSpan _workerTime;

        public Run(WorkerScriptRunner runner, WorkerProcess worker, ScriptRequest request, IScriptHost host)
        {
            _runner = runner;
            _worker = worker;
            _request = request;
            _host = host;
        }

        public long StartMs { get; private set; }

        private TimeProvider Time => _runner._time;

        private ScriptLimits Limits => _request.Limits;

        public async Task<ScriptResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            await HelloAsync(cancellationToken).ConfigureAwait(false);

            var run = IpcMessage.Create(IpcProtocol.Run);
            run["engine"] = _runner._options.Engine;
            run["source"] = _request.Source;
            run["args"] = new JsonArray(_request.Args.Select(a => a?.DeepClone()).ToArray());
            run["limits"] = IpcValues.EncodeLimits(Limits);
            if (!await TryWriteAsync(run, cancellationToken).ConfigureAwait(false))
            {
                return await CrashedAsync().ConfigureAwait(false);
            }

            var deadline = Limits.Timeout >= MaxDeadline - _runner._options.TimeoutGrace ? MaxDeadline : Limits.Timeout + _runner._options.TimeoutGrace;
            long lastId = 0;
            while (true)
            {
                var message = await ReadAsync(deadline - _workerTime, cancellationToken).ConfigureAwait(false);
                if (message is null)
                {
                    return await CrashedAsync().ConfigureAwait(false);
                }

                switch (IpcMessage.TypeOf(message))
                {
                    case IpcProtocol.Call:
                        var call = HostCallDispatcher.Parse(message, lastId);
                        lastId = call.Id;
                        var reply = await InvokeAsync(call, cancellationToken).ConfigureAwait(false);
                        if (!await TryWriteAsync(reply, cancellationToken).ConfigureAwait(false))
                        {
                            return await CrashedAsync().ConfigureAwait(false);
                        }

                        break;

                    case IpcProtocol.Done:
                        return Done(message);

                    case IpcProtocol.Failed:
                        throw await FailedAsync(message).ConfigureAwait(false);

                    default:
                        throw new IpcProtocolException($"Unexpected message type '{IpcMessage.Shorten(IpcMessage.TypeOf(message))}'.");
                }
            }
        }

        private async Task HelloAsync(CancellationToken cancellationToken)
        {
            var started = Time.GetTimestamp();
            using var timeout = new CancellationTokenSource(_runner._options.StartTimeout, Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            JsonObject? hello;
            try
            {
                hello = await _worker.Channel.ReadAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _worker.Kill();
                _runner.LogStartTimeout(_worker.ProcessId, _runner._options.StartTimeout);
                throw new LocalMcpException(ErrorCode.Internal, "The script worker did not start in time. The details are in the app's log.");
            }
            catch (OperationCanceledException)
            {
                _worker.Kill();
                throw;
            }

            StartMs = (long)Time.GetElapsedTime(started).TotalMilliseconds;
            if (hello is null)
            {
                await CrashedAsync().ConfigureAwait(false); // throws
                return;
            }

            if (IpcMessage.TypeOf(hello) != IpcProtocol.Hello)
            {
                throw new IpcProtocolException("The worker did not start with hello.");
            }

            IpcMessage.AllowOnly(hello);
        }

        /// <summary>Reads the next message, counting the wait as worker time; kills the worker past the deadline.</summary>
        private async Task<JsonObject?> ReadAsync(TimeSpan remaining, CancellationToken cancellationToken)
        {
            if (remaining <= TimeSpan.Zero)
            {
                throw TimedOut();
            }

            using var timeout = new CancellationTokenSource(remaining, Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var started = Time.GetTimestamp();
            try
            {
                return await _worker.Channel.ReadAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw TimedOut();
            }
            catch (OperationCanceledException)
            {
                _worker.Kill();
                throw;
            }
            finally
            {
                _workerTime += Time.GetElapsedTime(started);
            }
        }

        private LocalMcpException TimedOut()
        {
            _worker.Kill();
            if (_worker.Job.MemoryLimitHit)
            {
                return MemoryExceeded();
            }

            return new LocalMcpException(
                ErrorCode.Timeout,
                $"The script ran longer than its timeout of {Limits.Timeout.TotalSeconds:0.###} s and was stopped.");
        }

        private async Task<JsonObject> InvokeAsync(HostCallDispatcher.HostCall call, CancellationToken cancellationToken)
        {
            try
            {
                var result = await call.Invoke(_host, cancellationToken).ConfigureAwait(false);
                return HostCallDispatcher.Result(call.Id, result);
            }
            catch (LocalMcpException ex)
            {
                return HostCallDispatcher.Error(call.Id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _worker.Kill();
                throw;
            }
            catch (OperationCanceledException)
            {
                return HostCallDispatcher.Error(call.Id, ErrorCode.Cancelled, "The call was cancelled.");
            }
#pragma warning disable CA1031 // A host bug becomes an INTERNAL error the script can see; it is logged.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _runner.LogHostCallFailed(ex, call.Method);
                return HostCallDispatcher.Error(call.Id, ErrorCode.Internal, "local-mcp hit an internal error while running this call. The details are in the app's log.");
            }
        }

        private async Task<bool> TryWriteAsync(JsonObject message, CancellationToken cancellationToken)
        {
            try
            {
                await _worker.Channel.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (IOException)
            {
                return false; // the worker is gone; the caller finds out why
            }
            catch (OperationCanceledException)
            {
                _worker.Kill();
                throw;
            }
        }

        private ScriptResult Done(JsonObject message)
        {
            IpcMessage.AllowOnly(message, "output", "console", "console_truncated");
            var (console, truncated) = CappedConsole(IpcMessage.RequiredString(message, "console"), IpcMessage.RequiredBoolean(message, "console_truncated"));
            var output = IpcMessage.Detach(message, "output");

            if (Depth(output) > MaxOutputDepth)
            {
                throw ScriptFailure.WithConsole(
                    new LocalMcpException(ErrorCode.LimitExceeded, $"The value passed to output() is nested more than {MaxOutputDepth} levels deep."),
                    console,
                    truncated);
            }

            if (output is not null && JsonSerializer.SerializeToUtf8Bytes(output, IpcJson.Options).Length > Limits.MaxOutputBytes)
            {
                throw ScriptFailure.WithConsole(
                    new LocalMcpException(ErrorCode.LimitExceeded, $"The value passed to output() is larger than {Limits.MaxOutputBytes} bytes."),
                    console,
                    truncated);
            }

            return new ScriptResult(output, console, truncated, 0);
        }

        /// <summary>
        /// The error a <c>failed</c> message stands for, with the console the worker captured
        /// before the failure (validated and capped like <c>done</c>'s) in its details.
        /// </summary>
        private async Task<LocalMcpException> FailedAsync(JsonObject message)
        {
            IpcMessage.AllowOnly(message, "code", "message", "console", "console_truncated");
            var code = IpcMessage.ParseCode(IpcMessage.RequiredString(message, "code"));
            var text = IpcMessage.RequiredString(message, "message");
            if (text.Length > MaxMessageChars)
            {
                text = string.Concat(text.AsSpan(0, MaxMessageChars), "...");
            }

            var console = IpcMessage.OptionalString(message, "console");
            var truncated = false;
            if (console is not null)
            {
                (console, truncated) = CappedConsole(console, IpcMessage.RequiredBoolean(message, "console_truncated"));
            }
            else if (message.ContainsKey("console_truncated"))
            {
                throw new IpcProtocolException("Property 'console_truncated' without 'console'.");
            }

            var error = await FailureAsync(code, text).ConfigureAwait(false);
            return ScriptFailure.WithConsole(error, console, truncated);
        }

        private async Task<LocalMcpException> FailureAsync(ErrorCode code, string text)
        {
            switch (code)
            {
                case ErrorCode.ScriptError or ErrorCode.Timeout or ErrorCode.Usage:
                    return new LocalMcpException(code, text);

                case ErrorCode.LimitExceeded:
                    return await MemoryVerdictAsync().ConfigureAwait(false) ? MemoryExceeded() : new LocalMcpException(code, text);

                case ErrorCode.Internal:
                    if (await MemoryVerdictAsync().ConfigureAwait(false))
                    {
                        return MemoryExceeded();
                    }

                    _runner.LogEngineFailed(_worker.ProcessId, text);
                    return new LocalMcpException(ErrorCode.Internal, InternalMessage);

                default:
                    throw new IpcProtocolException($"The worker reported code {code.ToWire()}, which a run cannot end with.");
            }
        }

        /// <summary>The worker's console text cut to <see cref="ScriptLimits.MaxConsoleBytes"/>; the worker is not trusted to have done so.</summary>
        private (string Console, bool Truncated) CappedConsole(string console, bool truncated) =>
            Encoding.UTF8.GetByteCount(console) > Limits.MaxConsoleBytes
                ? (Utf8Text.Truncate(console, Limits.MaxConsoleBytes), true)
                : (console, truncated);

        /// <summary>The worker ended without a final message.</summary>
        private async Task<ScriptResult> CrashedAsync()
        {
            var limitHit = await MemoryVerdictAsync().ConfigureAwait(false);
            _worker.WaitForExit(TimeSpan.FromSeconds(2));
            if (limitHit)
            {
                throw MemoryExceeded();
            }

            var stderr = await _worker.GetStandardErrorAsync(StandardErrorWait).ConfigureAwait(false);
            _runner.LogWorkerCrashed(_worker.ProcessId, _worker.ExitCode, stderr);
            throw new LocalMcpException(ErrorCode.Internal, CrashedMessage);
        }

        /// <summary>Whether the job's memory cap was reached; waits briefly, since the notification can trail the worker's own error.</summary>
        private async Task<bool> MemoryVerdictAsync()
        {
            if (_worker.Job.MemoryLimitHit)
            {
                return true;
            }

            try
            {
                await _worker.Job.MemoryLimitReached.WaitAsync(MemoryVerdictWait, Time).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private LocalMcpException MemoryExceeded()
        {
            _worker.Kill();
            return new LocalMcpException(
                ErrorCode.LimitExceeded,
                $"The script used more memory than its limit of {Limits.MaxMemoryBytes / (1024 * 1024)} MiB and was stopped.");
        }

        private static int Depth(JsonNode? node) => node switch
        {
            JsonObject o => 1 + o.Select(p => Depth(p.Value)).DefaultIfEmpty(0).Max(),
            JsonArray a => 1 + a.Select(Depth).DefaultIfEmpty(0).Max(),
            _ => 0,
        };
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not start the script worker {Executable}.")]
    private partial void LogStartFailed(Exception exception, string executable);

    [LoggerMessage(Level = LogLevel.Error, Message = "Script worker {ProcessId} did not say hello within {Timeout}; it was killed.")]
    private partial void LogStartTimeout(int processId, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Error, Message = "Script worker {ProcessId} broke the IPC protocol; it was killed.")]
    private partial void LogProtocolViolation(Exception exception, int processId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Script worker {ProcessId} ended without a result (exit code {ExitCode}). Standard error: {StandardError}")]
    private partial void LogWorkerCrashed(int processId, uint? exitCode, string standardError);

    [LoggerMessage(Level = LogLevel.Error, Message = "The script engine in worker {ProcessId} failed: {Detail}")]
    private partial void LogEngineFailed(int processId, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Host call {Method} from a script failed with an unexpected exception.")]
    private partial void LogHostCallFailed(Exception exception, string method);
}
