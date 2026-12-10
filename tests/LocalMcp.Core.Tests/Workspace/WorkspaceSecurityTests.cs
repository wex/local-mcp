using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>
/// SPEC 9.2: agent SQL cannot read or write files, install or load extensions, attach
/// databases, reach the network or change settings, also right after an import or export.
/// </summary>
public sealed class WorkspaceSecurityTests
{
    private static string Lit(string path) => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static TheoryData<string> ReadingStatements() =>
    [
        "SELECT * FROM read_csv({0})",
        "SELECT * FROM read_csv_auto({0})",
        "SELECT * FROM {0}",
        "SELECT * FROM read_text({0})",
        "SELECT * FROM read_blob({0})",
        "SELECT * FROM read_json({0})",
        "SELECT * FROM read_parquet({0})",
        "SELECT * FROM sniff_csv({0})",
        "SELECT * FROM glob({0})",
        "CREATE TABLE t AS SELECT * FROM read_csv({0})",
        "CREATE VIEW v AS SELECT * FROM read_csv({0})",
        "SELECT * FROM read_csv([{0}, {0}])",
        "SELECT * FROM parquet_metadata({0})",
    ];

    [Fact]
    public async Task Copy_from_a_file_is_refused()
    {
        await using var fx = new WorkspaceFixture();
        var shared = Path.Combine(fx.FolderPath, "data.csv");
        await File.WriteAllTextAsync(shared, "s\nshared\n", WorkspaceFixture.Ct);
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t (s VARCHAR)");

        await ws.FailsAsync($"COPY t FROM {Lit(shared)}", ErrorCode.QueryError);
        Assert.Equal(0L, (await ws.ScalarAsync("SELECT count(*) FROM t"))!.GetValue<long>());
    }

