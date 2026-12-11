using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>
/// A stand-in for WP 10B's bridge: no pipe. It writes the call's args to <c>args.json</c> in the
/// run folder, and its <see cref="FakeBridge.Output"/> is <c>output.json</c> there when a script
/// wrote one (see <see cref="WriteModule"/>), else <see cref="Output"/>.
/// </summary>
internal sealed class FakeBridgeFactory : IPythonHostBridgeFactory
{
    private readonly ConcurrentQueue<FakeBridge> _started = new();

    public string ModuleDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "local-mcp-fake-module");

    /// <summary>The output when the script wrote no <c>output.json</c>.</summary>
    public JsonNode? Output { get; set; }

    /// <summary>Called when a bridge starts (a test can inspect the run folder or fail).</summary>
    public Action<string>? OnStart { get; set; }

    public IReadOnlyList<FakeBridge> Started => _started.ToArray();

    /// <summary>A pure-Python <c>localmcp</c> module for the fake: <c>args</c> from args.json, <c>output()</c> to output.json.</summary>
    public static void WriteModule(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "localmcp.py"),
            """
            import json, os
            _folder = os.environ["TEMP"]
            with open(os.path.join(_folder, "args.json"), encoding="utf-8") as _f:
                args = json.load(_f)
            def output(value):
                with open(os.path.join(_folder, "output.json"), "w", encoding="utf-8") as f:
                    json.dump(value, f)
            """);
    }

    public Task<IPythonHostBridge> StartAsync(IScriptHost host, string runFolder, IReadOnlyList<JsonNode?> args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.WriteAllText(Path.Combine(runFolder, "args.json"), new JsonArray([.. args.Select(a => a?.DeepClone())]).ToJsonString());
        OnStart?.Invoke(runFolder);
        var bridge = new FakeBridge(this, runFolder, args);
        _started.Enqueue(bridge);
        return Task.FromResult<IPythonHostBridge>(bridge);
    }
}

internal sealed class FakeBridge(FakeBridgeFactory factory, string runFolder, IReadOnlyList<JsonNode?> args) : IPythonHostBridge
{
    public string PipeName { get; } = "local-mcp-fake-" + Guid.NewGuid().ToString("N");

    public string Token { get; } = "fake-token-" + Guid.NewGuid().ToString("N");

    public string ModuleDirectory => factory.ModuleDirectory;

    public string RunFolder => runFolder;

    public IReadOnlyList<JsonNode?> Args => args;

    public bool Disposed { get; private set; }

    public JsonNode? Output
    {
        get
        {
            var file = Path.Combine(runFolder, "output.json");
            return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) : factory.Output?.DeepClone();
        }
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
