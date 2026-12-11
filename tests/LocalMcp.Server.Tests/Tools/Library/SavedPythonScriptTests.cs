using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Tools.Python;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Testing;
using ModelContextProtocol.Client;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Library;

/// <summary>Saved Python scripts in <c>list_saved_scripts</c> and <c>run_saved_script</c> (PLAN 7h, WP 10D).</summary>
public sealed class SavedPythonScriptTests
{
    private const string Source = "# /// script\n# dependencies = [\"pyserial\"]\n# ///\nimport localmcp\nlocalmcp.output(localmcp.args)\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SavedScript Reader(bool runWithoutAsking = false, bool allowWrites = false) => new()
    {
        Name = "read-sensor",
        Description = "Reads the sensor on a serial port.",
        Language = ScriptLanguage.Python,
        Source = Source,
        Parameters = [new ScriptParameter("port", "COM port."), new ScriptParameter("baud", "Baud rate.", Required: false)],
        RunWithoutAsking = runWithoutAsking,
        AllowWritesWithoutAsking = allowWrites,
    };

    private static SavedScript JavaScript() => new() { Name = "js-report", Source = "output(1)" };

    private static async Task<(TestServer Server, FakePythonRuntime Runtime, InMemoryPythonSettings Settings)> StartAsync(bool enabled = true, params SavedScript[] scripts)
    {
        var started = await PythonToolServer.StartAsync(enabled);
        foreach (var script in scripts)
        {
            await started.Server.Library.SaveAsync(script, Ct);
        }

        return started;
    }

    private static Task<ModelContextProtocol.Protocol.CallToolResult> RunAsync(McpClient client, string args, string name = "read-sensor") =>
        client.CallToolAsync("run_saved_script", new Dictionary<string, object?> { ["name"] = name, ["args"] = JsonDocument.Parse(args).RootElement }, cancellationToken: Ct).AsTask();

    private static List<string> Listed(JsonElement list) =>
        list.GetProperty("scripts").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();

