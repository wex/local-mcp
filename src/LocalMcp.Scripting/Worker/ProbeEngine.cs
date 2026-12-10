using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// A deterministic stand-in engine for testing the worker process and its IPC without
/// JavaScript. The app never selects it (it always asks for
/// <see cref="WorkerEngines.JavaScript"/>); the worker tests do, through the runner's options.
/// </summary>
/// <remarks>
/// The source is a JSON array of steps, run in order. Each step is an object with an
/// <c>op</c>:
/// <list type="bullet">
/// <item><c>echo</c>: adds <c>{"args": [...]}</c> to the results.</item>
/// <item><c>log</c> (<c>text</c>): appends a console line.</item>
/// <item><c>output</c> (<c>value</c>): sets the output; otherwise the output is the results array.</item>
/// <item><c>query</c>, <c>exec</c> (<c>profile</c>, <c>sql</c>, <c>params</c>), <c>tables</c>
/// (<c>profile</c>, <c>schema</c>), <c>describe</c> (<c>profile</c>, <c>table</c>),
/// <c>workspace</c> (<c>sql</c>, <c>params</c>): a host call whose result is added to the
/// results. With <c>"catch": true</c> a host error is added as <c>{"error": {code, message}}</c>;
/// otherwise it ends the script with <c>SCRIPT_ERROR</c> and the code in the message. In
/// <c>params</c>, integral numbers are long, other numbers double, and
/// <c>{"decimal": "1.5"}</c> is decimal.</item>
/// <item><c>api_get</c> (<c>api</c>, <c>path</c>, <c>query</c> as an object of strings),
/// <c>api_request</c> (<c>api</c>, <c>method</c>, <c>path</c>, <c>body</c>), <c>api_graphql</c>
/// (<c>api</c>, <c>query</c>, <c>variables</c>, <c>operation_name</c>): an API host call (PLAN 7g),
/// whose response is added to the results; <c>catch</c> as above.</item>
/// <item><c>throw</c> (<c>code</c>, <c>message</c>): fails with that error, carrying the console
/// logged so far.</item>
/// <item><c>spin</c>: a busy loop that never ends. <c>sleep</c> (<c>ms</c>).</item>
/// <item><c>alloc</c> (<c>mb</c> or forever, <c>native</c>): allocates and touches memory in
/// 1 MiB blocks, managed or native, and keeps it.</item>
/// <item><c>stack</c>: recurses until the stack check fails.</item>
/// <item><c>garbage</c> (<c>kind</c>: json, length, type, version, extra, call, params,
/// failed_console_*): writes a bad (or, for failed_console_big, oversized) frame straight to the
/// protocol stream, then hangs.</item>
/// <item><c>exit</c> (<c>code</c>): ends the process without a final message.</item>
/// <item><c>spawn</c>: tries to start <c>cmd.exe</c>; adds <c>"spawned"</c> or <c>"blocked"</c>.</item>
/// <item><c>env</c>: adds the names of the environment variables.</item>
/// <item><c>handle</c> (<c>value</c>): tries to write to that inherited pipe handle; adds true or false.</item>
/// </list>
/// </remarks>
internal sealed class ProbeEngine : IScriptEngine
{
    private const int Block = 1024 * 1024;

    private readonly Func<Stream> _rawOutput;

    // Keeps allocations alive.
    private readonly List<object> _kept = [];

    public ProbeEngine()
        : this(Console.OpenStandardOutput)
    {
    }

    public ProbeEngine(Func<Stream> rawOutput)
    {
        _rawOutput = rawOutput;
    }

