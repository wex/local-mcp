using System.Globalization;
using System.Text.RegularExpressions;
using Acornima;
using Jint;
using Jint.Native;
using Jint.Runtime;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Runs one agent script in a Jint sandbox with the host API of SPEC 9.1 over an
/// <see cref="IScriptHost"/>. This is the engine the script worker (WP 2F) hosts; it is
/// stateless and thread-safe, and every run gets a fresh Jint engine, so nothing a script
/// does (prototype changes, globals) reaches another run.
/// </summary>
/// <remarks>
/// <para><b>Synchronous on purpose.</b> Jint runs on the calling thread, its memory limit
/// measures what the current thread allocates, and the script's host calls are blocking
/// function calls in JavaScript. <see cref="Run"/> therefore blocks its thread for the whole
/// run, host calls included (they are waited for with the run's timeout and cancellation).
/// Call it from a dedicated thread with at least <see cref="RecommendedStackSize"/> of stack,
/// never from a UI thread; a <see cref="SynchronizationContext"/> on the thread is suppressed
/// for the run so blocking on host tasks cannot deadlock.</para>
/// <para><b>Failures</b> (the <see cref="IScriptRunner"/> contract): syntax errors and uncaught
/// exceptions throw <see cref="LocalMcpException"/> with <see cref="ErrorCode.ScriptError"/>
/// ("TypeError: x is not a function (line 3, column 7)"; an uncaught host error reads
/// "APPROVAL_DENIED: ..."); the timeout <see cref="ErrorCode.Timeout"/>; the memory, recursion,
/// statement and output limits <see cref="ErrorCode.LimitExceeded"/>; a host implementation
/// throwing something other than <see cref="LocalMcpException"/> <see cref="ErrorCode.Internal"/>;
/// cancellation <see cref="OperationCanceledException"/>. A failure keeps the console captured up
/// to that point in <see cref="LocalMcpException.Details"/> (<see cref="ScriptFailure"/>), when
/// there is any.</para>
/// <para><b>Host API</b> as the script sees it: <c>open(profile)</c> returns a frozen
/// connection <c>{ profile, query(sql, params), exec(sql, params), tables(schema?), describe(table) }</c>;
/// <c>workspace.query(sql, params)</c>; <c>args</c>; <c>output(value)</c>; <c>console.log(...)</c>.
/// <c>query</c> returns an array of row objects that also has non-enumerable <c>columns</c>
/// and <c>truncated</c> properties; <c>exec</c> returns <c>{ rows_affected, elapsed_ms }</c>;
/// <c>tables</c> and <c>describe</c> return the tool results' snake_case shapes. Host errors are
/// <c>Error</c>s with a <c>code</c> property (the wire code) that scripts may catch.
/// <c>output</c> serialises its value like <c>JSON.stringify</c> when called; the last call wins.</para>
/// </remarks>
public sealed partial class ScriptEngine
{
    /// <summary>Stack size for the thread that calls <see cref="Run"/>, so the recursion limit is reached before the native stack runs out.</summary>
    public const int RecommendedStackSize = 16 * 1024 * 1024;

    private readonly TimeProvider _time;

    public ScriptEngine()
        : this(TimeProvider.System)
    {
    }

    public ScriptEngine(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
    }

    /// <summary>Runs <paramref name="request"/> to completion on the calling thread. See the class remarks for threading and failures.</summary>
    public ScriptResult Run(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);
        Validate(request.Limits);
        cancellationToken.ThrowIfCancellationRequested();

        var limits = request.Limits;
        var started = _time.GetTimestamp();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            // The time limit counts script time only (ScriptClock); host calls are bounded
            // app-side by their own limits, so only cancellation stops a waiting host call.
            var clock = new ScriptClock(_time, limits.Timeout);
            using var engine = CreateEngine(limits, clock, cancellationToken);

            var console = new ConsoleBuffer(limits.MaxConsoleBytes);
            var api = new HostApi(engine, host, console, limits, clock, cancellationToken, cancellationToken);
            api.Install(request.Args ?? []);
            var rejections = new UnhandledRejections(engine);

            try
            {
                engine.Execute(request.Source ?? string.Empty, "script");
            }
            catch (Exception e)
            {
                throw WithConsole(Translate(e, limits, cancellationToken), console);
            }

            if (rejections.First is { } reason)
            {
                throw WithConsole(new LocalMcpException(ErrorCode.ScriptError, $"Uncaught (in promise) {reason}"), console);
            }

