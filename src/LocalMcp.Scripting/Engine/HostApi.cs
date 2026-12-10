using System.Text.Json;
using System.Text.Json.Nodes;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// The globals of SPEC 9.1 for one run: <c>open</c>, <c>workspace</c>, <c>api</c> (PLAN 7g),
/// <c>args</c>, <c>output</c> and <c>console</c>. Every function is a plain JS function backed by a C#
/// lambda; no CLR object is ever handed to the script. The globals are non-writable and
/// non-configurable, and the objects behind them are frozen.
/// </summary>
/// <remarks>
/// Host calls run synchronously on the engine's thread (Jint is synchronous): the
/// <see cref="IScriptHost"/> task is waited for with the run's cancellation token. The wait
/// does not count toward the script's time limit (<see cref="ScriptClock"/>); host calls are
/// bounded app-side by their own limits (query timeouts, the two-minute approval).
/// </remarks>
internal sealed class HostApi
{
    private readonly Jint.Engine _engine;
    private readonly IScriptHost _host;
    private readonly ConsoleBuffer _console;
    private readonly ScriptLimits _limits;
    private readonly ScriptClock _clock;
    private readonly CancellationToken _hostToken;
    private readonly CancellationToken _runToken;

    public HostApi(
        Jint.Engine engine,
        IScriptHost host,
        ConsoleBuffer console,
        ScriptLimits limits,
        ScriptClock clock,
        CancellationToken hostToken,
        CancellationToken runToken)
    {
        _engine = engine;
        _host = host;
        _console = console;
        _limits = limits;
        _clock = clock;
        _hostToken = hostToken;
        _runToken = runToken;
    }

    /// <summary>The value of the last <c>output(...)</c> call; null if there was none.</summary>
    public JsonNode? Output { get; private set; }

    public void Install(IReadOnlyList<JsonNode?> args)
    {
        // A proposal that evaluates code strings in a fresh realm; nothing a script needs.
        _engine.Global.Delete("ShadowRealm");

        Global("open", Function("open", 1, (_, a) => Open(JsValues.RequiredString(Arg(a, 0), "open(profile): profile"))));
        Global("workspace", Frozen(("query", Function("query", 2, (_, a) =>
        {
            var sql = JsValues.RequiredString(Arg(a, 0), "workspace.query(sql, params): sql");
            var parameters = JsValues.ToParameters(Arg(a, 1));
            return JsValues.FromQueryResult(_engine, Call(ct => _host.WorkspaceQueryAsync(sql, parameters, ct)));
        }))));
        Global("api", Frozen(
            ("get", Function("get", 3, (_, a) =>
            {
                var api = JsValues.RequiredString(Arg(a, 0), "api.get(api, path, options): api");
                var path = JsValues.RequiredString(Arg(a, 1), "api.get(api, path, options): path");
                var request = ApiValues.Request(_engine, "GET", path, Arg(a, 2), "api.get(api, path, options)", allowMethod: true, allowForm: false);
                return ApiValues.FromResponse(_engine, Call(ct => _host.ApiGetAsync(api, request, ct)));
            })),
            ("request", Function("request", 4, (_, a) =>
            {
                var api = JsValues.RequiredString(Arg(a, 0), "api.request(api, method, path, options): api");
                var method = JsValues.RequiredString(Arg(a, 1), "api.request(api, method, path, options): method");
                var path = JsValues.RequiredString(Arg(a, 2), "api.request(api, method, path, options): path");
                var request = ApiValues.Request(_engine, method, path, Arg(a, 3), "api.request(api, method, path, options)", allowMethod: false, allowForm: true);
                return ApiValues.FromResponse(_engine, Call(ct => _host.ApiRequestAsync(api, request, ct)));
            })),
            ("graphql", Function("graphql", 4, (_, a) =>
            {
                var api = JsValues.RequiredString(Arg(a, 0), "api.graphql(api, query, variables, operationName): api");
                var query = JsValues.RequiredString(Arg(a, 1), "api.graphql(api, query, variables, operationName): query");
                var request = new GraphQlRequest(query)
                {
                    Variables = ApiValues.Variables(_engine, Arg(a, 2)),
                    OperationName = JsValues.OptionalString(Arg(a, 3), "api.graphql(api, query, variables, operationName): operationName"),
                };
                return ApiValues.FromResponse(_engine, Call(ct => _host.ApiGraphQlAsync(api, request, ct)));
            }))));
        Global("args", JsValues.FromJson(_engine, JsonSerializer.Serialize(args)));
        Global("output", Function("output", 1, (_, a) => SetOutput(Arg(a, 0))));
        Global("console", Frozen(("log", Function("log", 0, (_, a) => Log(a)))));
    }

    // Arguments are converted before the host is called: converting can run script (getters
    // on a params array), whose own failures and limit exceptions must not pass through Call.
    private JsObject Open(string requested)
    {
        // Fails at the open() line for a wrong name, with the host's UNKNOWN_PROFILE.
        var profile = Call(ct => _host.OpenAsync(requested, ct));
        return Connection(profile);
    }

