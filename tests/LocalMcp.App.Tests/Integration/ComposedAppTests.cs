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
/// Integration 1 end-to-end tests: the app's real composition (every IServiceModule and
/// feature, real profile store, query pipeline, SQLite driver, lexer and activity log) behind
/// the named pipe, driven by an MCP client directly and through the bridge process. Only the
/// approval prompt is scripted and every path points at a temp folder.
/// </summary>
public sealed class ComposedAppTests : IAsyncLifetime
{
    private const string Client = "e2e";

    private static readonly string[] DatabaseTools = ["db_describe", "db_exec", "db_query", "db_schema", "db_tables", "list_profiles"];

    private static readonly HashSet<string> KnownArguments =
        ["profile", "sql", "params", "max_rows", "max_bytes", "timeout_seconds", "schema", "table"];

    private readonly AppPaths _paths = AppPaths.ForTemp();
    private readonly string _pipeName = $"local-mcp-e2e-{Guid.NewGuid():N}";
    private readonly ScriptedApprovalService _approvals = new();
    private string _dbPath = string.Empty;
    private IHost? _host;

    private IServiceProvider Services => _host!.Services;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        _dbPath = Path.Combine(_paths.DataDirectory, "shop.db");
        await using (var db = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
                INSERT INTO orders (id, status) VALUES (1, 'new'), (2, 'new');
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
            Description = "Test shop orders.",
            Kind = DatabaseKind.Sqlite,
            ConnectionString = $"Data Source={_dbPath}",
            WriteMode = WriteMode.Ask,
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
    }

    [Fact]
    public async Task Exposes_the_database_tools_with_only_their_own_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        // Wave 2 adds more tools; Integration 2 extends this test to them.
        var tools = (await client.ListToolsAsync(cancellationToken: ct)).Where(t => DatabaseTools.Contains(t.Name)).ToList();
        Assert.Equal(DatabaseTools, tools.Select(t => t.Name).Order(StringComparer.Ordinal));

