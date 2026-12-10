using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using LocalMcp.App.Composition;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Transport;
using LocalMcp.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.App.Tests.Integration;

/// <summary>
/// Integration 2 end-to-end tests: the composed app with the real workspace (DuckDB), loader,
/// shared folders, script worker process and Jint engine, driven by an MCP client over the
/// pipe. Only the approval prompt is scripted; every path points at a temp folder.
/// </summary>
public sealed class ComposedWorkspaceTests : IAsyncLifetime
{
    private static readonly string[] AllTools =
    [
        "api_describe", "api_get", "api_request", "db_describe", "db_exec", "db_query", "db_schema", "db_tables", "graphql", "list_apis", "list_profiles", "list_saved_scripts",
        "list_saved_workspaces", "list_shared_files", "list_shared_folders", "run_js", "run_saved_script", "workspace_export", "workspace_import", "workspace_load", "workspace_open", "workspace_query", "workspace_save", "workspace_tables",
    ];

    private static readonly HashSet<string> KnownArguments =
    [
        "profile", "sql", "params", "max_rows", "max_bytes", "timeout_seconds", "schema", "table",
        "replace", "path", "format", "overwrite", "script", "args", "max_entries", "name", "sheet",

        // API tools and the API form of workspace_load (PLAN 7g).
        "api", "detail", "query", "headers", "method", "body", "form", "variables", "operation_name", "graphql", "paginate", "records_path",
    ];

    private readonly AppPaths _paths = AppPaths.ForTemp();
    private readonly string _pipeName = $"local-mcp-e2e-{Guid.NewGuid():N}";
    private readonly ScriptedApprovalService _approvals = new();
    private string _shareDir = string.Empty;
    private IHost? _host;

    private IServiceProvider Services => _host!.Services;