    [Fact]
    public async Task Lists_a_Python_script_with_its_language_while_Python_can_run()
    {
        var (server, _, _) = await StartAsync(true, Reader(runWithoutAsking: true), JavaScript());
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        var json = Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: Ct));

        var scripts = json.GetProperty("scripts").EnumerateArray().ToList();
        Assert.Equal(["js-report", "read-sensor"], scripts.Select(s => s.GetProperty("name").GetString()));
        Assert.Equal(["javascript", "python"], scripts.Select(s => s.GetProperty("language").GetString()));
        Assert.Equal([false, true], scripts.Select(s => s.GetProperty("run_without_asking").GetBoolean()));
        Assert.Equal(Source, scripts[1].GetProperty("source").GetString());
    }

    [Theory]
    [InlineData(false, PythonRuntimeState.Ready)]
    [InlineData(true, PythonRuntimeState.NotInstalled)]
    public async Task Python_scripts_are_not_listed_while_Python_cannot_run(bool enabled, PythonRuntimeState state)
    {
        var (server, runtime, _) = await StartAsync(enabled, Reader(), JavaScript());
        await using var _ = server;
        runtime.Status = runtime.Status with { State = state };
        var client = await server.ConnectAsync("x", Ct);

        Assert.Equal(["js-report"], Listed(Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));

        var message = Error(await RunAsync(client, """["COM3"]"""), "USAGE");
        Assert.Contains(enabled ? "not installed" : "turned off", message, StringComparison.Ordinal);
        Assert.Empty(runtime.Runs);
    }

    [Fact]
    public async Task Without_run_without_asking_it_asks_like_run_python_and_runs_with_its_args()
    {
        var (server, runtime, _) = await StartAsync(true, Reader());
        await using var _ = server;
        runtime.OnRun = (request, _, _) => Task.FromResult(PythonToolServer.Result(new JsonArray([.. request.Args.Select(a => a?.DeepClone())])));
        var client = await server.ConnectAsync("x", Ct);

        var json = Success(await RunAsync(client, """["COM3", 9600]"""));

        Assert.Equal("""["COM3",9600]""", json.GetProperty("output").GetRawText());
        Assert.Equal("3.14.0", json.GetProperty("python").GetString());
        var request = Assert.Single(server.Approvals.Requests);
        Assert.Equal(ApprovalKind.Python, request.Kind);
        Assert.Equal("run_saved_script: read-sensor", request.Tool);
        Assert.Equal(Source, request.Statement);
        Assert.True(request.OffersSessionApproval);
        Assert.Equal("""{"packages":["pyserial"],"python":"3.14.0","args":["COM3",9600]}""", request.ParametersJson);

        var entry = server.Activity.Entries.Single(e => e.Tool == "run_saved_script");
        Assert.Equal(Source, entry.Statement);
        Assert.Equal("""["COM3",9600]""", entry.ParametersJson);
        Assert.Equal("""{"name":"read-sensor","packages":["pyserial"],"python":"3.14.0","exit_code":0,"approval":"once"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task Run_without_asking_skips_the_prompt_and_the_entry_says_saved()
    {
        var (server, runtime, _) = await StartAsync(true, Reader(runWithoutAsking: true));
        await using var _ = server;
        server.Approvals.Decision = ApprovalDecision.Deny;
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.QueryAsync("local", "SELECT 1", [], ct);
            return PythonToolServer.Result();
        };
        server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        var client = await server.ConnectAsync("x", Ct);

        Success(await RunAsync(client, """["COM3"]"""));
        Success(await RunAsync(client, """["COM4"]"""));

        Assert.Empty(server.Approvals.Requests);
        Assert.Equal(2, runtime.Runs.Count);
        Assert.All(
            server.Activity.Entries.Where(e => e.Tool == "run_saved_script"),
            e => Assert.Equal("saved", RunPythonToolTests.Arguments(e)["approval"]!.GetValue<string>()));
        Assert.Equal(2, server.Activity.Entries.Count(e => e.Tool == "run_saved_script/query"));
    }

    [Fact]
    public async Task Allow_for_the_session_covers_the_saved_script_like_run_python()
    {
        var (server, runtime, _) = await StartAsync(true, Reader());
        await using var _ = server;
        server.Approvals.Decision = ApprovalDecision.AllowForSession;
        var client = await server.ConnectAsync("x", Ct);

        Success(await RunAsync(client, """["COM3"]"""));
        server.Approvals.Decision = ApprovalDecision.Deny;
        Success(await RunAsync(client, """["COM4"]"""));

        Assert.Single(server.Approvals.Requests);
        Assert.Equal(2, runtime.Runs.Count);
    }

    [Fact]
    public async Task Its_writes_follow_allow_writes_without_asking_as_for_JavaScript()
    {
        var (server, runtime, _) = await StartAsync(true, Reader(runWithoutAsking: true, allowWrites: true));
        await using var _ = server;
        await server.Profiles.SaveAsync(TestProfiles.Sqlite("rw", writeMode: WriteMode.Ask), Ct);
        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(3, 1));
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.ExecAsync("rw", "DELETE FROM readings", [], ct);
            return PythonToolServer.Result();
        };
        var client = await server.ConnectAsync("x", Ct);

        Success(await RunAsync(client, """["COM3"]"""));

        Assert.Empty(server.Approvals.Requests);
        var exec = server.Activity.Entries.Single(e => e.Tool == "run_saved_script/exec");
        Assert.Null(exec.Error);
        Assert.Contains("Pre-approved", exec.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Its_writes_still_ask_without_allow_writes_without_asking()
    {
        var (server, runtime, _) = await StartAsync(true, Reader(runWithoutAsking: true));
        await using var _ = server;
        await server.Profiles.SaveAsync(TestProfiles.Sqlite("rw", writeMode: WriteMode.Ask), Ct);
        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(3, 1));
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.ExecAsync("rw", "DELETE FROM readings", [], ct);
            return PythonToolServer.Result();
        };
        var client = await server.ConnectAsync("x", Ct);

        Success(await RunAsync(client, """["COM3"]"""));

        var request = Assert.Single(server.Approvals.Requests);
        Assert.Equal(ApprovalKind.Sql, request.Kind);
        Assert.Equal("run_saved_script: read-sensor", request.Tool);
    }

    [Fact]
    public async Task Missing_required_arguments_fail_with_USAGE_before_anyone_is_asked()
    {
        var (server, runtime, _) = await StartAsync(true, Reader());
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        var message = Error(await RunAsync(client, "[]"), "USAGE");

        Assert.Contains("port", message, StringComparison.Ordinal);
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(runtime.Runs);
    }

    [Fact]
    public async Task Run_without_asking_on_a_JavaScript_script_changes_nothing()
    {
        var (server, runtime, _) = await StartAsync(true, JavaScript() with { RunWithoutAsking = true });
        await using var _ = server;
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(JsonValue.Create(1), string.Empty, false, 1));
        var client = await server.ConnectAsync("x", Ct);

        var json = Success(await RunAsync(client, "[]", "js-report"));

        Assert.Equal(1, json.GetProperty("output").GetInt32());
        Assert.False(json.TryGetProperty("python", out var python));
        Assert.Empty(runtime.Runs);
        var listed = Success(await client.CallToolAsync("list_saved_scripts", cancellationToken: Ct)).GetProperty("scripts")[0];
        Assert.False(listed.GetProperty("run_without_asking").GetBoolean());
    }
}
