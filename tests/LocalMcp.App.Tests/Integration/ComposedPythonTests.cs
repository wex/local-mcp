using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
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
/// The composed app with the real Python runtime (uv and CPython downloaded into a temporary
/// <see cref="AppPaths"/>), the real <c>localmcp</c> bridge, the real server and DuckDB (WP 10D).
/// Opt-in like WP 10A's real-Python tests: set <c>LOCALMCP_PYTHON_TESTS=1</c>. Timings go to the
/// test output and, when <c>LOCALMCP_PYTHON_TESTS_LOG</c> names a file, to that file.
/// </summary>
public sealed class ComposedPythonFixture : IAsyncLifetime
{
    public const string OptIn = "LOCALMCP_PYTHON_TESTS";

    private IHost? _host;

    public static bool Enabled => OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(OptIn) == "1";

    public AppPaths Paths { get; } = AppPaths.ForTemp();

    public string PipeName { get; } = $"local-mcp-e2e-py-{Guid.NewGuid():N}";

    public ScriptedApprovalService Approvals { get; } = new();

    public IServiceProvider Services => _host!.Services;

    public TimeSpan InstallTime { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        Directory.CreateDirectory(Paths.DataDirectory);
        var dbPath = Path.Combine(Paths.DataDirectory, "shop.db");
        await using (var db = new SqliteConnection($"Data Source={dbPath}"))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE orders (id INTEGER PRIMARY KEY, customer TEXT NOT NULL, total REAL NOT NULL);
                INSERT INTO orders (id, customer, total) VALUES (1, 'Aalto', 10.5), (2, 'Björk', 20.25), (3, 'Cedar', 0.75), (4, 'Dune', 99);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        _host = AppComposition.BuildHost([], services =>
        {
            services.AddSingleton(Paths);
            services.AddSingleton(new PipeServerOptions { PipeName = PipeName });
            services.AddSingleton<IApprovalService>(Approvals);
        });
        await _host.StartAsync();

        await Services.GetRequiredService<IProfileStore>().SaveAsync(new Profile { Name = "shop", Kind = DatabaseKind.Sqlite, ConnectionString = $"Data Source={dbPath}" });
        var settings = Services.GetRequiredService<IPythonSettings>();
        await settings.SaveAsync(settings.Current with { Enabled = true, Timeout = TimeSpan.FromMinutes(5) });

        var watch = Stopwatch.StartNew();
        var runtime = Services.GetRequiredService<IPythonRuntime>();
        await runtime.InstallAsync(CancellationToken.None);
        InstallTime = watch.Elapsed;
        Log($"composed app: install (download uv, check, uv python install): {InstallTime.TotalSeconds:0.0} s, Python {runtime.Status.PythonVersion}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        SqliteConnection.ClearAllPools();
        var root = Path.GetDirectoryName(Paths.SettingsDirectory)!;
        for (var attempt = 0; attempt < 5 && Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500);
            }
        }
    }

    public static void Log(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("LOCALMCP_PYTHON_TESTS_LOG") is { Length: > 0 } file)
        {
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }

    public async Task<(McpClient Client, NamedPipeClientStream Pipe)> ConnectAsync(CancellationToken ct)
    {
        var pipe = BridgePipe.CreateClient(PipeName);
        await pipe.ConnectAsync(ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatHello("e2e-python")), ct);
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

public sealed class ComposedPythonTests(ComposedPythonFixture fixture) : IClassFixture<ComposedPythonFixture>
{
    private static void SkipUnlessEnabled() =>
        Assert.SkipUnless(ComposedPythonFixture.Enabled, $"Set {ComposedPythonFixture.OptIn}=1 to download uv and CPython and run real Python through the composed app.");

