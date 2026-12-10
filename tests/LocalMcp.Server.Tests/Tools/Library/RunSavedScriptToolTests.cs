using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Library;

public sealed class RunSavedScriptToolTests
{
    private const string SalesSource = "output(args[0] + ':' + args[1])";

    private static SavedScript Sales() => new()
    {
        Name = "monthly-sales",
        Description = "Sales per month.",
        Source = SalesSource,
        Parameters =
        [
            new ScriptParameter("from", "First day."),
            new ScriptParameter("to", "Last day."),
            new ScriptParameter("limit", "Most rows.", Required: false),
        ],
    };

    private static Dictionary<string, object?> Run(string name = "monthly-sales", string? args = null, int? timeout = null)
    {
        var a = Args(("name", name));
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

    private static ScriptResult Ok(JsonNode? output = null, string console = "") => new(output, console, false, 5);

    private static async Task<TestServer> StartAsync(params SavedScript[] scripts)
    {
        var server = await TestServer.StartAsync();
        foreach (var s in scripts)
        {
            await server.Library.SaveAsync(s, TestContext.Current.CancellationToken);
        }

        return server;
    }

    [Fact]
    public async Task Lists_run_saved_script_like_run_js_with_only_its_own_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tool = (await client.ListToolsAsync(cancellationToken: ct)).Single(t => t.Name == "run_saved_script");

        var schema = tool.ProtocolTool.InputSchema;
        Assert.Equal(["name", "args", "timeout_seconds"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["name"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        var annotations = tool.ProtocolTool.Annotations!;
        Assert.False(annotations.ReadOnlyHint);
        Assert.True(annotations.DestructiveHint);
        Assert.False(annotations.IdempotentHint);
        Assert.False(annotations.OpenWorldHint);
        foreach (var phrase in new[] { "list_saved_scripts", "args", "run_js", "allow_writes_without_asking", "USAGE", "SCRIPT_ERROR" })
        {
            Assert.Contains(phrase, tool.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Run_js_description_points_at_the_saved_scripts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tool = (await client.ListToolsAsync(cancellationToken: ct)).Single(t => t.Name == "run_js");

        Assert.Contains("list_saved_scripts", tool.Description, StringComparison.Ordinal);
        Assert.Contains("run_saved_script", tool.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_saved_source_args_and_default_limits_reach_the_runner_and_the_result_has_the_run_js_shape()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(new JsonObject { ["sum"] = 3 }, "a\n", true, 42));
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Run("MONTHLY-SALES", """["2026-01-01", "2026-12-31", {"k": [true, null]}]"""), cancellationToken: ct));

        Assert.Equal("""{"output":{"sum":3},"console":"a\n","console_truncated":true,"elapsed_ms":42}""", json.GetRawText());
        var request = Assert.Single(server.Scripts.Requests);
        Assert.Equal(SalesSource, request.Source);
        Assert.Equal("""["2026-01-01","2026-12-31",{"k":[true,null]}]""", new JsonArray(request.Args.Select(a => a?.DeepClone()).ToArray()).ToJsonString());
        Assert.Equal(ScriptLimits.Default, request.Limits);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(600, 60)]
    public async Task Timeout_seconds_can_only_lower_the_timeout(int requested, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(Ok());
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_saved_script", Run(args: """["a", "b"]""", timeout: requested), cancellationToken: ct));

        var limits = server.Scripts.Requests.Single().Limits;
        Assert.Equal(ScriptLimits.Default with { Timeout = TimeSpan.FromSeconds(expected) }, limits);
    }

    [Fact]
    public async Task One_activity_entry_naming_the_script_and_recording_its_source()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Scripts.OnRun = async (_, _, _) =>
        {
            server.Time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
            return Ok(1);
        };
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync("run_saved_script", Run("Monthly-Sales", """["a", "b"]"""), cancellationToken: ct));

        var entry = server.Activity.Entries.Single();
        Assert.Equal("run_saved_script", entry.Tool);
        Assert.Equal("claude-code", entry.Client);
        Assert.Equal(SalesSource, entry.Statement);
        Assert.Equal("""{"name":"monthly-sales"}""", entry.ArgumentsJson);
        Assert.Equal("""["a","b"]""", entry.ParametersJson);
        Assert.Null(entry.Profile);
        Assert.Null(entry.Error);
        Assert.Equal(250, entry.ElapsedMs);
    }

    [Fact]
    public async Task Optional_parameters_may_be_left_out_and_extra_args_are_passed_on()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(Ok());
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_saved_script", Run(args: """["a", null]"""), cancellationToken: ct));
        Success(await client.CallToolAsync("run_saved_script", Run(args: """["a", "b", 3, 4]"""), cancellationToken: ct));

        Assert.Equal([2, 4], server.Scripts.Requests.Select(r => r.Args.Count));
    }

    [Theory]
    [InlineData(null, "from, to")]
    [InlineData("[]", "from, to")]
    [InlineData("""["2026-01-01"]""", "to")]
    public async Task Missing_required_arguments_are_USAGE_naming_them_and_nothing_runs(string? args, string missing)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("run_saved_script", Run(args: args), cancellationToken: ct), "USAGE");

        Assert.Contains($"missing required argument{(missing.Contains(',', StringComparison.Ordinal) ? "s" : string.Empty)} {missing}.", message, StringComparison.Ordinal);
        Assert.Contains("[from, to, limit (optional)]", message, StringComparison.Ordinal);
        Assert.Empty(server.Scripts.Requests);
        var entry = server.Activity.Entries.Single();
        Assert.Equal(ErrorCode.Usage, entry.Error);
        Assert.Equal(SalesSource, entry.Statement);
        Assert.Equal("""{"name":"monthly-sales"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task An_unknown_name_is_USAGE_pointing_at_list_saved_scripts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("run_saved_script", Run("nope"), cancellationToken: ct), "USAGE");

        Assert.Contains("'nope'", message, StringComparison.Ordinal);
        Assert.Contains("list_saved_scripts", message, StringComparison.Ordinal);
        Assert.Empty(server.Scripts.Requests);
        var entry = server.Activity.Entries.Single();
        Assert.Equal("run_saved_script", entry.Tool);
        Assert.Equal(ErrorCode.Usage, entry.Error);
        Assert.Null(entry.Statement);
        Assert.Equal("""{"name":"nope"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task A_disabled_script_is_USAGE_like_an_unknown_one_and_its_source_is_not_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales() with { EnabledForAgents = false });
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("run_saved_script", Run(args: """["a", "b"]"""), cancellationToken: ct), "USAGE");

        Assert.Contains("list_saved_scripts", message, StringComparison.Ordinal);
        Assert.Empty(server.Scripts.Requests);
        var entry = server.Activity.Entries.Single();
        Assert.Null(entry.Statement);
        Assert.Equal("""{"name":"monthly-sales"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task A_requested_name_is_logged_as_an_argument_never_as_the_statement()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var client = await server.ConnectAsync("x", ct);

        Error(await client.CallToolAsync("run_saved_script", Run("a\nconn.exec('drop table t')"), cancellationToken: ct), "USAGE");
        Error(await client.CallToolAsync("run_saved_script", Run(new string('n', 300)), cancellationToken: ct), "USAGE");

        var entries = server.Activity.Entries;
        Assert.All(entries, e => Assert.Null(e.Statement));
        Assert.Equal("a\nconn.exec('drop table t')", (string?)JsonNode.Parse(entries[0].ArgumentsJson!)!["name"]);
        Assert.Equal(new string('n', 256) + "...", (string?)JsonNode.Parse(entries[1].ArgumentsJson!)!["name"]);
    }

    [Theory]
    [InlineData("""{"name": "   "}""")]
    [InlineData("""{}""")]
    [InlineData("""{"name": 5}""")]
    [InlineData("""{"name": "monthly-sales", "args": {"a": 1}}""")]
    [InlineData("""{"name": "monthly-sales", "args": ["a", "b"], "timeout_seconds": 0}""")]
    public async Task Bad_arguments_are_USAGE_and_nothing_runs(string arguments)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        var client = await server.ConnectAsync("x", ct);

        var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!;
        Error(await client.CallToolAsync("run_saved_script", args, cancellationToken: ct), "USAGE");

        Assert.Empty(server.Scripts.Requests);
        Assert.Equal(ErrorCode.Usage, server.Activity.Entries.Single().Error);
    }

    [Theory]
    [InlineData(ErrorCode.ScriptError, "SCRIPT_ERROR")]
    [InlineData(ErrorCode.Timeout, "TIMEOUT")]
    [InlineData(ErrorCode.LimitExceeded, "LIMIT_EXCEEDED")]
    [InlineData(ErrorCode.Internal, "INTERNAL")]
    public async Task Runner_failures_map_to_their_code_and_are_logged(ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Scripts.OnRun = (_, _, _) => throw new LocalMcpException(code, "ReferenceError: x is not defined (line 1, column 8)");
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("run_saved_script", Run(args: """["a", "b"]"""), cancellationToken: ct), wire);

        Assert.Equal("ReferenceError: x is not defined (line 1, column 8)", message);
        var entry = server.Activity.Entries.Single();
        Assert.Equal("run_saved_script", entry.Tool);
        Assert.Equal(SalesSource, entry.Statement);
        Assert.Equal("""{"name":"monthly-sales"}""", entry.ArgumentsJson);
        Assert.Equal("""["a","b"]""", entry.ParametersJson);
        Assert.Equal(code, entry.Error);
    }

    [Theory]
    [InlineData(ErrorCode.ScriptError, "SCRIPT_ERROR")]
    [InlineData(ErrorCode.Timeout, "TIMEOUT")]
    [InlineData(ErrorCode.LimitExceeded, "LIMIT_EXCEEDED")]
    public async Task A_failed_run_returns_its_console_in_the_error_details(ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Scripts.OnRun = (_, _, _) => throw new LocalMcpException(code, "it failed")
        {
            Details = new JsonObject { ["console"] = "step 1\nstep 2", ["console_truncated"] = true },
        };
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync("run_saved_script", Run(args: """["a", "b"]"""), cancellationToken: ct);

        Assert.Equal("it failed", Error(result, wire));
        Assert.Equal(
            "{\"error\":{\"code\":\"" + wire + "\",\"message\":\"it failed\",\"details\":{\"console\":\"step 1\\nstep 2\",\"console_truncated\":true}}}",
            Structured(result).GetRawText());
        var entry = server.Activity.Entries.Single();
        Assert.Equal("it failed", entry.Message);
        Assert.Equal(code, entry.Error);
    }

    [Fact]
    public async Task A_library_that_cannot_be_read_is_an_error_result()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(configure: s => s.AddSingleton<IScriptLibrary>(new BrokenScriptLibrary()));
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("run_saved_script", Run(), cancellationToken: ct), "INTERNAL");

        Assert.Equal(BrokenScriptLibrary.Message, message);
        Assert.Empty(server.Scripts.Requests);
        var entry = server.Activity.Entries.Single();
        Assert.Equal(ErrorCode.Internal, entry.Error);
        Assert.Null(entry.Statement);
        Assert.Equal("""{"name":"monthly-sales"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task Host_calls_are_logged_under_run_saved_script()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        server.Runner.OnQuery = (_, _) => Task.FromResult(new QueryResult([new ColumnInfo("n", "INTEGER")], [new JsonObject { ["n"] = 1 }], 1, false, 3));
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var rows = await host.QueryAsync("local", "select n from t where a = ?", [5L], token);
            return Ok(rows.RowCount);
        };
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_saved_script", Run(args: """["a", "b"]"""), cancellationToken: ct));

        var entries = server.Activity.Entries;
        Assert.Equal(["run_saved_script/query", "run_saved_script"], entries.Select(e => e.Tool));
        Assert.Equal("select n from t where a = ?", entries[0].Statement);
        Assert.Equal("local", entries[0].Profile);
        Assert.Equal(1, entries[0].RowCount);
        Assert.Equal(entries[1].SessionId, entries[0].SessionId);
    }

    [Fact]
    public async Task While_paused_it_fails_without_running()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(Sales());
        var client = await server.ConnectAsync("x", ct);
        server.Pause.Pause();

        Error(await client.CallToolAsync("run_saved_script", Run(args: """["a", "b"]"""), cancellationToken: ct), "PAUSED");
        Assert.Empty(server.Scripts.Requests);
    }
}