        // A service the composition failed to register would show up as a tool argument.
        foreach (var tool in tools)
        {
            var schema = tool.ProtocolTool.InputSchema;
            if (schema.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject())
                {
                    Assert.True(KnownArguments.Contains(property.Name), $"{tool.Name} has an unexpected argument '{property.Name}'.");
                }
            }
        }
    }

    [Fact]
    public async Task Queries_and_an_approved_write_reach_the_database_and_the_activity_log()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var profiles = Structured(await client.CallToolAsync("list_profiles", cancellationToken: ct));
        var profile = Assert.Single(profiles.GetProperty("profiles").EnumerateArray());
        Assert.Equal("shop", profile.GetProperty("name").GetString());
        Assert.DoesNotContain(_dbPath, profiles.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var before = await QueryStatusAsync(client, 1, ct);
        Assert.Equal("new", before);

        _approvals.Decision = ApprovalDecision.Allow;
        var exec = Structured(await client.CallToolAsync(
            "db_exec",
            Args(("profile", "shop"), ("sql", "UPDATE orders SET status = ? WHERE id = ?"), ("params", new object[] { "shipped", 1 })),
            cancellationToken: ct));
        Assert.Equal(1, exec.GetProperty("rows_affected").GetInt64());

        var request = Assert.Single(_approvals.Requests);
        Assert.Equal(Client, request.Client);
        Assert.Equal("UPDATE orders SET status = ? WHERE id = ?", request.Statement);

        Assert.Equal("shipped", await QueryStatusAsync(client, 1, ct));

        var log = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter { Client = Client }, ct);
        Assert.Contains(log, e => e.Tool == "db_exec" && e.Error is null && e.RowCount == 1);
        Assert.Contains(log, e => e.Tool == "db_query" && e.Profile == "shop");
    }

    [Fact]
    public async Task A_denied_write_is_not_run()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        _approvals.Decision = ApprovalDecision.Deny;
        var result = await client.CallToolAsync(
            "db_exec",
            Args(("profile", "shop"), ("sql", "DELETE FROM orders")),
            cancellationToken: ct);

        Assert.Equal("APPROVAL_DENIED", ErrorCodeOf(result));
        Assert.Equal("new", await QueryStatusAsync(client, 2, ct));
    }

    [Theory]
    [InlineData("DELETE FROM orders", "READ_ONLY_VIOLATION")]
    [InlineData("SELECT 1; SELECT 2", "USAGE")]
    public async Task Db_query_is_read_only_and_single_statement(string sql, string code)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var result = await client.CallToolAsync("db_query", Args(("profile", "shop"), ("sql", sql)), cancellationToken: ct);

        Assert.Equal(code, ErrorCodeOf(result));
        Assert.Equal("new", await QueryStatusAsync(client, 1, ct));
    }

    [Fact]
    public async Task Multi_statement_write_is_rejected_without_asking_the_user()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var result = await client.CallToolAsync(
            "db_exec",
            Args(("profile", "shop"), ("sql", "UPDATE orders SET status = 'x'; DROP TABLE orders")),
            cancellationToken: ct);

        Assert.Equal("USAGE", ErrorCodeOf(result));
        Assert.Empty(_approvals.Requests);
    }

    [Fact]
    public async Task Works_end_to_end_through_the_bridge_process()
    {
        var ct = TestContext.Current.CancellationToken;
        var bridge = BridgeExecutable();
        Assert.True(File.Exists(bridge), $"Build the solution first: {bridge} is missing.");

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bridge",
            Command = bridge,
            Arguments = ["--client", "via-bridge"],
            EnvironmentVariables = new Dictionary<string, string?> { ["LOCALMCP_PIPE"] = _pipeName },
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);

        var status = await QueryStatusAsync(client, 1, ct);
        Assert.Equal("new", status);

        var log = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter { Client = "via-bridge" }, ct);
        Assert.NotEmpty(log);
    }

    private static async Task<string?> QueryStatusAsync(McpClient client, int id, CancellationToken ct)
    {
        var result = Structured(await client.CallToolAsync(
            "db_query",
            Args(("profile", "shop"), ("sql", "SELECT status FROM orders WHERE id = ?"), ("params", new object[] { id })),
            cancellationToken: ct));
        return Assert.Single(result.GetProperty("rows").EnumerateArray()).GetProperty("status").GetString();
    }

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) =>
        args.ToDictionary(a => a.Name, a => a.Value);

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.True(result.IsError != true, JsonSerializer.Serialize(result.StructuredContent));
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static string? ErrorCodeOf(CallToolResult result)
    {
        Assert.True(result.IsError);
        return JsonSerializer.SerializeToElement(result.StructuredContent).GetProperty("error").GetProperty("code").GetString();
    }

    private async Task<McpClient> ConnectAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatHello(Client)), ct);

        var reply = new List<byte>();
        var one = new byte[1];
        while (await pipe.ReadAsync(one, ct) == 1 && one[0] != (byte)'\n')
        {
            reply.Add(one[0]);
        }

        Assert.Equal(BridgeHandshake.Ok, Encoding.UTF8.GetString([.. reply]));
        var transport = new StreamClientTransport(serverInput: pipe, serverOutput: pipe, NullLoggerFactory.Instance);
        return await McpClient.CreateAsync(transport, cancellationToken: ct);
    }

    /// <summary>local-mcp-bridge.exe built in the same configuration as these tests.</summary>
    private static string BridgeExecutable()
    {
        // tests/LocalMcp.App.Tests/bin/<Configuration>/net10.0-windows/
        var testOut = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = testOut.Parent!.Name;
        var repo = testOut.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(repo, "src", "LocalMcp.Bridge", "bin", configuration, "net10.0", WellKnownNames.BridgeExecutable);
    }
}