    public async ValueTask InitializeAsync()
    {
        var root = Path.GetDirectoryName(_paths.SettingsDirectory)!;
        Directory.CreateDirectory(_paths.DataDirectory);
        _shareDir = Path.Combine(root, "share");
        Directory.CreateDirectory(_shareDir);

        var dbPath = Path.Combine(_paths.DataDirectory, "shop.db");
        await using (var db = new SqliteConnection($"Data Source={dbPath}"))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE orders (id INTEGER PRIMARY KEY, total DECIMAL(10,2) NOT NULL);
                INSERT INTO orders (id, total) VALUES (1, '10.25'), (2, '20.25'), (3, '0.10');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        _host = AppComposition.BuildHost([], services =>
        {
            services.AddSingleton(_paths);
            services.AddSingleton(new PipeServerOptions { PipeName = _pipeName });
            services.AddSingleton<IApprovalService>(_approvals);
        });
        await _host.StartAsync();

        await Services.GetRequiredService<IProfileStore>().SaveAsync(new Profile
        {
            Name = "shop",
            Kind = DatabaseKind.Sqlite,
            ConnectionString = $"Data Source={dbPath}",
        });
        await Services.GetRequiredService<ISharedFolders>().SaveAsync(new SharedFolder
        {
            Name = "share",
            Path = _shareDir,
            Access = FolderAccess.ReadWrite,
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path.GetDirectoryName(_paths.SettingsDirectory)!, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Every_tool_is_exposed_with_only_its_own_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var tools = await client.ListToolsAsync(cancellationToken: ct);
        Assert.Equal(AllTools, tools.Select(t => t.Name).Order(StringComparer.Ordinal));

        // A service the composition failed to register would show up as a tool argument.
        foreach (var tool in tools)
        {
            if (tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject())
                {
                    Assert.True(KnownArguments.Contains(property.Name), $"{tool.Name} has an unexpected argument '{property.Name}'.");
                }
            }
        }

        Assert.Contains("workspace_load", client.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("run_js", client.ServerInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_query_export_and_import_round_trip_through_a_shared_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var load = await CallAsync(client, "workspace_load", ct, ("profile", "shop"), ("sql", "SELECT id, total FROM orders"), ("table", "orders"));
        Assert.Equal(3, load.GetProperty("row_count").GetInt64());

        // DECIMAL keeps its exact value through the loader (SPEC 9.2).
        var sum = await CallAsync(client, "workspace_query", ct, ("sql", "SELECT sum(total) AS s FROM orders"));
        Assert.Equal("30.60", Assert.Single(sum.GetProperty("rows").EnumerateArray()).GetProperty("s").GetString());

        var folders = await CallAsync(client, "list_shared_folders", ct);
        Assert.DoesNotContain(_shareDir, folders.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var export = await CallAsync(client, "workspace_export", ct, ("sql", "SELECT * FROM orders ORDER BY id"), ("path", "share/orders.parquet"));
        Assert.Equal("share/orders.parquet", export.GetProperty("path").GetString());
        Assert.True(File.Exists(Path.Combine(_shareDir, "orders.parquet")));

        var again = await client.CallToolAsync(
            "workspace_export",
            Args(("sql", "SELECT 1"), ("path", "share/orders.parquet")),
            cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(again));

        var files = await CallAsync(client, "list_shared_files", ct, ("path", "share"));
        Assert.Equal("orders.parquet", Assert.Single(files.GetProperty("entries").EnumerateArray()).GetProperty("name").GetString());

        var import = await CallAsync(client, "workspace_import", ct, ("path", "share/orders.parquet"), ("table", "orders_copy"));
        Assert.Equal(3, import.GetProperty("row_count").GetInt64());

        var outside = await client.CallToolAsync("workspace_import", Args(("path", "share/../../settings/profiles.json"), ("table", "x")), cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(outside));
    }

    [Fact]
    public async Task Agent_sql_in_the_workspace_cannot_read_files()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(_shareDir, "secret.csv"), "a\n1\n", ct);

        var path = Path.Combine(_shareDir, "secret.csv").Replace("'", "''", StringComparison.Ordinal);
        var result = await client.CallToolAsync("workspace_query", Args(("sql", $"SELECT * FROM read_csv('{path}')")), cancellationToken: ct);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task A_script_uses_a_profile_and_the_workspace_in_the_worker_process()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        await CallAsync(client, "workspace_load", ct, ("profile", "shop"), ("sql", "SELECT id, total FROM orders"), ("table", "orders"));

        var run = await CallAsync(
            client,
            "run_js",
            ct,
            ("script", """
                const db = open('shop').query('SELECT count(*) AS n FROM orders WHERE id > ?', [args[0]]);
                const ws = workspace.query('SELECT count(*) AS n FROM orders');
                console.log('loaded', ws[0].n);
                output({ db: db[0].n, ws: ws[0].n });
                """),
            ("args", new object[] { 1 }));

        Assert.Equal(2, run.GetProperty("output").GetProperty("db").GetInt64());
        Assert.Equal(3, run.GetProperty("output").GetProperty("ws").GetInt64());
        Assert.Contains("loaded 3", run.GetProperty("console").GetString(), StringComparison.Ordinal);

        var log = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter(), ct);
        Assert.Contains(log, e => e.Tool == "run_js" && e.Error is null);
        Assert.Contains(log, e => e.Tool == "run_js/query" && e.Profile == "shop");
        Assert.Contains(log, e => e.Tool == "run_js/workspace_query");
    }

    [Fact]
    public async Task A_script_open_with_a_wrong_profile_fails_at_that_line()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var run = await CallAsync(client, "run_js", ct, ("script", "try { open('nope'); output('opened') } catch (e) { output(e.code) }"));

        Assert.Equal("UNKNOWN_PROFILE", run.GetProperty("output").GetString());
    }

