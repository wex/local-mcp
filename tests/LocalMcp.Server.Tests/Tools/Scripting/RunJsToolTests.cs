using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Scripting;

public sealed class RunJsToolTests
{
    private static Dictionary<string, object?> Script(string source = "output(1)", string? args = null, int? timeout = null)
    {
        var a = Args(("script", source));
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

    [Fact]
    public async Task Lists_run_js_with_annotations_and_only_its_own_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tool = (await client.ListToolsAsync(cancellationToken: ct)).Single(t => t.Name == "run_js");

        var schema = tool.ProtocolTool.InputSchema;
        Assert.Equal(["script", "args", "timeout_seconds"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["script"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        var annotations = tool.ProtocolTool.Annotations!;
        Assert.False(annotations.ReadOnlyHint);
        Assert.True(annotations.DestructiveHint);
        Assert.False(annotations.IdempotentHint);
        Assert.False(annotations.OpenWorldHint);
        foreach (var phrase in new[] { "open(profile)", "conn.query", "conn.exec", "workspace.query", "output(value)", "console.log", "write mode", "approval", "32 KiB", "db_query", "workspace tools" })
        {
            Assert.Contains(phrase, tool.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Script_args_and_default_limits_reach_the_runner_and_the_result_has_the_spec_shape()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(new JsonObject { ["sum"] = 3 }, "a\nb\n", true, 42));
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script("output(args[0] + args[1])", """[1, 2, {"k": [true, null]}, null, "s"]"""), cancellationToken: ct));

        Assert.Equal("""{"output":{"sum":3},"console":"a\nb\n","console_truncated":true,"elapsed_ms":42}""", json.GetRawText());
        var request = Assert.Single(server.Scripts.Requests);
        Assert.Equal("output(args[0] + args[1])", request.Source);
        Assert.Equal("""[1,2,{"k":[true,null]},null,"s"]""", new JsonArray(request.Args.Select(a => a?.DeepClone()).ToArray()).ToJsonString());
        Assert.Equal(ScriptLimits.Default, request.Limits);
    }

    [Fact]
    public async Task Output_null_is_still_present_and_args_default_to_empty()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(Ok());
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("""{"output":null,"console":"","console_truncated":false,"elapsed_ms":5}""", json.GetRawText());
        Assert.Empty(server.Scripts.Requests.Single().Args);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(60, 60)]
    [InlineData(600, 60)]
    public async Task Timeout_seconds_can_only_lower_the_timeout(int requested, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => Task.FromResult(Ok());
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_js", Script(timeout: requested), cancellationToken: ct));

        var limits = server.Scripts.Requests.Single().Limits;
        Assert.Equal(TimeSpan.FromSeconds(expected), limits.Timeout);
        Assert.Equal(ScriptLimits.Default with { Timeout = limits.Timeout }, limits);
    }

    [Theory]
    [InlineData("""{"script": "output(1)", "timeout_seconds": 0}""")]
    [InlineData("""{"script": "output(1)", "timeout_seconds": -3}""")]
    [InlineData("""{"script": "   "}""")]
    [InlineData("""{}""")]
    [InlineData("""{"script": "output(1)", "args": {"a": 1}}""")]
    [InlineData("""{"script": 5}""")]
    public async Task Bad_arguments_are_USAGE_and_nothing_runs(string arguments)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!;
        Error(await client.CallToolAsync("run_js", args, cancellationToken: ct), "USAGE");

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
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => throw new LocalMcpException(code, "ReferenceError: x is not defined (line 1, column 8)");
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync("run_js", Script("output(x)", "[7]"), cancellationToken: ct);
        var message = Error(result, wire);

        Assert.Equal("ReferenceError: x is not defined (line 1, column 8)", message);
        Assert.False(Structured(result).GetProperty("error").TryGetProperty("details", out _)); // none without a console
        var entry = server.Activity.Entries.Single();
        Assert.Equal("run_js", entry.Tool);
        Assert.Equal("output(x)", entry.Statement);
        Assert.Equal("[7]", entry.ParametersJson);
        Assert.Null(entry.ArgumentsJson);
        Assert.Equal(code, entry.Error);
        Assert.Null(entry.Profile);
    }

