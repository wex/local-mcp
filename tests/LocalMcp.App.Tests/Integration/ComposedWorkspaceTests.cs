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
        "db_describe", "db_exec", "db_query", "db_schema", "db_tables", "list_profiles", "list_shared_files", "list_shared_folders", "run_js",
        "workspace_export", "workspace_import", "workspace_load", "workspace_query", "workspace_tables",
    ];

    private static readonly HashSet<string> KnownArguments =
    [
        "profile", "sql", "params", "max_rows", "max_bytes", "timeout_seconds", "schema", "table",
        "replace", "path", "format", "overwrite", "script", "args", "max_entries",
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
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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