    [Fact]
    public async Task A_script_write_waits_for_approval_without_using_up_its_time()
    {
        var ct = TestContext.Current.CancellationToken;
        var profiles = Services.GetRequiredService<IProfileStore>();
        var shop = (await profiles.FindAsync("shop", ct))!;
        await profiles.SaveAsync(shop with { WriteMode = WriteMode.Ask }, ct);
        await using var client = await ConnectAsync(ct);

        _approvals.Decision = ApprovalDecision.Deny;
        var run = await CallAsync(
            client,
            "run_js",
            ct,
            ("script", "try { open('shop').exec('DELETE FROM orders') } catch (e) { output(e.code) }"));

        Assert.Equal("APPROVAL_DENIED", run.GetProperty("output").GetString());
        Assert.Equal("run_js", Assert.Single(_approvals.Requests).Tool);
    }

    [Fact]
    public async Task A_saved_script_is_listed_and_runs_with_args_in_the_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        await Services.GetRequiredService<IScriptLibrary>().SaveAsync(new SavedScript
        {
            Name = "orders-above",
            Description = "Counts orders above an id.",
            Source = "const r = open('shop').query('SELECT count(*) AS n FROM orders WHERE id > ?', [args[0]]); output({ n: r[0].n });",
            Parameters = [new ScriptParameter("min_id", "Lowest id to skip.")],
        }, ct);
        await using var client = await ConnectAsync(ct);

        var list = await CallAsync(client, "list_saved_scripts", ct);
        var saved = Assert.Single(list.GetProperty("scripts").EnumerateArray());
        Assert.Equal("orders-above", saved.GetProperty("name").GetString());

        var run = await CallAsync(client, "run_saved_script", ct, ("name", "orders-above"), ("args", new object[] { 1 }));
        Assert.Equal(2, run.GetProperty("output").GetProperty("n").GetInt64());

        var missing = await client.CallToolAsync("run_saved_script", Args(("name", "orders-above")), cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(missing));