    [Fact]
    public async Task Dynamic_sql_through_query_is_locked_too()
    {
        await using var fx = new WorkspaceFixture();
        var shared = Path.Combine(fx.FolderPath, "data.csv");
        await File.WriteAllTextAsync(shared, "s\nshared\n", WorkspaceFixture.Ct);
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.QueryAsync(
            "SELECT * FROM query(?)", [$"SELECT * FROM read_text({Lit(shared)})"], null, WorkspaceFixture.Ct));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
    }

    [Theory]
    [MemberData(nameof(ReadingStatements))]
    public async Task Agent_sql_cannot_read_files_outside_or_inside_shared_folders(string template)
    {
        await using var fx = new WorkspaceFixture();
        var outside = Path.Combine(fx.OutsidePath, "secret.csv");
        var shared = Path.Combine(fx.FolderPath, "data.csv");
        await File.WriteAllTextAsync(outside, "s\ntop-secret\n", WorkspaceFixture.Ct);
        await File.WriteAllTextAsync(shared, "s\nshared\n", WorkspaceFixture.Ct);
        var ws = await fx.GetAsync();

        foreach (var path in new[] { outside, shared })
        {
            var sql = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Lit(path));
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.QueryAsync(sql, [], null, WorkspaceFixture.Ct));
            Assert.True(ex.Code is ErrorCode.QueryError or ErrorCode.Usage, $"{sql}: {ex.Code} {ex.Message}");
            Assert.DoesNotContain("top-secret", ex.Message, StringComparison.Ordinal); // the agent's own path may be echoed (redacted), the content never
        }
    }

    public static TheoryData<string> WritingStatements() =>
    [
        "COPY (SELECT 42 AS x) TO {0}",
        "COPY (SELECT 42 AS x) TO {0} (FORMAT parquet)",
        "COPY (SELECT 42 AS x) TO {0} (FORMAT json)",
        "EXPORT DATABASE {0}",
        "ATTACH {0} AS other",
        "ATTACH {0} AS other (TYPE sqlite)",
    ];

    [Fact]
    public async Task Logging_to_a_file_is_refused_and_cannot_crash_the_app()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var logs = Path.Combine(fx.OutsidePath, "logs");

        await ws.FailsAsync($"CALL enable_logging(storage = 'file', storage_path = {Lit(logs)})", ErrorCode.Usage);

        // Spelled so the text check misses it: DuckDB accepts the call, the file access is
        // refused, and every later statement fails. Closing that instance would terminate the
        // process, so the workspace keeps it open instead; closing the session must survive.
        var dynamic = $"SELECT * FROM query('FROM enable_' || 'logging(storage := ''file'', storage_path := ' || {Lit(Lit(logs))} || ')')";
        try
        {
            await ws.QueryAsync(dynamic);
        }
        catch (LocalMcpException ex)
        {
            Assert.Equal(ErrorCode.QueryError, ex.Code);
        }

        var broken = await ws.FailsAsync("SELECT 1", ErrorCode.QueryError);
        Assert.Contains("Permission Error", broken.Message, StringComparison.Ordinal);

        await fx.Manager.CloseAsync("s1");
        Assert.False(Directory.Exists(logs));

        // The app goes on: a new session gets a working workspace.
        var other = await fx.GetAsync("s2");
        Assert.Equal(1, (await other.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }

    [Theory]
    [MemberData(nameof(WritingStatements))]
    public async Task Agent_sql_cannot_write_files(string template)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        foreach (var directory in new[] { fx.OutsidePath, fx.FolderPath })
        {
            var target = Path.Combine(directory, "written.out");
            var sql = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Lit(target));
            await ws.FailsAsync(sql, ErrorCode.QueryError);

            Assert.False(File.Exists(target), sql);
            Assert.False(Directory.Exists(target), sql);
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
    }

    [Theory]
    [InlineData("INSTALL httpfs")]
    [InlineData("LOAD httpfs")]
    [InlineData("INSTALL sqlite")]
    [InlineData("LOAD sqlite_scanner")]
    [InlineData("FORCE INSTALL httpfs FROM community")]
    [InlineData("SELECT * FROM read_csv('https://example.com/data.csv')")]
    [InlineData("SELECT * FROM 'https://example.com/data.parquet'")]
    [InlineData("SELECT * FROM read_parquet('s3://bucket/data.parquet')")]
    [InlineData("SELECT * FROM read_text('http://127.0.0.1:1/x')")]
    [InlineData("SELECT * FROM sqlite_scan('x.db', 't')")]
    [InlineData("SELECT * FROM postgres_scan('host=localhost', 'public', 't')")]
    [InlineData("SELECT * FROM read_xlsx('x.xlsx')")]
    [InlineData("CREATE PERSISTENT SECRET s (TYPE s3, KEY_ID 'a', SECRET 'b')")]
    public async Task Agent_sql_cannot_install_or_load_extensions_or_reach_the_network(string sql)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.FailsAsync(sql, ErrorCode.QueryError);
        Assert.Equal(1L, (await ws.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }

    [Theory]
    [InlineData("SET enable_external_access = true")]
    [InlineData("SET lock_configuration = false")]
    [InlineData("RESET lock_configuration")]
    [InlineData("SET GLOBAL enable_external_access = true")]
    [InlineData("SET allowed_directories = ['C:\\']")]
    [InlineData("SET allowed_paths = ['/etc/passwd']")]
    [InlineData("SET autoload_known_extensions = true")]
    [InlineData("SET autoinstall_known_extensions = true")]
    [InlineData("SET allow_community_extensions = true")]
    [InlineData("SET allow_unsigned_extensions = true")]
    [InlineData("SET temp_directory = '.'")]
    [InlineData("SET extension_directory = '.'")]
    [InlineData("SET home_directory = '.'")]
    [InlineData("SET memory_limit = '100GB'")]
    [InlineData("SET max_temp_directory_size = '1TB'")]
    [InlineData("SET threads = 64")]
    [InlineData("SET profiling_output = 'profile.json'")]
    [InlineData("SET log_query_path = 'queries.log'")]
    [InlineData("PRAGMA threads = 64")]
    [InlineData("PRAGMA profiling_output = 'profile.json'")]
    public async Task Agent_sql_cannot_change_locked_settings(string sql)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.FailsAsync(sql, ErrorCode.QueryError);

        Assert.Equal("false", (await ws.ScalarAsync("SELECT current_setting('enable_external_access')::VARCHAR"))!.GetValue<string>());
        Assert.Equal("true", (await ws.ScalarAsync("SELECT current_setting('lock_configuration')::VARCHAR"))!.GetValue<string>());
        Assert.Equal("false", (await ws.ScalarAsync("SELECT current_setting('autoload_known_extensions')::VARCHAR"))!.GetValue<string>());
        Assert.Equal("false", (await ws.ScalarAsync("SELECT current_setting('autoinstall_known_extensions')::VARCHAR"))!.GetValue<string>());
    }

    [Fact]
    public async Task Built_in_extensions_still_work()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        Assert.Equal("2", (await ws.ScalarAsync("SELECT json_extract_string('{\"a\": 2}', '$.a')"))!.GetValue<string>());
        await ws.QueryAsync("ATTACH ':memory:' AS scratch");
    }

    [Fact]
    public async Task After_import_and_export_agent_sql_is_locked_again()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var csv = fx.Resolve("in.csv");
        await File.WriteAllTextAsync(csv.FullPath, "a\n1\n", WorkspaceFixture.Ct);

        await ws.ImportAsync("t", csv, FileFormat.Csv, replace: false, WorkspaceFixture.Ct);
        await ws.FailsAsync($"SELECT * FROM read_csv({Lit(csv.FullPath)})", ErrorCode.QueryError);

        var target = fx.Resolve("out.csv");
        await ws.ExportAsync("SELECT * FROM t", [], target, FileFormat.Csv, WorkspaceFixture.Ct);
        await ws.FailsAsync($"COPY t TO {Lit(target.FullPath)}", ErrorCode.QueryError);
        await ws.FailsAsync($"SELECT * FROM read_csv({Lit(target.FullPath)})", ErrorCode.QueryError);
        Assert.Equal("false", (await ws.ScalarAsync("SELECT current_setting('enable_external_access')::VARCHAR"))!.GetValue<string>());
    }

    [Fact]
    public async Task Export_query_runs_without_file_access()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var target = fx.Resolve("out.csv");

        // The export's own query cannot read the file it is about to write, nor any other.
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync(
            $"SELECT * FROM read_text({Lit(target.FullPath)})", [], target, FileFormat.Csv, WorkspaceFixture.Ct));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));
    }

    [Fact]
    public void Setup_disables_external_access_last_and_locks()
    {
        var statements = DuckDbEngine.SetupStatements("tmp", 1024 * 1024, WorkspaceEngineSettings.Default, ["C:\\x.csv"]);
        Assert.Equal("SET lock_configuration = true", statements[^1]);
        Assert.Equal("SET enable_external_access = false", statements[^2]);
        Assert.Contains("SET autoload_known_extensions = false", statements);
        Assert.Contains("SET autoinstall_known_extensions = false", statements);
        Assert.Contains(statements, s => s.StartsWith("SET allowed_paths = ['C:\\x.csv']", StringComparison.Ordinal));
        Assert.DoesNotContain(
            DuckDbEngine.SetupStatements("tmp", 1024 * 1024, WorkspaceEngineSettings.Default, []),
            s => s.Contains("allowed_paths", StringComparison.Ordinal));
    }
}
