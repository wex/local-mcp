using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

/// <summary>What holds for all workspace tools: schemas, annotations, errors, cancellation, pause, activity.</summary>
public sealed class WorkspaceToolsCommonTests
{
    public static TheoryData<string> Tools => new(WorkspaceHarness.AllTools);

    public static TheoryData<string, ErrorCode, string> ToolsAndCodes()
    {
        var data = new TheoryData<string, ErrorCode, string>();
        foreach (var tool in WorkspaceHarness.AllTools)
        {
            data.Add(tool, ErrorCode.Usage, "USAGE");
            data.Add(tool, ErrorCode.QueryError, "QUERY_ERROR");
            data.Add(tool, ErrorCode.LimitExceeded, "LIMIT_EXCEEDED");
            data.Add(tool, ErrorCode.Timeout, "TIMEOUT");
            data.Add(tool, ErrorCode.Internal, "INTERNAL");
        }

        return data;
    }

    [Fact]
    public async Task Lists_the_workspace_tools_with_annotations_and_only_their_own_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var tools = (await client.ListToolsAsync(cancellationToken: ct))
            .Where(t => WorkspaceHarness.AllTools.Contains(t.Name))
            .ToDictionary(t => t.Name);
        Assert.Equal(WorkspaceHarness.AllTools.Order(StringComparer.Ordinal), tools.Keys.Order(StringComparer.Ordinal));

        // (readOnly, destructive, idempotent); openWorld is false for all.
        var expected = new Dictionary<string, (bool ReadOnly, bool Destructive, bool Idempotent)>
        {
            ["list_shared_folders"] = (true, false, true),
            ["workspace_tables"] = (true, false, true),
            ["workspace_load"] = (false, false, true),
            ["workspace_query"] = (false, false, false),
            ["workspace_import"] = (false, false, true),
            ["workspace_export"] = (false, true, true),
            ["workspace_save"] = (false, true, true),
            ["workspace_open"] = (false, false, true),
            ["list_saved_workspaces"] = (true, false, true),
        };
        foreach (var (name, hints) in expected)
        {
            var tool = tools[name];
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.False(string.IsNullOrWhiteSpace(tool.ProtocolTool.Title));
            var annotations = tool.ProtocolTool.Annotations;
            Assert.NotNull(annotations);
            Assert.True(hints.ReadOnly == annotations.ReadOnlyHint, $"{name} readOnlyHint");
            Assert.True(hints.Destructive == annotations.DestructiveHint, $"{name} destructiveHint");
            Assert.True(hints.Idempotent == annotations.IdempotentHint, $"{name} idempotentHint");
            Assert.False(annotations.OpenWorldHint);
        }

        // Injected services (session, executor, workspace manager, loader, shared folders, server) stay out of the schemas.
        Assert.Empty(Properties(tools["list_shared_folders"]));
        Assert.Empty(Properties(tools["workspace_tables"]));
        Assert.Equal(
            ["table", "profile", "sql", "params", "api", "path", "query", "headers", "method", "body", "graphql", "variables", "paginate", "records_path", "replace", "max_rows", "max_bytes", "timeout_seconds"],
            Properties(tools["workspace_load"]));
        Assert.Equal(["sql", "params", "max_rows", "max_bytes", "timeout_seconds"], Properties(tools["workspace_query"]));
        Assert.Equal(["path", "table", "format", "sheet", "replace"], Properties(tools["workspace_import"]));
        Assert.Equal(["sql", "path", "params", "format", "sheet", "overwrite"], Properties(tools["workspace_export"]));
        Assert.Equal(["name", "path", "overwrite"], Properties(tools["workspace_save"]));
        Assert.Equal(["name", "path", "replace"], Properties(tools["workspace_open"]));
        Assert.Empty(Properties(tools["list_saved_workspaces"]));

        Assert.Empty(Required(tools["list_shared_folders"]));
        Assert.Empty(Required(tools["workspace_tables"]));
        Assert.Equal(["table"], Required(tools["workspace_load"]));
        Assert.Equal(["sql"], Required(tools["workspace_query"]));
        Assert.Equal(["path", "table"], Required(tools["workspace_import"]));
        Assert.Equal(["sql", "path"], Required(tools["workspace_export"]));
        Assert.Empty(Required(tools["workspace_save"]));
        Assert.Empty(Required(tools["workspace_open"]));

        Assert.Equal("boolean", PropertyType(tools["workspace_load"], "replace"));
        Assert.Equal("integer", PropertyType(tools["workspace_load"], "max_rows"));
        Assert.Equal("boolean", PropertyType(tools["workspace_export"], "overwrite"));
        Assert.Equal("array", PropertyType(tools["workspace_query"], "params"));

        Assert.Contains("workspace_load", client.ServerInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Descriptions_lead_from_db_query_to_the_workspace_and_to_list_shared_folders()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);
        var tools = (await client.ListToolsAsync(cancellationToken: ct)).ToDictionary(t => t.Name, t => t.Description);