        var log = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter { Tool = "run_saved_script" }, ct);
        Assert.Contains(log, e => e.Error is null && e.ArgumentsJson == """{"name":"orders-above"}""" && e.Statement!.StartsWith("const r = open('shop')", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_a_saved_script_marked_by_the_user_writes_without_asking()
    {
        var ct = TestContext.Current.CancellationToken;
        var profiles = Services.GetRequiredService<IProfileStore>();
        var shop = (await profiles.FindAsync("shop", ct))!;
        await profiles.SaveAsync(shop with { WriteMode = WriteMode.Ask }, ct);
        const string Source = "open('shop').exec('UPDATE orders SET total = 0 WHERE id = ?', [args[0]]); output('done');";
        var library = Services.GetRequiredService<IScriptLibrary>();
        await library.SaveAsync(new SavedScript { Name = "zero-trusted", Source = Source, AllowWritesWithoutAsking = true }, ct);
        await library.SaveAsync(new SavedScript { Name = "zero-asking", Source = Source }, ct);
        await using var client = await ConnectAsync(ct);
        _approvals.Decision = ApprovalDecision.Deny;
        var before = await TotalsAsync(client, ct);

        // Marked: no prompt, the write runs.
        var trusted = await CallAsync(client, "run_saved_script", ct, ("name", "zero-trusted"), ("args", new object[] { 1 }));
        Assert.Equal("done", trusted.GetProperty("output").GetString());
        Assert.Empty(_approvals.Requests);

        // Not marked: the prompt names the script, and the user's Deny stops the write.
        var asking = await client.CallToolAsync("run_saved_script", Args(("name", "zero-asking"), ("args", new object[] { 2 })), cancellationToken: ct);
        Assert.Equal("SCRIPT_ERROR", ErrorCodeOf(asking));
        Assert.Equal("run_saved_script: zero-asking", Assert.Single(_approvals.Requests).Tool);

        // The same source through run_js still asks.
        var adhoc = await client.CallToolAsync("run_js", Args(("script", Source), ("args", new object[] { 3 })), cancellationToken: ct);
        Assert.Equal("SCRIPT_ERROR", ErrorCodeOf(adhoc));
        Assert.Equal(2, _approvals.Requests.Count);
        Assert.Equal("run_js", _approvals.Requests[1].Tool);

        // Only the marked script's write (order 1) happened.
        var after = await TotalsAsync(client, ct);
        Assert.NotEqual(before[0], after[0]);
        Assert.Equal(0m, decimal.Parse(after[0]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(before.Skip(1), after.Skip(1));
    }

    private static async Task<List<string?>> TotalsAsync(McpClient client, CancellationToken ct)
    {
        var result = await CallAsync(client, "db_query", ct, ("profile", "shop"), ("sql", "SELECT total FROM orders ORDER BY id"));
        return result.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("total").GetString()).ToList();
    }

    [Fact]
    public async Task A_saved_workspace_outlives_its_session_and_opens_in_the_next()
    {
        var ct = TestContext.Current.CancellationToken;
        var (first, pipe) = await ConnectWithPipeAsync(ct);
        await CallAsync(first, "workspace_load", ct, ("profile", "shop"), ("sql", "SELECT id, total FROM orders ORDER BY id"), ("table", "orders"), ("max_rows", 2), ("timeout_seconds", 30));
        var saved = await CallAsync(first, "workspace_save", ct, ("name", "Shop-Orders"));
        Assert.Equal("Shop-Orders", saved.GetProperty("name").GetString());
        Assert.Equal(2, Assert.Single(saved.GetProperty("tables").EnumerateArray()).GetProperty("row_count").GetInt64());

        var again = await first.CallToolAsync("workspace_save", Args(("name", "shop-orders")), cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(again));

        // The session ends; its workspace goes, the saved one stays.
        await first.DisposeAsync();
        await pipe.DisposeAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Directory.EnumerateFileSystemEntries(_paths.WorkspacesDirectory).Any() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, ct);
        }

        await using var second = await ConnectAsync(ct);
        var list = await CallAsync(second, "list_saved_workspaces", ct);
        var entry = Assert.Single(list.GetProperty("workspaces").EnumerateArray());
        Assert.Equal("Shop-Orders", entry.GetProperty("name").GetString());
        Assert.Equal(["orders"], entry.GetProperty("tables").EnumerateArray().Select(t => t.GetString()));
        Assert.DoesNotContain(Path.GetFileName(Path.GetDirectoryName(_paths.DataDirectory)!), list.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var opened = await CallAsync(second, "workspace_open", ct, ("name", "shop-orders"));
        Assert.Equal("orders", Assert.Single(opened.GetProperty("tables").EnumerateArray()).GetProperty("name").GetString());
        var sum = await CallAsync(second, "workspace_query", ct, ("sql", "SELECT sum(total) AS s FROM orders"));
        Assert.Equal("30.50", Assert.Single(sum.GetProperty("rows").EnumerateArray()).GetProperty("s").GetString());

        // The user, not the agent, removes it.
        Assert.DoesNotContain((await second.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name), n => n.Contains("delete", StringComparison.Ordinal));
        await Services.GetRequiredService<ISavedWorkspaces>().DeleteAsync("Shop-Orders", ct);
        Assert.Empty((await CallAsync(second, "list_saved_workspaces", ct)).GetProperty("workspaces").EnumerateArray());

        // 4F: the load's limit arguments are in the activity log.
        var log = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter { Tool = "workspace_load" }, ct);
        Assert.Contains(log, e => e.ArgumentsJson == """{"table":"orders","max_rows":2,"timeout_seconds":30}""");
        var saves = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter { Tool = "workspace_save" }, ct);
        Assert.Contains(saves, e => e.Error is null && e.ArgumentsJson == """{"name":"Shop-Orders"}""" && e.RowCount == 2);
    }

    [Fact]
    public async Task A_workspace_saved_to_a_shared_folder_opens_from_there_and_nothing_outside_is_reachable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        await CallAsync(client, "workspace_load", ct, ("profile", "shop"), ("sql", "SELECT id, total FROM orders"), ("table", "orders"));

        var saved = await CallAsync(client, "workspace_save", ct, ("path", "share/handover.duckdb"));
        Assert.Equal("share/handover.duckdb", saved.GetProperty("path").GetString());
        Assert.Equal(["handover.duckdb"], Directory.GetFiles(_shareDir).Select(Path.GetFileName));

        var exists = await client.CallToolAsync("workspace_save", Args(("path", "share/handover.duckdb")), cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(exists));
        await CallAsync(client, "workspace_save", ct, ("path", "share/handover.duckdb"), ("overwrite", true));

        var conflict = await client.CallToolAsync("workspace_open", Args(("path", "share/handover.duckdb")), cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(conflict));
        var opened = await CallAsync(client, "workspace_open", ct, ("path", "share/handover.duckdb"), ("replace", true));
        Assert.Equal(3, Assert.Single(opened.GetProperty("tables").EnumerateArray()).GetProperty("row_count").GetInt64());

        foreach (var outside in new[] { "share/../outside.duckdb", Path.Combine(_paths.DataDirectory, "x.duckdb"), "share/orders.csv" })
        {
            var refused = await client.CallToolAsync("workspace_save", Args(("path", outside)), cancellationToken: ct);
            Assert.Equal("USAGE", ErrorCodeOf(refused));
        }

        await File.WriteAllTextAsync(Path.Combine(_shareDir, "fake.duckdb"), "not a database", ct);
        var fake = await client.CallToolAsync("workspace_open", Args(("path", "share/fake.duckdb")), cancellationToken: ct);
        Assert.Equal("USAGE", ErrorCodeOf(fake));
        Assert.DoesNotContain(Path.GetFileName(Path.GetDirectoryName(_shareDir)!), JsonSerializer.Serialize(fake.StructuredContent), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_workspace_is_deleted_when_the_session_ends()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, pipe) = await ConnectWithPipeAsync(ct);
        await CallAsync(client, "workspace_load", ct, ("profile", "shop"), ("sql", "SELECT id FROM orders"), ("table", "ids"));
        Assert.NotEmpty(Directory.EnumerateFileSystemEntries(_paths.WorkspacesDirectory));

        // The bridge exits: the pipe closes and the session ends.
        await client.DisposeAsync();
        await pipe.DisposeAsync();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Directory.EnumerateFileSystemEntries(_paths.WorkspacesDirectory).Any() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, ct);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_paths.WorkspacesDirectory, "*", SearchOption.AllDirectories));
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var result = await client.CallToolAsync(tool, Args(args), cancellationToken: ct);
        Assert.True(result.IsError != true, $"{tool}: {JsonSerializer.Serialize(result.StructuredContent)}");
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) =>
        args.ToDictionary(a => a.Name, a => a.Value);

    private static string? ErrorCodeOf(CallToolResult result)
    {
        Assert.True(result.IsError);
        return JsonSerializer.SerializeToElement(result.StructuredContent).GetProperty("error").GetProperty("code").GetString();
    }

    private async Task<McpClient> ConnectAsync(CancellationToken ct) => (await ConnectWithPipeAsync(ct)).Client;

    private async Task<(McpClient Client, NamedPipeClientStream Pipe)> ConnectWithPipeAsync(CancellationToken ct)
    {
        var pipe = LocalMcp.Core.Contracts.BridgePipe.CreateClient(_pipeName);
        await pipe.ConnectAsync(ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatHello("e2e")), ct);

        var reply = new List<byte>();
        var one = new byte[1];
        while (await pipe.ReadAsync(one, ct) == 1 && one[0] != (byte)'\n')
        {
            reply.Add(one[0]);
        }

        Assert.Equal(BridgeHandshake.Ok, Encoding.UTF8.GetString([.. reply]));
        return (await McpClient.CreateAsync(new StreamClientTransport(pipe, pipe, NullLoggerFactory.Instance), cancellationToken: ct), pipe);
    }
}