    [Fact]
    public async Task Run_python_queries_a_profile_writes_a_csv_and_imports_it_into_the_workspace()
    {
        SkipUnlessEnabled();
        var ct = TestContext.Current.CancellationToken;
        var (client, pipe) = await fixture.ConnectAsync(ct);
        await using var _ = pipe;
        await using var __ = client;

        var tools = await client.ListToolsAsync(cancellationToken: ct);
        Assert.Contains(tools, t => t.Name == "run_python");

        const string source = """
            import csv
            import localmcp

            minimum = localmcp.args[0]
            db = localmcp.open("shop")
            rows = db.query("SELECT id, customer, total FROM orders WHERE total > ? ORDER BY id", [minimum])
            with open("orders.csv", "w", newline="", encoding="utf-8") as f:
                writer = csv.writer(f)
                writer.writerow(["id", "customer", "total"])
                for row in rows:
                    writer.writerow([row["id"], row["customer"], row["total"]])
            info = localmcp.workspace.import_file("big_orders", "orders.csv")
            print("imported", info["row_count"], "rows")
            localmcp.output({"queried": len(rows), "columns": [c["name"] for c in rows.columns], "imported": info["row_count"]})
            """;

        var watch = Stopwatch.StartNew();
        var result = await CallAsync(client, "run_python", ct, ("source", source), ("args", JsonDocument.Parse("[5]").RootElement));
        ComposedPythonFixture.Log($"composed app: run_python with a query and import_file: {watch.Elapsed.TotalSeconds:0.00} s (elapsed_ms {result.GetProperty("elapsed_ms").GetInt64()})");

        Assert.Equal("""{"queried":3,"columns":["id","customer","total"],"imported":3}""", result.GetProperty("output").GetRawText());
        Assert.Contains("imported 3 rows", result.GetProperty("console").GetString(), StringComparison.Ordinal);
        Assert.False(result.GetProperty("packages_installed").GetBoolean());
        Assert.StartsWith("3.14", result.GetProperty("python").GetString(), StringComparison.Ordinal);

        var request = fixture.Approvals.Requests.Last(r => r.Kind == ApprovalKind.Python);
        Assert.Equal(source, request.Statement);
        Assert.True(request.OffersSessionApproval);

        var total = await CallAsync(client, "workspace_query", ct, ("sql", "SELECT count(*) AS n, sum(total) AS s, string_agg(customer, ',' ORDER BY id) AS who FROM big_orders"));
        var row = total.GetProperty("rows")[0];
        Assert.Equal(3, row.GetProperty("n").GetInt64());
        Assert.Equal(129.75, double.Parse(row.GetProperty("s").ToString(), System.Globalization.CultureInfo.InvariantCulture), 3);
        Assert.Equal("Aalto,Björk,Dune", row.GetProperty("who").GetString());

        var log = Services.GetRequiredService<IActivityLog>();
        var entries = await log.QueryAsync(new ActivityFilter { Client = "e2e-python" }, ct);
        var run = entries.Single(e => e.Tool == "run_python" && e.Statement == source);
        Assert.Null(run.Error);
        using var arguments = JsonDocument.Parse(run.ArgumentsJson!);
        Assert.Equal(0, arguments.RootElement.GetProperty("exit_code").GetInt32());
        Assert.Equal("once", arguments.RootElement.GetProperty("approval").GetString());
        Assert.Contains(entries, e => e.Tool == "run_python/query" && e.Profile == "shop" && e.RowCount == 3);
        Assert.Contains(entries, e => e.Tool == "run_python/import_file" && e.RowCount == 3);
    }

    [Fact]
    public async Task A_script_reads_a_simulated_Modbus_device_with_the_standard_library_into_the_workspace()
    {
        SkipUnlessEnabled();
        var ct = TestContext.Current.CancellationToken;
        using var device = new ModbusTcpSimulator();
        var (client, pipe) = await fixture.ConnectAsync(ct);
        await using var _ = pipe;
        await using var __ = client;

        // Modbus TCP, function 3 (read holding registers), with socket and struct only: five
        // polls of four registers (temperature in tenths of a degree), written as NDJSON.
        const string source = """
            import json, socket, struct
            import localmcp

            port, polls = localmcp.args
            readings = []
            with socket.create_connection(("127.0.0.1", port), timeout=10) as s:
                for poll in range(polls):
                    s.sendall(struct.pack(">HHHBBHH", poll + 1, 0, 6, 1, 3, 0, 4))
                    header = b""
                    while len(header) < 9:
                        header += s.recv(9 - len(header))
                    tid, proto, length, unit, function, count = struct.unpack(">HHHBBB", header)
                    assert tid == poll + 1 and function == 3, (tid, function)
                    data = b""
                    while len(data) < count:
                        data += s.recv(count - len(data))
                    for register, value in enumerate(struct.unpack(">" + "H" * (count // 2), data)):
                        readings.append({"poll": poll, "sensor": register, "celsius": value / 10})
            with open("readings.ndjson", "w", encoding="utf-8") as f:
                for r in readings:
                    f.write(json.dumps(r) + "\n")
            info = localmcp.workspace.import_file("readings", "readings.ndjson", replace=True)
            localmcp.output({"readings": len(readings), "table": info["name"]})
            """;

        var watch = Stopwatch.StartNew();
        var result = await CallAsync(client, "run_python", ct, ("source", source), ("args", JsonDocument.Parse($"[{device.Port}, 5]").RootElement));
        ComposedPythonFixture.Log($"composed app: run_python reading a simulated Modbus device: {watch.Elapsed.TotalSeconds:0.00} s (elapsed_ms {result.GetProperty("elapsed_ms").GetInt64()})");

        Assert.Equal("""{"readings":20,"table":"readings"}""", result.GetProperty("output").GetRawText());
        Assert.Equal(5, device.Requests);

        var stats = await CallAsync(client, "workspace_query", ct, ("sql", "SELECT count(*) AS n, min(celsius) AS lo, max(celsius) AS hi FROM readings"));
        var row = stats.GetProperty("rows")[0];
        Assert.Equal(20, row.GetProperty("n").GetInt64());
        Assert.Equal(20.0, row.GetProperty("lo").GetDouble(), 3);
        Assert.Equal(23.4, row.GetProperty("hi").GetDouble(), 3);
    }