    public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);
        var started = Stopwatch.GetTimestamp();

        JsonArray steps;
        try
        {
            steps = JsonNode.Parse(request.Source) as JsonArray ?? throw new LocalMcpException(ErrorCode.ScriptError, "The probe source must be a JSON array.");
        }
        catch (JsonException ex)
        {
            throw new LocalMcpException(ErrorCode.ScriptError, $"SyntaxError: {ex.Message}");
        }

        var results = new JsonArray();
        var console = new StringBuilder();
        JsonNode? output = null;
        var hasOutput = false;

        foreach (var node in steps)
        {
            var step = node as JsonObject ?? throw new LocalMcpException(ErrorCode.ScriptError, "Each probe step must be an object.");
            var op = (string?)step["op"];
            switch (op)
            {
                case "echo":
                    results.Add(new JsonObject { ["args"] = new JsonArray(request.Args.Select(a => a?.DeepClone()).ToArray()) });
                    break;
                case "log":
                    console.Append((string?)step["text"]).Append('\n');
                    break;
                case "output":
                    output = step["value"]?.DeepClone();
                    hasOutput = true;
                    break;
                case "query" or "exec" or "tables" or "describe" or "workspace":
                    results.Add(CallHost(host, op, step));
                    break;
                case "api_get" or "api_request" or "api_graphql":
                    results.Add(CallApi(host, op, step));
                    break;
                case "throw":
                    // Like the JavaScript engine, the failure keeps the console so far (uncapped: the worker caps it).
                    throw Engine.ScriptFailure.WithConsole(
                        new LocalMcpException(Enum.Parse<ErrorCode>((string)step["code"]!), (string)step["message"]!),
                        console.ToString(),
                        truncated: false);
                case "spin":
                    Spin();
                    break;
                case "sleep":
                    Thread.Sleep((int)step["ms"]!);
                    break;
                case "alloc":
                    results.Add(Allocate((int?)step["mb"], (bool?)step["native"] == true));
                    break;
                case "stack":
                    Recurse(0);
                    break;
                case "garbage":
                    WriteGarbage((string)step["kind"]!);
                    Thread.Sleep(Timeout.Infinite);
                    break;
                case "exit":
                    Environment.Exit((int)step["code"]!);
                    break;
                case "spawn":
                    results.Add(Spawn());
                    break;
                case "env":
                    results.Add(new JsonArray(Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase).Select(k => (JsonNode?)k).ToArray()));
                    break;
                case "handle":
                    results.Add(TryWriteHandle((string)step["value"]!));
                    break;
                default:
                    throw new LocalMcpException(ErrorCode.ScriptError, $"Unknown probe op '{op}'.");
            }
        }

        var text = console.ToString();
        var truncated = Encoding.UTF8.GetByteCount(text) > request.Limits.MaxConsoleBytes;
        if (truncated)
        {
            text = Utf8Text.Truncate(text, request.Limits.MaxConsoleBytes);
        }

        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return Task.FromResult(new ScriptResult(hasOutput ? output : results, text, truncated, elapsed));
    }

    private static JsonNode? CallHost(IScriptHost host, string op, JsonObject step)
    {
        var profile = (string?)step["profile"] ?? string.Empty;
        var parameters = Parameters(step["params"] as JsonArray);
        try
        {
            object result = op switch
            {
                "query" => host.QueryAsync(profile, (string)step["sql"]!, parameters, CancellationToken.None).GetAwaiter().GetResult(),
                "exec" => host.ExecAsync(profile, (string)step["sql"]!, parameters, CancellationToken.None).GetAwaiter().GetResult(),
                "tables" => host.TablesAsync(profile, (string?)step["schema"], CancellationToken.None).GetAwaiter().GetResult(),
                "describe" => host.DescribeAsync(profile, (string)step["table"]!, CancellationToken.None).GetAwaiter().GetResult(),
                _ => host.WorkspaceQueryAsync((string)step["sql"]!, parameters, CancellationToken.None).GetAwaiter().GetResult(),
            };
            return JsonSerializer.SerializeToNode(result, result.GetType(), Ipc.IpcJson.Options);
        }
        catch (LocalMcpException ex) when ((bool?)step["catch"] == true)
        {
            return new JsonObject { ["error"] = new JsonObject { ["code"] = ex.Code.ToWire(), ["message"] = ex.Message } };
        }
        catch (LocalMcpException ex)
        {
            throw new LocalMcpException(ErrorCode.ScriptError, $"{ex.Code.ToWire()}: {ex.Message}");
        }
    }

    private static JsonNode? CallApi(IScriptHost host, string op, JsonObject step)
    {
        var api = (string?)step["api"] ?? string.Empty;
        try
        {
            var response = op switch
            {
                "api_get" => host.ApiGetAsync(api, new ApiRequest("GET", (string)step["path"]!) { Query = Pairs(step["query"] as JsonObject) }, CancellationToken.None).GetAwaiter().GetResult(),
                "api_request" => host.ApiRequestAsync(
                    api,
                    new ApiRequest((string)step["method"]!, (string)step["path"]!) { Body = step["body"] is { } body ? new ApiBody { Json = body.DeepClone() } : null },
                    CancellationToken.None).GetAwaiter().GetResult(),
                _ => host.ApiGraphQlAsync(
                    api,
                    new GraphQlRequest((string)step["query"]!) { Variables = step["variables"]?.DeepClone() as JsonObject, OperationName = (string?)step["operation_name"] },
                    CancellationToken.None).GetAwaiter().GetResult(),
            };
            return JsonSerializer.SerializeToNode(response, Ipc.IpcJson.Options);
        }
        catch (LocalMcpException ex) when ((bool?)step["catch"] == true)
        {
            return new JsonObject { ["error"] = new JsonObject { ["code"] = ex.Code.ToWire(), ["message"] = ex.Message } };
        }
        catch (LocalMcpException ex)
        {
            throw new LocalMcpException(ErrorCode.ScriptError, $"{ex.Code.ToWire()}: {ex.Message}");
        }
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonObject? obj) =>
        obj is null ? [] : obj.Select(p => new KeyValuePair<string, string>(p.Key, (string)p.Value!)).ToList();

    private static object?[] Parameters(JsonArray? array) =>
        array is null
            ? []
            : array.Select(p => p switch
            {
                null => null,
                JsonObject o when o["decimal"] is { } d => (object?)decimal.Parse((string)d!, CultureInfo.InvariantCulture),
                JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.TryGetValue<long>(out var l) ? (object)l : v.GetValue<double>(),
                JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
                JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>(),
                // Anything else reaches the host proxy as a type it rejects with USAGE.
                _ => new Uri("about:blank"),
            }).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Spin()
    {
        var x = 0L;
        while (true)
        {
            x = unchecked((x * 31) + 7);
            if (x == long.MinValue)
            {
                Console.Error.Write(string.Empty);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return Recurse(depth + 1) + 1;
    }

    private string Allocate(int? megabytes, bool native)
    {
        var count = 0;
        while (megabytes is null || count < megabytes)
        {
            if (native)
            {
                var block = Marshal.AllocHGlobal(Block);
                for (var offset = 0; offset < Block; offset += 4096)
                {
                    Marshal.WriteByte(block, offset, 1);
                }

                _kept.Add(block);
            }
            else
            {
                var block = new byte[Block];
                for (var offset = 0; offset < Block; offset += 4096)
                {
                    block[offset] = 1;
                }

                _kept.Add(block);
            }

            count++;
        }

        return $"allocated {count} MiB";
    }

    private void WriteGarbage(string kind)
    {
        byte[] frame = kind switch
        {
            "json" => Frame("this is not json"u8.ToArray()),
            "length" => [0xFF, 0xFF, 0xFF, 0x7F, 1, 2, 3],
            "type" => Frame("""{"v":2,"type":"bogus"}"""u8.ToArray()),
            "version" => Frame("""{"v":99,"type":"done","output":null,"console":"","console_truncated":false}"""u8.ToArray()),
            "extra" => Frame("""{"v":2,"type":"done","output":1,"console":"","console_truncated":false,"also":1}"""u8.ToArray()),
            "call" => Frame("""{"v":2,"type":"call","id":1,"method":"drop_database","profile":"p"}"""u8.ToArray()),
            "params" => Frame("""{"v":2,"type":"call","id":1,"method":"query","profile":"p","sql":"select ?","params":[1]}"""u8.ToArray()),
            "failed_console_type" => Frame("""{"v":2,"type":"failed","code":"SCRIPT_ERROR","message":"x","console":5,"console_truncated":false}"""u8.ToArray()),
            "failed_console_flag_only" => Frame("""{"v":2,"type":"failed","code":"SCRIPT_ERROR","message":"x","console_truncated":true}"""u8.ToArray()),
            "failed_console_flag_missing" => Frame("""{"v":2,"type":"failed","code":"SCRIPT_ERROR","message":"x","console":"a"}"""u8.ToArray()),
            "failed_console_big" => Frame("""{"v":2,"type":"failed","code":"SCRIPT_ERROR","message":"x","console":"0123456789abcdef","console_truncated":false}"""u8.ToArray()),
            _ => throw new LocalMcpException(ErrorCode.ScriptError, $"Unknown garbage kind '{kind}'."),
        };

        var stream = _rawOutput();
        stream.Write(frame);
        stream.Flush();
    }

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[body.Length + 4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    private static string Spawn()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            process?.WaitForExit();
            return "spawned";
        }
        catch (Win32Exception)
        {
            return "blocked";
        }
    }

    private static bool TryWriteHandle(string value)
    {
        var handle = (nint)long.Parse(value, CultureInfo.InvariantCulture);
        if (OperatingSystem.IsWindows() && NativeMethods.IsStandardHandle(handle))
        {
            return false; // never touch (or close) the protocol pipe
        }

        try
        {
            using var stream = new AnonymousPipeClientStream(PipeDirection.Out, value);
            stream.WriteByte(42);
            stream.Flush();
            return true;
        }
#pragma warning disable CA1031 // Any failure means the handle is not usable, which is the answer.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }
}