    [Theory]
    [InlineData(ErrorCode.ScriptError, "SCRIPT_ERROR")]
    [InlineData(ErrorCode.Timeout, "TIMEOUT")]
    [InlineData(ErrorCode.LimitExceeded, "LIMIT_EXCEEDED")]
    [InlineData(ErrorCode.Internal, "INTERNAL")]
    public async Task A_failed_run_returns_its_console_in_the_error_details_and_logs_only_the_message(ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = (_, _, _) => throw new LocalMcpException(code, "Error: boom (line 2, column 1)")
        {
            Details = new JsonObject { ["console"] = "rows 3\nä \"quoted\"", ["console_truncated"] = false },
        };
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync("run_js", Script("console.log('rows', 3); throw new Error('boom')"), cancellationToken: ct);

        Assert.Equal("Error: boom (line 2, column 1)", Error(result, wire));
        var error = Structured(result).GetProperty("error");
        Assert.Equal(["code", "message", "details"], error.EnumerateObject().Select(p => p.Name));
        Assert.Equal("rows 3\nä \"quoted\"", error.GetProperty("details").GetProperty("console").GetString());
        Assert.False(error.GetProperty("details").GetProperty("console_truncated").GetBoolean());

        // The text content carries the same JSON as the structured content.
        var text = Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal(Structured(result).GetRawText(), JsonDocument.Parse(text).RootElement.GetRawText());

        var entry = server.Activity.Entries.Single();
        Assert.Equal("Error: boom (line 2, column 1)", entry.Message);
        Assert.DoesNotContain("rows 3", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_description_says_console_output_comes_back_on_failure_too()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tools = await client.ListToolsAsync(cancellationToken: ct);

        foreach (var name in new[] { "run_js", "run_saved_script" })
        {
            var description = tools.Single(t => t.Name == name).Description;
            Assert.Contains("'details'", description, StringComparison.Ordinal);
            Assert.Contains("console_truncated", description, StringComparison.Ordinal);
        }

        Assert.Contains("Console output is returned on failure too", tools.Single(t => t.Name == "run_js").Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_activity_entry_for_the_run_with_the_script_as_statement()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Scripts.OnRun = async (_, _, _) =>
        {
            server.Time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
            return Ok(1);
        };
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync("run_js", Script("output(1)", """["a"]"""), cancellationToken: ct));

        var entry = server.Activity.Entries.Single();
        Assert.Equal("run_js", entry.Tool);
        Assert.Equal("claude-code", entry.Client);
        Assert.Equal("output(1)", entry.Statement);
        Assert.Equal("""["a"]""", entry.ParametersJson);
        Assert.Null(entry.Error);
        Assert.Equal(250, entry.ElapsedMs);
    }

    [Theory]
    [InlineData(1, "1 query result in this script was cut")]
    [InlineData(2, "2 query results in this script were cut")]
    public async Task A_truncated_query_result_adds_a_warning_to_the_run(int truncatedQueries, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(new QueryResult([new ColumnInfo("n", "INTEGER")], [new JsonObject { ["n"] = 1 }], 1, true, 3));
        server.Scripts.OnRun = async (_, host, token) =>
        {
            for (var i = 0; i < truncatedQueries; i++)
            {
                await host.QueryAsync("local", "select n from t", [], token);
            }

            return Ok(new JsonObject { ["sum"] = 1 });
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        var warning = json.GetProperty("warning").GetString();
        Assert.StartsWith(expected, warning, StringComparison.Ordinal);
        Assert.Contains("workspace_load", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_complete_query_result_adds_no_warning()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(new QueryResult([new ColumnInfo("n", "INTEGER")], [new JsonObject { ["n"] = 1 }], 1, false, 3));
        server.Scripts.OnRun = async (_, host, token) =>
        {
            await host.QueryAsync("local", "select n from t", [], token);
            return Ok();
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.False(json.TryGetProperty("warning", out _));
    }

    [Fact]
    public async Task The_description_tells_the_agent_about_truncated_and_columns()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tools = await client.ListToolsAsync(cancellationToken: ct);
        foreach (var name in new[] { "run_js", "run_saved_script" })
        {
            var description = tools.Single(t => t.Name == name).Description;
            Assert.Contains("truncated", description, StringComparison.Ordinal);
            Assert.Contains("warning", description, StringComparison.Ordinal);
        }

        Assert.Contains("'columns'", tools.Single(t => t.Name == "run_js").Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_queries_and_introspection_go_through_the_query_runner_and_are_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(new QueryResult([new ColumnInfo("n", "INTEGER")], [new JsonObject { ["n"] = 1 }, new JsonObject { ["n"] = 2 }], 2, false, 3));
        server.Runner.OnListTables = (_, _, _) => Task.FromResult<IReadOnlyList<TableInfo>>([new TableInfo(null, "orders", TableKind.Table)]);
        server.Runner.OnDescribe = (_, t, _) => Task.FromResult(new TableDescription(null, t, TableKind.Table, [], [], [], []));
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var rows = await host.QueryAsync("local", "select n from t where a = ? and b = ?", [5L, "x"], token);
            var tables = await host.TablesAsync("local", "main", token);
            var description = await host.DescribeAsync("local", "orders", token);
            return Ok(new JsonArray(rows.RowCount, tables.Count, description.Name));
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("[2,1,\"orders\"]", json.GetProperty("output").GetRawText());
        var request = Assert.Single(server.Runner.Requests);
        Assert.Equal(new StatementRequest("local", "select n from t where a = ? and b = ?", request.Parameters), request);
        Assert.Equal<object?>([5L, "x"], request.Parameters);
        Assert.Null(request.Limits); // the profile's own limits, as for db_query

        var entries = server.Activity.Entries;
        Assert.Equal(["run_js/query", "run_js/tables", "run_js/describe", "run_js"], entries.Select(e => e.Tool));
        Assert.All(entries, e => Assert.Equal(entries[^1].SessionId, e.SessionId));
        Assert.Equal("select n from t where a = ? and b = ?", entries[0].Statement);
        Assert.Equal("""[5,"x"]""", entries[0].ParametersJson);
        Assert.Equal("local", entries[0].Profile);
        Assert.Equal(2, entries[0].RowCount);
        Assert.Null(entries[0].ArgumentsJson);
        Assert.Equal(1, entries[1].RowCount);

        // Introspection has no SQL: the schema or table is an argument, never the statement.
        Assert.Null(entries[1].Statement);
        Assert.Equal("""{"schema":"main"}""", entries[1].ArgumentsJson);
        Assert.Null(entries[2].Statement);
        Assert.Equal("""{"table":"orders"}""", entries[2].ArgumentsJson);
    }

    [Fact]
    public async Task A_host_error_reaches_the_script_with_its_code_and_is_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => throw new LocalMcpException(ErrorCode.UnknownProfile, "There is no profile named 'nope'.");
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => host.QueryAsync("nope", "select 1", [], token));
            return Ok(ex.Code.ToWire());
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("\"UNKNOWN_PROFILE\"", json.GetProperty("output").GetRawText());
        var hostEntry = server.Activity.Entries[0];
        Assert.Equal("run_js/query", hostEntry.Tool);
        Assert.Equal(ErrorCode.UnknownProfile, hostEntry.Error);
        Assert.Null(hostEntry.RowCount);
        Assert.Null(server.Activity.Entries[1].Error); // the script itself caught it
    }

    [Fact]
    public async Task An_unexpected_host_exception_is_INTERNAL_without_its_detail()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => throw new InvalidOperationException("Host=db.internal;Password=hunter2");
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => host.QueryAsync("local", "select 1", [], token));
            return Ok(ex.Code.ToWire() + " " + ex.Message);
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.StartsWith("\"INTERNAL ", json.GetProperty("output").GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", json.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", server.Activity.Entries[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exec_with_write_mode_never_is_WRITE_NOT_ALLOWED_without_asking()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([TestProfiles.Sqlite("main", writeMode: WriteMode.Never)]);
        server.Scripts.OnRun = ExecScript;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("\"WRITE_NOT_ALLOWED\"", json.GetProperty("output").GetRawText());
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
        Assert.Equal(ErrorCode.WriteNotAllowed, server.Activity.Entries[0].Error);
        Assert.Equal("run_js/exec", server.Activity.Entries[0].Tool);
    }

    [Fact]
    public async Task Exec_with_write_mode_ask_runs_after_the_user_allows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([TestProfiles.Sqlite("Main", writeMode: WriteMode.Ask)]);
        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(4, 1));
        server.Approvals.Decision = ApprovalDecision.Allow;
        server.Scripts.OnRun = ExecScript;
        var client = await server.ConnectAsync("claude-desktop", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("4", json.GetProperty("output").GetRawText());
        var approval = Assert.Single(server.Approvals.Requests);
        Assert.Equal("claude-desktop", approval.Client);
        Assert.Equal("run_js", approval.Tool);
        Assert.Equal("Main", approval.Profile);
        Assert.Equal("update t set a = ? where id = ?", approval.Statement);
        Assert.Equal("""[1.5,7]""", approval.ParametersJson);
        Assert.Equal(server.Activity.Entries[0].SessionId, approval.SessionId);
        var exec = Assert.Single(server.Runner.Requests);
        Assert.Equal<object?>([1.5m, 7L], exec.Parameters);
        Assert.Equal(4, server.Activity.Entries[0].RowCount);
    }

    [Fact]
    public async Task Exec_with_write_mode_ask_denied_is_APPROVAL_DENIED_and_nothing_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([TestProfiles.Sqlite("main", writeMode: WriteMode.Ask)]);
        server.Approvals.Decision = ApprovalDecision.Deny;
        server.Scripts.OnRun = ExecScript;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("\"APPROVAL_DENIED\"", json.GetProperty("output").GetRawText());
        Assert.Single(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
        Assert.Equal(ErrorCode.ApprovalDenied, server.Activity.Entries[0].Error);
    }

    [Fact]
    public async Task Exec_with_write_mode_ask_is_validated_before_the_user_is_asked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([TestProfiles.Sqlite("main", writeMode: WriteMode.Ask)]);
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => host.ExecAsync("main", "delete from t; delete from u", [], token));
            return Ok(ex.Code.ToWire());
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("\"USAGE\"", json.GetProperty("output").GetRawText());
        Assert.Empty(server.Approvals.Requests);
    }

    [Fact]
    public async Task Exec_with_write_mode_allow_runs_without_asking()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync([TestProfiles.Sqlite("main", writeMode: WriteMode.Allow)]);
        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(4, 1));
        server.Scripts.OnRun = ExecScript;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_js", Script(), cancellationToken: ct));

        Assert.Equal("4", json.GetProperty("output").GetRawText());
        Assert.Empty(server.Approvals.Requests);
        Assert.Single(server.Runner.Requests);
    }

    [Fact]
    public async Task Workspace_query_reaches_the_sessions_own_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var seen = new List<(string Session, string Sql, IReadOnlyList<object?> Parameters, RequestedLimits? Limits)>();
        server.Workspaces.Configure = ws => ws.OnQuery = (sql, p, limits, _) =>
        {
            lock (seen)
            {
                seen.Add((ws.SessionId, sql, p, limits));
            }

            return Task.FromResult(new QueryResult([new ColumnInfo("n", "BIGINT")], [new JsonObject { ["n"] = 9 }], 1, false, 1));
        };
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var result = await host.WorkspaceQueryAsync("select count(*) n from loaded where k = ?", ["a"], token);
            return Ok(result.Rows[0]["n"]!.DeepClone());
        };
        var first = await server.ConnectAsync("one", ct);
        var second = await server.ConnectAsync("two", ct);

        Success(await first.CallToolAsync("run_js", Script(), cancellationToken: ct));
        Success(await second.CallToolAsync("run_js", Script(), cancellationToken: ct));

        var runs = server.Activity.Entries.Where(e => e.Tool == "run_js").ToList();
        Assert.Equal(runs.Select(r => r.SessionId), seen.Select(s => s.Session));
        Assert.NotEqual(seen[0].Session, seen[1].Session);
        Assert.All(seen, s =>
        {
            Assert.Equal("select count(*) n from loaded where k = ?", s.Sql);
            Assert.Equal<object?>(["a"], s.Parameters);
            Assert.Null(s.Limits);
        });
        var hostEntry = server.Activity.Entries.First(e => e.Tool == "run_js/workspace_query");
        Assert.Null(hostEntry.Profile);
        Assert.Equal("""["a"]""", hostEntry.ParametersJson);
        Assert.Equal(1, hostEntry.RowCount);
    }

    [Fact]
    public async Task Pausing_during_a_run_stops_it_with_PAUSED_and_cancels_the_host_call()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var queryStarted = new TaskCompletionSource();
        server.Runner.OnQuery = async (_, token) =>
        {
            queryStarted.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };
        server.Scripts.OnRun = async (_, host, token) =>
        {
            await host.QueryAsync("local", "select 1", [], token);
            return Ok();
        };
        var client = await server.ConnectAsync("x", ct);

        var call = client.CallToolAsync("run_js", Script(), cancellationToken: ct).AsTask();
        await queryStarted.Task.WaitAsync(ct);
        server.Pause.Pause();

        Error(await call, "PAUSED");
        var entries = server.Activity.Entries;
        Assert.Equal(["run_js/query", "run_js"], entries.Select(e => e.Tool));
        Assert.All(entries, e => Assert.Equal(ErrorCode.Paused, e.Error));
    }

    [Fact]
    public async Task While_paused_run_js_fails_without_running()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);
        server.Pause.Pause();

        Error(await client.CallToolAsync("run_js", Script(), cancellationToken: ct), "PAUSED");
        Assert.Empty(server.Scripts.Requests);
    }

    [Fact]
    public async Task Cancelling_the_call_cancels_the_script()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        server.Scripts.OnRun = async (_, _, token) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }

            return Ok();
        };
        var client = await server.ConnectAsync("x", ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var call = client.CallToolAsync("run_js", Script(), cancellationToken: cts.Token).AsTask();
        await started.Task.WaitAsync(ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    private static async Task<ScriptResult> ExecScript(ScriptRequest request, IScriptHost host, CancellationToken token)
    {
        try
        {
            var result = await host.ExecAsync("main", "update t set a = ? where id = ?", [1.5m, 7L], token);
            return Ok(result.RowsAffected);
        }
        catch (LocalMcpException ex)
        {
            return Ok(ex.Code.ToWire());
        }
    }
}