        Assert.Contains("db_query", tools["workspace_load"], StringComparison.Ordinal);
        Assert.Contains("truncated", tools["workspace_load"], StringComparison.Ordinal);
        Assert.Contains("workspace_query", tools["workspace_load"], StringComparison.Ordinal);
        Assert.Contains("list_shared_folders", tools["workspace_import"], StringComparison.Ordinal);
        Assert.Contains("list_shared_folders", tools["workspace_export"], StringComparison.Ordinal);
        Assert.Contains("<folder name>/<relative path>", tools["list_shared_folders"], StringComparison.Ordinal);
        Assert.Contains("workspace_export", tools["workspace_query"], StringComparison.Ordinal);
        Assert.Contains("workspace_load", tools["workspace_export"], StringComparison.Ordinal);
        Assert.Contains("workspace_open", tools["workspace_save"], StringComparison.Ordinal);
        Assert.Contains("list_saved_workspaces", tools["workspace_save"], StringComparison.Ordinal);
        Assert.Contains("list_saved_workspaces", tools["workspace_open"], StringComparison.Ordinal);
        Assert.Contains("workspace_open", tools["list_saved_workspaces"], StringComparison.Ordinal);
        Assert.Contains("workspace_save", tools["workspace_tables"], StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ToolsAndCodes))]
    public async Task Errors_from_the_workspace_reach_the_agent_with_their_code(string tool, ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        harness.Behave(_ => Task.FromException(new LocalMcpException(code, $"message for {wire}")));
        var client = await harness.ConnectAsync(ct);

        var message = Error(await WorkspaceHarness.CallAsync(client, tool, ct), wire);

        Assert.Equal($"message for {wire}", message);
        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal(tool, entry.Tool);
        Assert.Equal(code, entry.Error);
        Assert.Equal($"message for {wire}", entry.Message);
        Assert.Null(entry.RowCount);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task Unexpected_exception_is_INTERNAL_with_a_generic_message(string tool)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        harness.Behave(_ => Task.FromException(new InvalidOperationException(@"C:\Users\secret\workspace.duckdb is broken")));
        var client = await harness.ConnectAsync(ct);

        var result = await WorkspaceHarness.CallAsync(client, tool, ct);
        Error(result, "INTERNAL");

        Assert.DoesNotContain("secret", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", harness.Server.Activity.Entries.Single().Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task Client_cancellation_cancels_the_work_and_is_logged_as_CANCELLED(string tool)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        harness.Behave(async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        var client = await harness.ConnectAsync(ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var call = WorkspaceHarness.CallAsync(client, tool, cts.Token).AsTask();
        await started.Task.WaitAsync(ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await WaitUntilAsync(() => harness.Server.Activity.Entries.Count == 1, ct);
        var entry = harness.Server.Activity.Entries.Single();
        Assert.Equal(tool, entry.Tool);
        Assert.Equal(ErrorCode.Cancelled, entry.Error);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task Pausing_cancels_a_running_call_with_PAUSED(string tool)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        var started = new TaskCompletionSource();
        harness.Behave(async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        var client = await harness.ConnectAsync(ct);

        var call = WorkspaceHarness.CallAsync(client, tool, ct).AsTask();
        await started.Task.WaitAsync(ct);
        harness.Server.Pause.Pause();

        Error(await call, "PAUSED");
        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal(tool, entry.Tool);
        Assert.Equal(ErrorCode.Paused, entry.Error);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task While_paused_nothing_runs(string tool)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        var ran = false;
        harness.Behave(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        var workspacesCreated = 0;
        var configure = harness.Server.Workspaces.Configure;
        harness.Server.Workspaces.Configure = ws =>
        {
            Interlocked.Increment(ref workspacesCreated);
            configure?.Invoke(ws);
        };
        harness.Server.Pause.Pause();
        var client = await harness.ConnectAsync(ct);

        Error(await WorkspaceHarness.CallAsync(client, tool, ct), "PAUSED");

        Assert.False(ran);
        Assert.Equal(0, workspacesCreated);
        Assert.Empty(harness.Server.Loader.Requests);
        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal(ErrorCode.Paused, entry.Error);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task A_successful_call_writes_one_activity_entry_for_the_session(string tool)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await WorkspaceHarness.StartAsync();
        harness.Behave(_ =>
        {
            harness.Server.Time.Advance(TimeSpan.FromMilliseconds(40));
            return Task.CompletedTask;
        });
        var client = await harness.Server.ConnectAsync("claude-code", ct);

        Success(await WorkspaceHarness.CallAsync(client, tool, ct));

        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal(tool, entry.Tool);
        Assert.Equal("claude-code", entry.Client);
        Assert.Equal(32, entry.SessionId.Length);
        Assert.Equal(40, entry.ElapsedMs);
        Assert.Null(entry.Error);
        Assert.Null(entry.Message);
        Assert.NotNull(entry.RowCount);
    }

    private static string[] Properties(ModelContextProtocol.Client.McpClientTool tool) =>
        tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(p => p.Name).ToArray()
            : [];

    private static string[] Required(ModelContextProtocol.Client.McpClientTool tool) =>
        tool.ProtocolTool.InputSchema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(r => r.GetString()!).ToArray()
            : [];

    private static string? PropertyType(ModelContextProtocol.Client.McpClientTool tool, string name)
    {
        var type = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty(name).GetProperty("type");
        return type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(t => t.GetString()).First(t => t != "null")
            : type.GetString();
    }
}