    private JsObject Connection(string profile) => Frozen(
        ("profile", new JsString(profile)),
        ("query", Function("query", 2, (_, a) =>
        {
            var sql = JsValues.RequiredString(Arg(a, 0), "conn.query(sql, params): sql");
            var parameters = JsValues.ToParameters(Arg(a, 1));
            return JsValues.FromQueryResult(_engine, Call(ct => _host.QueryAsync(profile, sql, parameters, ct)));
        })),
        ("exec", Function("exec", 2, (_, a) =>
        {
            var sql = JsValues.RequiredString(Arg(a, 0), "conn.exec(sql, params): sql");
            var parameters = JsValues.ToParameters(Arg(a, 1));
            return JsValues.FromRecord(_engine, Call(ct => _host.ExecAsync(profile, sql, parameters, ct)));
        })),
        ("tables", Function("tables", 1, (_, a) =>
        {
            var schema = JsValues.OptionalString(Arg(a, 0), "conn.tables(schema): schema");
            return JsValues.FromRecord(_engine, Call(ct => _host.TablesAsync(profile, schema, ct)));
        })),
        ("describe", Function("describe", 1, (_, a) =>
        {
            var table = JsValues.RequiredString(Arg(a, 0), "conn.describe(table): table");
            return JsValues.FromRecord(_engine, Call(ct => _host.DescribeAsync(profile, table, ct)));
        })));

    /// <summary>
    /// <c>output(value)</c>: the value is serialised as <c>JSON.stringify</c> does at the time of
    /// the call (later changes to the object do not show) and the last call wins. A value
    /// without a JSON form (undefined, a function) sets the output to null.
    /// </summary>
    private JsValue SetOutput(JsValue value)
    {
        var json = JsValues.Stringify(_engine, value);
        if (json is null)
        {
            Output = null;
            return JsValue.Undefined;
        }

        var bytes = JsValues.Utf8Length(json);
        if (bytes > _limits.MaxOutputBytes)
        {
            throw new ScriptAbortException(
                ErrorCode.LimitExceeded,
                $"The script output is {bytes} bytes of JSON; the limit is {_limits.MaxOutputBytes} bytes. Return less data, or use the workspace for large results.");
        }

        try
        {
            // The default depth limit (64) is also what serialising the tool result allows.
            Output = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw HostError(ErrorCode.Usage, "output(value): the value is nested more than 64 levels deep; flatten it.");
        }

        return JsValue.Undefined;
    }

    private JsValue Log(JsValue[] arguments)
    {
        if (_console.IsFull)
        {
            return JsValue.Undefined;
        }

        _console.AppendLine(string.Join(' ', arguments.Select(v => JsValues.ConsoleText(_engine, v))));
        return JsValue.Undefined;
    }

    /// <summary>Runs one host call and waits for it, translating its failure for the script.</summary>
    private T Call<T>(Func<CancellationToken, Task<T>> call)
    {
        try
        {
            _clock.Pause();
            Task<T> task;
            try
            {
                task = call(_hostToken);
                if (!task.IsCompleted)
                {
                    try
                    {
                        // Returns early when the run is cancelled, even if the host ignores the token.
                        task.Wait(_hostToken);
                    }
                    catch (AggregateException)
                    {
                        // The task failed; GetResult below rethrows its own exception unwrapped.
                    }
                }
            }
            finally
            {
                _clock.Resume();
            }

            return task.GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not JavaScriptException and not ScriptAbortException)
        {
            throw Translate(e);
        }
    }

    private Exception Translate(Exception e) => e switch
    {
        LocalMcpException host => HostError(host.Code, host.Message),
        OperationCanceledException when _hostToken.IsCancellationRequested => Stopped(),
        OperationCanceledException => HostError(ErrorCode.Cancelled, "The host call was cancelled."),
        _ => new ScriptAbortException(ErrorCode.Internal, "A host call failed unexpectedly.", e),
    };

    /// <summary>The run's own cancellation, or its timeout, while a host call was waiting.</summary>
    private ScriptAbortException Stopped() => _runToken.IsCancellationRequested
        ? new ScriptAbortException(ErrorCode.Cancelled, "The script was cancelled.")
        : new ScriptAbortException(ErrorCode.Timeout, ScriptEngine.TimeoutMessage(_limits));

    /// <summary>A JS <c>Error</c> with the host's message and a <c>code</c> property holding the wire code.</summary>
    private JavaScriptException HostError(ErrorCode code, string message)
    {
        var error = _engine.Intrinsics.Error.Construct([new JsString(message)], _engine.Intrinsics.Error);
        error.DefineOwnProperty("code", new PropertyDescriptor(new JsString(code.ToWire()), PropertyFlag.ConfigurableEnumerableWritable));
        return new JavaScriptException(error);
    }

    private ClrFunction Function(string name, int length, Func<JsValue, JsValue[], JsValue> body) =>
        new(_engine, name, (thisValue, arguments) =>
        {
            try
            {
                return body(thisValue, arguments);
            }
            catch (LocalMcpException e)
            {
                // Argument checks (USAGE) raised before the host is reached.
                throw HostError(e.Code, e.Message);
            }
        }, length, PropertyFlag.Configurable);

    private JsObject Frozen(params (string Name, JsValue Value)[] properties)
    {
        var obj = new JsObject(_engine);
        foreach (var (name, value) in properties)
        {
            obj.DefineOwnProperty(name, new PropertyDescriptor(value, PropertyFlag.Enumerable));
        }

        obj.PreventExtensions();
        return obj;
    }

    private void Global(string name, JsValue value) =>
        _engine.Global.DefineOwnProperty(name, new PropertyDescriptor(value, PropertyFlag.None));

    private static JsValue Arg(JsValue[] arguments, int index) =>
        index < arguments.Length ? arguments[index] : JsValue.Undefined;
}