    [Fact]
    public async Task Allow_for_the_session_lets_the_same_script_run_again_without_a_prompt()
    {
        SkipUnlessEnabled();
        var ct = TestContext.Current.CancellationToken;
        var (client, pipe) = await fixture.ConnectAsync(ct);
        await using var _ = pipe;
        await using var __ = client;
        var source = $"import localmcp\nlocalmcp.output(sum(localmcp.args))  # {Guid.NewGuid():N}\n";
        var before = fixture.Approvals.Requests.Count;
        fixture.Approvals.Decision = ApprovalDecision.AllowForSession;
        try
        {
            Assert.Equal(3, (await CallAsync(client, "run_python", ct, ("source", source), ("args", JsonDocument.Parse("[1, 2]").RootElement))).GetProperty("output").GetInt32());
            fixture.Approvals.Decision = ApprovalDecision.Deny;
            Assert.Equal(7, (await CallAsync(client, "run_python", ct, ("source", source), ("args", JsonDocument.Parse("[3, 4]").RootElement))).GetProperty("output").GetInt32());
        }
        finally
        {
            fixture.Approvals.Decision = ApprovalDecision.Allow;
        }

        Assert.Equal(before + 1, fixture.Approvals.Requests.Count);
    }

    private IServiceProvider Services => fixture.Services;

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var result = await client.CallToolAsync(tool, args.ToDictionary(a => a.Name, a => a.Value), cancellationToken: ct);
        Assert.True(result.IsError != true, $"{tool}: {JsonSerializer.Serialize(result.StructuredContent)}");
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    /// <summary>
    /// A Modbus TCP server on loopback that answers "read holding registers" (function 3) with
    /// 200 + poll + 10 * register, in tenths of a degree, and counts the requests.
    /// </summary>
    private sealed class ModbusTcpSimulator : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;
        private int _requests;

        public ModbusTcpSimulator()
        {
            _listener.Start();
            _serving = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Requests => Volatile.Read(ref _requests);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                _serving.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }

            _stop.Dispose();
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                using (connection)
                {
                    var stream = connection.GetStream();
                    var request = new byte[12];
                    var poll = 0;
                    try
                    {
                        while (await ReadExactlyAsync(stream, request))
                        {
                            var transaction = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(0, 2));
                            var unit = request[6];
                            var function = request[7];
                            var start = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8, 2));
                            var count = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(10, 2));
                            Assert.Equal(3, function);
                            var response = new byte[9 + (2 * count)];
                            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), transaction);
                            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4, 2), (ushort)(3 + (2 * count)));
                            response[6] = unit;
                            response[7] = function;
                            response[8] = (byte)(2 * count);
                            for (var i = 0; i < count; i++)
                            {
                                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(9 + (2 * i), 2), (ushort)(200 + poll + (10 * (start + i))));
                            }

                            await stream.WriteAsync(response, _stop.Token);
                            Interlocked.Increment(ref _requests);
                            poll++;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException)
                    {
                    }
                }
            }
        }

        private async Task<bool> ReadExactlyAsync(NetworkStream stream, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token);
                if (n == 0)
                {
                    return false;
                }

                read += n;
            }

            return true;
        }
    }
}
