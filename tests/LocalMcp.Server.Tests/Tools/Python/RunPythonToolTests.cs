using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary><c>run_python</c> through the real server (WP 10D): visibility, approval, the run and the activity log.</summary>
public sealed class RunPythonToolTests
{
    private const string Script =
        "# /// script\n# dependencies = [\"pyserial>=3.5\", \"six\"]\n# ///\nimport localmcp\nlocalmcp.output(len(localmcp.args))\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Run(string source = Script, string? args = null, int? timeout = null)
    {
        var a = Args(("source", source));
        if (args is not null)
        {
            a["args"] = JsonDocument.Parse(args).RootElement;
        }

        if (timeout is not null)
        {
            a["timeout_seconds"] = timeout;
        }

        return a;
    }

    private static Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(McpClient client, Dictionary<string, object?> args) =>
        client.CallToolAsync("run_python", args, cancellationToken: Ct).AsTask();

    [Fact]
    public async Task Is_listed_for_local_sessions_with_its_own_arguments_and_described()
    {
        var (server, _, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        var tool = (await client.ListToolsAsync(cancellationToken: Ct)).Single(t => t.Name == "run_python");

        var schema = tool.ProtocolTool.InputSchema;
        Assert.Equal(["source", "args", "timeout_seconds"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["source"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        var annotations = tool.ProtocolTool.Annotations!;
        Assert.False(annotations.ReadOnlyHint);
        Assert.True(annotations.DestructiveHint);
        Assert.True(annotations.OpenWorldHint);
        foreach (var phrase in new[] { "no sandbox", "# /// script", "localmcp.open", "import_file", "APPROVAL_DENIED", "SCRIPT_ERROR", "workspace" })
        {
            Assert.Contains(phrase, tool.Description, StringComparison.Ordinal);
        }

        Assert.Contains("run_python runs Python on the user's own computer, without a sandbox", client.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("PEP 723", client.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("localmcp.workspace.import_file", client.ServerInstructions, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, PythonRuntimeState.Ready)]
    [InlineData(true, PythonRuntimeState.NotInstalled)]
    [InlineData(true, PythonRuntimeState.Installing)]
    [InlineData(true, PythonRuntimeState.Failed)]
    [InlineData(true, PythonRuntimeState.UpdateNeeded)]
    public async Task Is_not_listed_while_Python_is_off_or_not_ready(bool enabled, PythonRuntimeState state)
    {
        var (server, _, _) = await PythonToolServer.StartAsync(enabled, state);
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        Assert.DoesNotContain(tools, t => t.Name == "run_python");
        Assert.Contains(tools, t => t.Name == "run_js");
        Assert.DoesNotContain("run_python", client.ServerInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_Python_runtime_the_tool_is_not_listed()
    {
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", Ct);

        Assert.DoesNotContain(await client.ListToolsAsync(cancellationToken: Ct), t => t.Name == "run_python");
    }

    [Fact]
    public async Task Turning_Python_off_after_the_list_was_built_refuses_the_call_with_USAGE()
    {
        var (server, runtime, settings) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);
        await settings.SaveAsync(settings.Current with { Enabled = false }, Ct);

        var message = Error(await CallAsync(client, Run()), "USAGE");
        Assert.Contains("turned off", message, StringComparison.Ordinal);

        await settings.SaveAsync(settings.Current with { Enabled = true }, Ct);
        runtime.Status = runtime.Status with { State = PythonRuntimeState.Installing };
        Assert.Contains("being installed", Error(await CallAsync(client, Run()), "USAGE"), StringComparison.Ordinal);
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(runtime.Runs);
    }

    [Fact]
    public async Task Asks_with_the_source_packages_python_and_args_and_runs_once_allowed()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        runtime.OnRun = (request, _, _) => Task.FromResult(PythonToolServer.Result(JsonValue.Create(request.Args.Count), "hello\n", packagesInstalled: true));
        var client = await server.ConnectAsync("agent-a", Ct);

        var json = Success(await CallAsync(client, Run(args: """["COM3", 9600]""")));

        Assert.Equal("""{"output":2,"console":"hello\n","console_truncated":false,"elapsed_ms":7,"packages_installed":true,"python":"3.14.0"}""", json.GetRawText());
        var request = Assert.Single(server.Approvals.Requests);
        Assert.Equal(ApprovalKind.Python, request.Kind);
        Assert.Equal("run_python", request.Tool);
        Assert.Equal(string.Empty, request.Profile);
        Assert.Equal(Script, request.Statement);
        Assert.True(request.OffersSessionApproval);
        Assert.Equal("agent-a", request.Client);
        Assert.Equal(ClientOrigin.Pipe, request.Origin);
        Assert.Equal("""{"packages":["pyserial>=3.5","six"],"python":"3.14.0","args":["COM3",9600]}""", request.ParametersJson);

        var run = Assert.Single(runtime.Runs);
        Assert.Equal(Script, run.Source);
        Assert.Equal(["\"COM3\"", "9600"], run.Args.Select(a => a!.ToJsonString()));
        Assert.Equal(PythonSettings.DefaultTimeout, run.Timeout);
    }

    [Fact]
    public async Task Allow_once_asks_again_for_the_same_script()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        Success(await CallAsync(client, Run()));
        Success(await CallAsync(client, Run()));

        Assert.Equal(2, server.Approvals.Requests.Count);
        Assert.Equal(2, runtime.Runs.Count);
        Assert.All(Entries(server), e => Assert.Equal("once", Arguments(e)["approval"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Allow_for_the_session_runs_the_same_script_without_asking_until_the_session_ends()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var (client, pipe) = await PythonToolServer.ConnectEndableAsync(server, "x", Ct);
        server.Approvals.Decision = ApprovalDecision.AllowForSession;

        Success(await CallAsync(client, Run(args: "[1]")));
        server.Approvals.Decision = ApprovalDecision.Deny;

        // Same source, packages and Python: no prompt, whatever the args and the time limit.
        Success(await CallAsync(client, Run(args: "[2, 3]", timeout: 5)));
        Success(await CallAsync(client, Run(Script.ReplaceLineEndings("\r\n"))));
        Assert.Single(server.Approvals.Requests);
        Assert.Equal(3, runtime.Runs.Count);
        Assert.Equal(["session", "session", "session"], Entries(server).Select(e => Arguments(e)["approval"]!.GetValue<string>()));

        // Changed code asks; so do changed packages.
        Error(await CallAsync(client, Run(Script + "print(1)\n")), "APPROVAL_DENIED");
        Error(await CallAsync(client, Run(Script.Replace("\"six\"", "\"six==1.17.0\"", StringComparison.Ordinal))), "APPROVAL_DENIED");
        Assert.Equal(3, server.Approvals.Requests.Count);

        // Another session asks, and so does a new one after the first has ended.
        var other = await server.ConnectAsync("y", Ct);
        Error(await CallAsync(other, Run()), "APPROVAL_DENIED");
        Assert.Equal(4, server.Approvals.Requests.Count);
        Assert.Equal(3, runtime.Runs.Count);

        var approvals = server.Services.GetRequiredService<SessionApprovals>();
        Assert.Equal(1, approvals.SessionCount);
        await client.DisposeAsync();
        await pipe.DisposeAsync();
        await WaitUntilAsync(() => approvals.SessionCount == 0, Ct);

        var (again, againPipe) = await PythonToolServer.ConnectEndableAsync(server, "x", Ct);
        await using (againPipe)
        {
            Error(await CallAsync(again, Run()), "APPROVAL_DENIED");
            Assert.Equal(5, server.Approvals.Requests.Count);
            await again.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_different_Python_version_is_not_covered_by_a_session_approval()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);
        server.Approvals.Decision = ApprovalDecision.AllowForSession;
        Success(await CallAsync(client, Run()));

        runtime.Status = runtime.Status with { PythonVersion = "3.14.1" };
        server.Approvals.Decision = ApprovalDecision.Deny;

        Error(await CallAsync(client, Run()), "APPROVAL_DENIED");
        Assert.Equal("""{"packages":["pyserial>=3.5","six"],"python":"3.14.1","args":[]}""", server.Approvals.Requests[1].ParametersJson);
    }

    [Fact]
    public async Task Denied_runs_nothing_and_says_so()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        server.Approvals.Decision = ApprovalDecision.Deny;
        var client = await server.ConnectAsync("x", Ct);

        var message = Error(await CallAsync(client, Run()), "APPROVAL_DENIED");

        Assert.Equal("The user denied this Python script; it was not run.", message);
        Assert.Empty(runtime.Runs);
        var entry = Assert.Single(Entries(server));
        Assert.Equal(ErrorCode.ApprovalDenied, entry.Error);
        Assert.Equal(Script, entry.Statement);
        Assert.Equal("""{"packages":["pyserial>=3.5","six"],"python":"3.14.0"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task An_unanswered_prompt_times_out_after_two_minutes()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        server.Approvals.Hang = true;
        var client = await server.ConnectAsync("x", Ct);

        var call = CallAsync(client, Run());
        await WaitUntilAsync(() => server.Approvals.Requests.Count == 1, Ct);
        server.Time.Advance(WriteGate.ApprovalTimeout - TimeSpan.FromSeconds(1));
        await Task.Delay(50, Ct);
        Assert.False(call.IsCompleted);

        server.Time.Advance(TimeSpan.FromSeconds(1));
        var message = Error(await call, "APPROVAL_TIMEOUT");

        Assert.Equal("The user did not answer the approval prompt within 2 minutes, so the Python script was not run.", message);
        Assert.Empty(runtime.Runs);
    }

    [Fact]
    public async Task Pausing_while_the_prompt_waits_fails_with_PAUSED_and_a_paused_server_refuses_at_once()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        server.Approvals.Hang = true;
        var client = await server.ConnectAsync("x", Ct);

        var call = CallAsync(client, Run());
        await WaitUntilAsync(() => server.Approvals.Requests.Count == 1, Ct);
        server.Pause.Pause();
        Error(await call, "PAUSED");

        Error(await CallAsync(client, Run()), "PAUSED");
        Assert.Single(server.Approvals.Requests);
        Assert.Empty(runtime.Runs);
    }

    [Theory]
    [InlineData("# /// script\n# dependencies = [\"a\"]\n", "not well-formed")]
    [InlineData("# /// script\n# [tool.uv]\n# index-url = \"https://example.com\"\n# ///\n", "[tool.uv]")]
    [InlineData("# /// script\n# dependencies = [\"pkg @ https://example.com/pkg.whl\"]\n# ///\n", "PyPI only")]
    public async Task A_bad_PEP_723_block_fails_with_USAGE_before_anyone_is_asked(string source, string expected)
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        var message = Error(await CallAsync(client, Run(source)), "USAGE");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(runtime.Runs);
    }

    [Fact]
    public async Task A_package_outside_the_allow_list_fails_with_USAGE_before_anyone_is_asked()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync(allowedPackages: ["pyserial"]);
        await using var _ = server;
        var client = await server.ConnectAsync("x", Ct);

        var message = Error(await CallAsync(client, Run()), "USAGE");

        Assert.Contains("six", message, StringComparison.Ordinal);
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(runtime.Runs);
    }

    [Fact]
    public async Task The_timeout_can_only_lower_the_settings_value()
    {
        var (server, runtime, settings) = await PythonToolServer.StartAsync();
        await using var _ = server;
        await settings.SaveAsync(settings.Current with { Timeout = TimeSpan.FromSeconds(90) }, Ct);
        server.Approvals.Decision = ApprovalDecision.AllowForSession;
        var client = await server.ConnectAsync("x", Ct);

        Success(await CallAsync(client, Run(timeout: 10)));
        Success(await CallAsync(client, Run(timeout: 600)));
        Error(await CallAsync(client, Run(timeout: 0)), "USAGE");

        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(90)], runtime.Runs.Select(r => r.Timeout));
    }

    [Fact]
    public async Task A_failing_script_passes_the_runtime_error_through_and_logs_its_exit_code()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        runtime.OnRun = (_, _, _) => throw new LocalMcpException(ErrorCode.ScriptError, "The Python script failed with exit code 1.")
        {
            Details = new JsonObject { ["exit_code"] = 1, ["console"] = "Traceback ...", ["console_truncated"] = false },
        };
        var client = await server.ConnectAsync("x", Ct);

        var result = await CallAsync(client, Run());

        Error(result, "SCRIPT_ERROR");
        var details = Structured(result).GetProperty("error").GetProperty("details");
        Assert.Equal("Traceback ...", details.GetProperty("console").GetString());
        Assert.Equal(1, details.GetProperty("exit_code").GetInt32());
        var entry = Assert.Single(Entries(server));
        Assert.Equal(ErrorCode.ScriptError, entry.Error);
        Assert.Equal("""{"packages":["pyserial>=3.5","six"],"python":"3.14.0","exit_code":1,"approval":"once"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task The_activity_entry_records_source_args_packages_python_exit_code_and_approval()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.OpenAsync("local", ct);
            await host.QueryAsync("local", "SELECT 1", [], ct);
            return PythonToolServer.Result(exitCode: 0);
        };
        server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        var client = await server.ConnectAsync("x", Ct);

        Success(await CallAsync(client, Run(args: """["COM3"]""", timeout: 30)));

        var entry = server.Activity.Entries.Single(e => e.Tool == "run_python");
        Assert.Null(entry.Error);
        Assert.Equal(Script, entry.Statement);
        Assert.Equal("""["COM3"]""", entry.ParametersJson);
        Assert.Equal("""{"timeout_seconds":30,"packages":["pyserial>=3.5","six"],"python":"3.14.0","exit_code":0,"approval":"once"}""", entry.ArgumentsJson);
        var query = server.Activity.Entries.Single(e => e.Tool == "run_python/query");
        Assert.Equal("local", query.Profile);
        Assert.Equal("SELECT 1", query.Statement);
    }

    [Fact]
    public async Task A_truncated_query_result_inside_the_script_adds_a_warning()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.QueryAsync("local", "SELECT 1", [], ct);
            return PythonToolServer.Result();
        };
        server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult(truncated: true));
        var client = await server.ConnectAsync("x", Ct);

        var json = Success(await CallAsync(client, Run()));

        Assert.Contains("cut at its row or size limit", json.GetProperty("warning").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Writes_from_a_script_keep_their_own_approval()
    {
        var (server, runtime, _) = await PythonToolServer.StartAsync();
        await using var _ = server;
        await server.Profiles.SaveAsync(TestProfiles.Sqlite("rw", writeMode: WriteMode.Ask), Ct);
        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(1, 1));
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.ExecAsync("rw", "DELETE FROM t", [], ct);
            return PythonToolServer.Result();
        };
        var client = await server.ConnectAsync("x", Ct);

        Success(await CallAsync(client, Run()));

        Assert.Equal([ApprovalKind.Python, ApprovalKind.Sql], server.Approvals.Requests.Select(r => r.Kind));
        Assert.Equal("run_python", server.Approvals.Requests[1].Tool);
        Assert.Equal("DELETE FROM t", server.Approvals.Requests[1].Statement);
        Assert.Contains(server.Activity.Entries, e => e.Tool == "run_python/exec" && e.Error is null);
    }

    internal static List<ActivityEntry> Entries(TestServer server) => server.Activity.Entries.Where(e => e.Tool is "run_python" or "run_saved_script").ToList();

    internal static JsonObject Arguments(ActivityEntry entry) => JsonNode.Parse(entry.ArgumentsJson!)!.AsObject();
}
