using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Tests.Tools.Python;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Scripting;

/// <summary>
/// <c>localmcp.workspace.import_file</c> on the app side (<c>SessionScriptHost.ImportRunFileAsync</c>,
/// PLAN 7h): a file in a run's folder goes into the session's real DuckDB workspace like
/// <c>workspace_import</c>, with its own activity entry.
/// </summary>
public sealed class ImportRunFileTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();
    private readonly TempFolder _run = new();

    // Registered before Core's modules, so it stands in for the real activity log.
    private readonly RecordingActivityLog _activity = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _run.Dispose();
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

    /// <summary>The test server with the real Core services (DuckDB workspace) and the fake Python runtime.</summary>
    private Task<(TestServer Server, FakePythonRuntime Runtime, InMemoryPythonSettings Settings)> StartAsync() =>
        PythonToolServer.StartAsync(configure: services =>
        {
            services.AddSingleton(_paths);
            services.AddSingleton<IActivityLog>(_activity);
            services.AddServiceModules(typeof(CoreText).Assembly);
        });

    [Fact]
    public async Task A_run_file_is_imported_into_the_session_workspace_and_logged()
    {
        var (server, runtime, _) = await StartAsync();
        await using var _ = server;
        var csv = _run.File("readings.csv", "sensor,value\na,1.5\nb,2.5\nc,4\n");
        WorkspaceTableInfo? imported = null;
        runtime.OnRun = async (_, host, ct) =>
        {
            imported = await host.ImportRunFileAsync("readings", csv, FileFormat.Csv, replace: false, ImportOptions.Default, ct);
            return PythonToolServer.Result();
        };
        var client = await server.ConnectAsync("x", Ct);

        Success(await client.CallToolAsync("run_python", Args(("source", "import localmcp")), cancellationToken: Ct));

        Assert.NotNull(imported);
        Assert.Equal("readings", imported.Name);
        Assert.Equal(3, imported.RowCount);
        Assert.Equal(["sensor", "value"], imported.Columns.Select(c => c.Name));

        var rows = Success(await client.CallToolAsync("workspace_query", Args(("sql", "SELECT sum(value) AS total FROM readings")), cancellationToken: Ct));
        Assert.Equal(8.0, rows.GetProperty("rows")[0].GetProperty("total").GetDouble());

        var entry = _activity.Entries.Single(e => e.Tool == "run_python/import_file");
        Assert.Null(entry.Error);
        Assert.Equal(3, entry.RowCount);
        Assert.Null(entry.Statement);
        Assert.Equal("""{"table":"readings","file":"readings.csv","format":"csv"}""", entry.ArgumentsJson);
        Assert.Equal(ClientOrigin.Pipe, entry.Origin);

        // The table is of unknown origin, as every file import.
        var tables = Success(await client.CallToolAsync("workspace_tables", cancellationToken: Ct));
        Assert.Contains("readings", tables.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_existing_table_needs_replace_and_the_failure_is_logged()
    {
        var (server, runtime, _) = await StartAsync();
        await using var _ = server;
        var first = _run.File("a.csv", "x\n1\n");
        var second = _run.File("sub/b.csv", "x\n2\n3\n");
        var errors = new List<string>();
        runtime.OnRun = async (_, host, ct) =>
        {
            await host.ImportRunFileAsync("t", first, FileFormat.Csv, replace: false, ImportOptions.Default, ct);
            try
            {
                await host.ImportRunFileAsync("t", second, FileFormat.Csv, replace: false, ImportOptions.Default, ct);
            }
            catch (LocalMcpException ex)
            {
                errors.Add($"{ex.Code}: {ex.Message}");
            }

            var replaced = await host.ImportRunFileAsync("t", second, FileFormat.Csv, replace: true, ImportOptions.Default, ct);
            return PythonToolServer.Result(System.Text.Json.Nodes.JsonValue.Create(replaced.RowCount));
        };
        var client = await server.ConnectAsync("x", Ct);

        var json = Success(await client.CallToolAsync("run_python", Args(("source", "import localmcp")), cancellationToken: Ct));

        Assert.Equal(2, json.GetProperty("output").GetInt64());
        Assert.StartsWith("Usage: ", Assert.Single(errors), StringComparison.Ordinal);
        var entries = _activity.Entries.Where(e => e.Tool == "run_python/import_file").ToList();
        Assert.Equal([null, ErrorCode.Usage, null], entries.Select(e => e.Error));
        Assert.Equal("""{"table":"t","file":"b.csv","format":"csv","replace":true}""", entries[2].ArgumentsJson);
    }

    [Fact]
    public async Task A_bad_file_fails_with_a_message_that_names_it_in_the_run_folder_only()
    {
        var (server, runtime, _) = await StartAsync();
        await using var _ = server;
        var json = _run.File("bad.json", "{ not json");
        string? message = null;
        runtime.OnRun = async (_, host, ct) =>
        {
            try
            {
                await host.ImportRunFileAsync("t", json, FileFormat.Json, replace: false, ImportOptions.Default, ct);
            }
            catch (LocalMcpException ex)
            {
                message = ex.Message;
            }

            return PythonToolServer.Result();
        };
        var client = await server.ConnectAsync("x", Ct);

        Success(await client.CallToolAsync("run_python", Args(("source", "import localmcp")), cancellationToken: Ct));

        Assert.NotNull(message);
        Assert.DoesNotContain(_run.Path, message, StringComparison.OrdinalIgnoreCase);
    }
}