            return new ScriptResult(api.Output, console.ToString(), console.Truncated, (long)_time.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    /// <summary>A failed run keeps what it printed: the console goes into the error's details (cancellation carries none).</summary>
    private static Exception WithConsole(Exception error, ConsoleBuffer console) =>
        error is LocalMcpException failure ? ScriptFailure.WithConsole(failure, console.ToString(), console.Truncated) : error;

    internal static string TimeoutMessage(ScriptLimits limits) =>
        string.Create(CultureInfo.InvariantCulture, $"The script ran longer than its limit of {limits.Timeout.TotalSeconds:0.###} s.");

    private static Jint.Engine CreateEngine(ScriptLimits limits, ScriptClock clock, CancellationToken cancellationToken) =>
        new((engine, options) =>
        {
            options.Strict();

            // No CLR access of any kind: no AllowClr, no type references, no reflection.
            options.Interop.Enabled = false;
            options.Interop.AllowGetType = false;
            options.Interop.AllowSystemReflection = false;
            options.Interop.AllowWrite = false;

            // No require, and import() fails with a TypeError.
            options.Modules.RegisterRequire = false;
            options.Modules.ModuleLoader = new NoModuleLoader(engine);

            // The script is the only code that runs: no eval, no new Function("...").
            options.DisableStringCompilation();
            options.AgentCanSuspend = false;
            options.Culture = CultureInfo.InvariantCulture;

            options.Constraint(clock);
            options.LimitMemory(limits.MaxAllocatedBytes);
            options.LimitRecursion(limits.MaxRecursionDepth);
            options.MaxStatements((int)Math.Min(limits.MaxStatements, int.MaxValue - 1L));
            options.Constraints.StackOverflowGuard = true;
            options.Constraints.RegexTimeout = limits.Timeout;
            if (cancellationToken.CanBeCanceled)
            {
                options.CancellationToken(cancellationToken);
            }
        });

    private static Exception Translate(Exception e, ScriptLimits limits, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException("The script was cancelled.", e, cancellationToken);
        }

        return e switch
        {
            ScriptAbortException { Code: ErrorCode.Cancelled } => new OperationCanceledException("The script was cancelled.", e, cancellationToken),
            ScriptAbortException abort => new LocalMcpException(abort.Code, abort.Message, abort.InnerException),
            TimeoutException or RegexMatchTimeoutException => new LocalMcpException(ErrorCode.Timeout, TimeoutMessage(limits), e),
            MemoryLimitExceededException or OutOfMemoryException => new LocalMcpException(
                ErrorCode.LimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"The script allocated more than {limits.MaxAllocatedBytes / (1024 * 1024)} MiB in total (garbage included) and was stopped."),
                e),
            RecursionDepthOverflowException or InsufficientExecutionStackException => new LocalMcpException(
                ErrorCode.LimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"The script went deeper than its recursion limit of {limits.MaxRecursionDepth} calls."),
                e),
            StatementsCountOverflowException => new LocalMcpException(
                ErrorCode.LimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"The script ran more than its limit of {limits.MaxStatements} statements."),
                e),
            JavaScriptException js => new LocalMcpException(ErrorCode.ScriptError, Describe(js), e),
            ParseErrorException parse => new LocalMcpException(
                ErrorCode.ScriptError,
                string.Create(CultureInfo.InvariantCulture, $"SyntaxError: {parse.Description} (line {parse.LineNumber}, column {parse.Column})"),
                e),
            ExecutionCanceledException => new OperationCanceledException("The script was cancelled.", e, cancellationToken),
            LocalMcpException => e,
            _ => new LocalMcpException(ErrorCode.Internal, "The script engine failed.", e),
        };
    }

    /// <summary>"Name: message (line L, column C)" of an uncaught exception or a syntax error.</summary>
    private static string Describe(JavaScriptException js)
    {
        var text = JsValues.DescribeError(js.Error) ?? js.Message;
        var at = At(js.Location);

        // Jint ends syntax error messages with "(script:line:column)"; say it once, in our form.
        var suffix = SourceSuffix().Match(text);
        if (suffix.Success)
        {
            text = text[..suffix.Index];
            if (at.Length == 0)
            {
                at = $" (line {suffix.Groups[1].Value}, column {suffix.Groups[2].Value})";
            }
        }

        return text + at;
    }

    [GeneratedRegex(@"\s*\(script:(\d+):(\d+)\)$")]
    private static partial Regex SourceSuffix();

    private static string At(in SourceLocation location) =>
        location.Start.Line > 0
            ? string.Create(CultureInfo.InvariantCulture, $" (line {location.Start.Line}, column {location.Start.Column + 1})")
            : string.Empty;

    private static void Validate(ScriptLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.Timeout, TimeSpan.Zero, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.MaxMemoryBytes, 0, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.MaxAllocatedBytes, 0, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegative(limits.MaxRecursionDepth, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.MaxStatements, 0, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegative(limits.MaxConsoleBytes, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.MaxOutputBytes, 0, nameof(limits));
    }

    /// <summary>Promise rejections nobody handled by the end of the run (an <c>async</c> function that threw).</summary>
    private sealed class UnhandledRejections
    {
        private readonly Dictionary<JsValue, JsValue> _pending = new(ReferenceEqualityComparer.Instance);

        public UnhandledRejections(Jint.Engine engine)
        {
            engine.Advanced.PromiseRejectionTracker += (_, e) =>
            {
                if (e.Operation == Jint.Native.Promise.PromiseRejectionOperation.Reject)
                {
                    _pending[e.Promise] = e.Value ?? JsValue.Undefined;
                }
                else
                {
                    _pending.Remove(e.Promise);
                }
            };
        }

        public string? First => _pending.Count == 0 ? null : Describe(_pending.Values.First());

        private static string Describe(JsValue reason) =>
            JsValues.DescribeError(reason)
            ?? (reason.IsString() ? reason.AsString()
                : reason.IsObject() || reason.IsSymbol() ? "a non-Error value"
                : TypeConverter.ToString(reason));
    }
}
