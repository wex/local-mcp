using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using LocalMcp.App.Composition;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Transport;
using LocalMcp.Server.Transport.Http;
using LocalMcp.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.App.Tests.Integration;

/// <summary>
/// WP 4A end to end in the app's real composition: HTTP off at start, turned on through the
/// settings store, a client token from the DPAPI store, and an MCP client over Streamable HTTP
/// that queries SQLite, gets a write approved and shows up in the activity log under the
/// token's label. Paths point at a temp folder; only the approval prompt is scripted.
/// </summary>
public sealed class ComposedHttpTests : IAsyncLifetime
{
    private readonly AppPaths _paths = AppPaths.ForTemp();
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
            services.AddSingleton(new PipeServerOptions { PipeName = $"local-mcp-e2e-{Guid.NewGuid():N}" });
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
    public async Task An_HTTP_client_with_a_token_queries_gets_an_approval_and_is_logged_under_its_label()
    {
        var ct = TestContext.Current.CancellationToken;
        var status = Services.GetRequiredService<HttpTransportStatus>();
        var settings = Services.GetRequiredService<IHttpTransportSettings>();

        // Off by default: nothing listens until the user turns it on.
        Assert.False(settings.Current.Enabled);
        Assert.Equal(HttpTransportState.Off, status.State);

        var port = FreePort();
        await settings.SaveAsync(new HttpTransportOptions { Enabled = true, Port = port }, ct);
        await WaitUntilAsync(() => status.State == HttpTransportState.Listening, ct);
        Assert.True(File.Exists(Path.Combine(_paths.SettingsDirectory, "http-transport.json")));

        var created = await Services.GetRequiredService<IClientTokenStore>().CreateAsync("vscode", ct);
        var endpoint = new Uri($"http://127.0.0.1:{port}/mcp");

        // Refused without the token.
        using (var raw = new HttpClient())
        using (var refused = await raw.PostAsync(endpoint, new StringContent("{}"), ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = endpoint,
                    TransportMode = HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {created.Value}" },
                },
                NullLoggerFactory.Instance),
            new McpClientOptions { ClientInfo = new Implementation { Name = "Visual Studio Code", Version = "1.200" } },
            cancellationToken: ct);

        var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).ToList();
        Assert.Contains("workspace_load", tools);
        Assert.Contains("db_exec", tools);

        Assert.Equal("new", await QueryStatusAsync(client, 1, ct));

        _approvals.Decision = ApprovalDecision.Allow;
        var exec = Structured(await client.CallToolAsync(
            "db_exec",
            Args(("profile", "shop"), ("sql", "UPDATE orders SET status = ? WHERE id = ?"), ("params", new object[] { "shipped", 1 })),
            cancellationToken: ct));
        Assert.Equal(1, exec.GetProperty("rows_affected").GetInt64());
        Assert.Equal("vscode", Assert.Single(_approvals.Requests).Client);
        Assert.Equal("shipped", await QueryStatusAsync(client, 1, ct));

        // The session's workspace lives as long as the HTTP session.
        Structured(await client.CallToolAsync(
            "workspace_load",
            Args(("profile", "shop"), ("sql", "SELECT id, status FROM orders"), ("table", "orders")),
            cancellationToken: ct));
        var count = Structured(await client.CallToolAsync("workspace_query", Args(("sql", "SELECT count(*) AS n FROM orders")), cancellationToken: ct));
        Assert.Equal(2, count.GetProperty("rows")[0].GetProperty("n").GetInt64());

        var log = await Services.GetRequiredService<IActivityLog>().QueryAsync(new ActivityFilter { Client = "vscode" }, ct);
        Assert.Contains(log, e => e.Tool == "db_exec" && e.Error is null && e.RowCount == 1);
        Assert.Contains(log, e => e.Tool == "db_query" && e.Profile == "shop");
        Assert.Single(log.Select(e => e.SessionId).Distinct());

        var session = Assert.Single(Services.GetRequiredService<SessionRegistry>().Current);
        Assert.True(session.IsAuthenticated);
        Assert.Equal("Visual Studio Code", session.ClientName);
        Assert.NotNull((await Services.GetRequiredService<IClientTokenStore>().ListAsync(ct)).Single().LastUsedAt);

        // Turning HTTP off ends the session.
        await settings.SaveAsync(settings.Current with { Enabled = false }, ct);
        await WaitUntilAsync(() => status.State == HttpTransportState.Off && Services.GetRequiredService<SessionRegistry>().Current.Count == 0, ct);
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

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not reached within 15 seconds.");
            await Task.Delay(20, ct);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
