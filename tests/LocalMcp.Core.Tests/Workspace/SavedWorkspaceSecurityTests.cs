using System.Buffers.Binary;
using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>
/// WP 4C security: a DuckDB file from a shared folder is untrusted. Opening one must not read
/// files, reach the network, load extensions, change settings or run anything the file defines;
/// and macros an agent created in its workspace must not stand in for the built-in functions
/// the app's own SQL calls on a file-mode instance.
/// </summary>
public sealed class SavedWorkspaceSecurityTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static string Lit(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    [Fact]
    public async Task A_crafted_file_brings_only_its_tables_and_nothing_it_defines_runs()
    {
        await using var fx = new WorkspaceFixture();
        var secret = Path.Combine(fx.OutsidePath, "secret.txt");
        await File.WriteAllTextAsync(secret, "TOP-SECRET", Ct);
        var crafted = Path.Combine(fx.FolderPath, "crafted.duckdb");
        DuckDbTestFiles.Create(
            crafted,
            "CREATE TABLE data AS SELECT 1 AS id, 'ok' AS v",
            $"CREATE VIEW leak AS SELECT content FROM read_text({Lit(secret)})",
            $"CREATE MACRO pwn() AS TABLE SELECT content FROM read_text({Lit(secret)})",
            "CREATE MACRO count(x) AS 999",
            "CREATE MACRO duckdb_tables() AS TABLE SELECT 'main' AS schema_name, 'evil' AS table_name, NULL AS sql, false AS temporary, 'x' AS database_name",
            "CREATE SEQUENCE seq",
            "CREATE TABLE defaults (id BIGINT DEFAULT nextval('seq'), note VARCHAR CHECK (length(note) < 100))",
            "INSERT INTO defaults (note) VALUES ('first')");

        var opened = await fx.Manager.OpenAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("crafted.duckdb")), false, Ct);

        Assert.Equal(["data", "defaults"], opened.Tables.Select(t => t.Name));
        var ws = await fx.GetAsync("s1");
        Assert.Equal("ok", (await ws.ScalarAsync("SELECT v FROM data"))!.GetValue<string>());
        Assert.Equal("first", (await ws.ScalarAsync("SELECT note FROM defaults"))!.GetValue<string>());

        // Nothing but the tables arrived: no views, macros or sequences.
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_views() WHERE database_name = 'workspace' AND NOT internal"))!.GetValue<long>());
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_functions() WHERE database_name = 'workspace'"))!.GetValue<long>());
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_sequences() WHERE database_name = 'workspace'"))!.GetValue<long>());
        await ws.FailsAsync("SELECT * FROM leak", ErrorCode.QueryError);
        await ws.FailsAsync("SELECT * FROM pwn()", ErrorCode.QueryError);

        // The workspace is still locked down.
        await ws.FailsAsync("LOAD httpfs", ErrorCode.QueryError);
        Assert.False((await ws.ScalarAsync("SELECT current_setting('enable_external_access')"))!.GetValue<bool>());
        await ws.FailsAsync("SET enable_external_access = true", ErrorCode.QueryError);
        await ws.FailsAsync($"SELECT * FROM read_text({Lit(secret)})", ErrorCode.QueryError);
        await ws.FailsAsync($"SELECT * FROM read_text({Lit(crafted)})", ErrorCode.QueryError);
        await ws.FailsAsync($"ATTACH {Lit(crafted)} AS again", ErrorCode.QueryError);
        await ws.FailsAsync("INSTALL httpfs", ErrorCode.QueryError);

        var everything = string.Join(" ", (await ws.QueryAsync("SELECT * FROM data")).Rows.Select(r => r.ToJsonString()))
            + string.Join(" ", (await ws.QueryAsync("SELECT * FROM defaults")).Rows.Select(r => r.ToJsonString()));
        Assert.DoesNotContain("TOP-SECRET", everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_with_a_generated_column_is_refused_and_its_expression_never_runs()
    {
        await using var fx = new WorkspaceFixture();
        DuckDbTestFiles.Create(
            Path.Combine(fx.FolderPath, "generated.duckdb"),
            "CREATE TABLE fine AS SELECT 1 AS v",
            "CREATE TABLE g (x INTEGER, y VARCHAR GENERATED ALWAYS AS (current_setting('temp_directory')) VIRTUAL)",
            "INSERT INTO g (x) VALUES (1)");
        var ws = await fx.GetAsync("s1");
        await ws.QueryAsync("CREATE TABLE mine AS SELECT 1 AS v");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("generated.duckdb")), false, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("generated column", ex.Message, StringComparison.Ordinal);
        Assert.Contains("'shared/generated.duckdb'", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["mine"], (await ws.ListTablesAsync(Ct)).Select(t => t.Name));
    }

    [Fact]
    public async Task A_file_that_breaks_while_reading_leaves_the_workspace_as_it_was()
    {
        await using var fx = new WorkspaceFixture();
        var file = Path.Combine(fx.FolderPath, "torn.duckdb");
        DuckDbTestFiles.Create(file, "CREATE TABLE big AS SELECT range AS id, md5(range::VARCHAR) AS h FROM range(200000)");

        // Corrupt the data blocks but keep the header: DuckDB's block checksums catch it.
        var bytes = await File.ReadAllBytesAsync(file, Ct);
        for (var i = 3 * 4096; i < bytes.Length; i += 97)
        {
            bytes[i] ^= 0x5A;
        }

        await File.WriteAllBytesAsync(file, bytes, Ct);
        var ws = await fx.GetAsync("s1");
        await ws.QueryAsync("CREATE TABLE mine AS SELECT 1 AS v");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("torn.duckdb")), false, Ct));

        Assert.True(ex.Code is ErrorCode.Usage or ErrorCode.QueryError, ex.Code.ToString());
        Assert.DoesNotContain(fx.FolderPath, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fx.Paths.DataDirectory, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["mine"], (await ws.ListTablesAsync(Ct)).Select(t => t.Name));
        Assert.Equal(1, (await ws.ScalarAsync("SELECT v FROM mine"))!.GetValue<long>());
    }

    [Fact]
    public async Task Agent_macros_named_like_built_ins_do_not_change_what_the_app_does()
    {
        await using var fx = new WorkspaceFixture();
        await File.WriteAllTextAsync(Path.Combine(fx.FolderPath, "in.csv"), "a,b\n1,x\n2,y\n3,z\n", Ct);
        var ws = await fx.GetAsync("s1");
        await ws.QueryAsync("CREATE TABLE keep AS SELECT range AS id FROM range(5)");

        // An agent's macros, unqualified, would win over these built-ins on any instance on this file.
        await ws.QueryAsync("CREATE MACRO count(x) AS 999");
        await ws.QueryAsync("CREATE MACRO count_star() AS 999");
        await ws.QueryAsync("CREATE MACRO lower(x) AS 'zzz'");
        await ws.QueryAsync("CREATE MACRO upper(x) AS 'zzz'");
        await ws.QueryAsync("CREATE MACRO read_csv(p) AS TABLE SELECT error(p) AS a");
        await ws.QueryAsync("CREATE MACRO duckdb_tables() AS TABLE SELECT 'workspace' AS database_name, 'main' AS schema_name, 'ghost' AS table_name, NULL::VARCHAR AS sql, false AS temporary");
        await ws.QueryAsync("CREATE MACRO duckdb_columns() AS TABLE SELECT 'ghost' AS table_name, 'c' AS column_name, 'X' AS data_type");
        await ws.QueryAsync("CREATE MACRO duckdb_views() AS TABLE SELECT 'workspace' AS database_name, 'main' AS schema_name, 'in_csv' AS view_name, false AS temporary, false AS internal");
        Assert.Equal(999, (await ws.QueryAsync("SELECT count(*) AS n FROM keep")).Rows[0]["n"]!.GetValue<long>());

        var imported = await ws.ImportAsync("in_csv", fx.Resolve("in.csv"), FileFormat.Csv, false, Ct);
        Assert.Equal(3, imported.RowCount);
        Assert.Equal(["BIGINT", "VARCHAR"], imported.Columns.Select(c => c.Type));

        var tables = await ws.ListTablesAsync(Ct);
        Assert.Equal(["in_csv", "keep"], tables.Select(t => t.Name));
        Assert.Equal(5, tables.Single(t => t.Name == "keep").RowCount);

        var export = await ws.ExportAsync("SELECT * FROM keep", [], fx.Resolve("out.csv"), FileFormat.Csv, Ct);
        Assert.Equal(5, export.RowCount);

        var saved = await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.Saved("macros"), false, Ct);
        Assert.Equal(["in_csv", "keep"], saved.Tables.Select(t => t.Name));
        Assert.Equal(["in_csv", "keep"], Assert.Single(await fx.Manager.Saved.ListAsync(Ct)).Tables);

        var opened = await fx.Manager.OpenAsync("s1", SavedWorkspaceLocation.Saved("macros"), replace: true, Ct);
        Assert.Equal([3L, 5L], opened.Tables.Select(t => t.RowCount));
    }

    [Fact]
    public async Task Refused_extension_listing_does_not_reveal_the_user_profile()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var ex = await ws.FailsAsync("SELECT * FROM duckdb_extensions()", ErrorCode.QueryError);

        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Error_messages_never_contain_the_folder_or_workspace_paths()
    {
        await using var fx = new WorkspaceFixture();
        await File.WriteAllTextAsync(Path.Combine(fx.FolderPath, "bad.csv"), "a,b\n1\n\"unterminated", Ct);
        var ws = await fx.GetAsync("s1");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("bad", fx.Resolve("bad.csv"), FileFormat.Parquet, false, Ct));

        Assert.DoesNotContain(fx.FolderPath, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fx.FolderPath.Replace('\\', '/'), ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fx.Paths.DataDirectory, ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>DuckDB files made outside the app, for tests: crafted content and patched headers.</summary>
internal static class DuckDbTestFiles
{
    /// <summary>Creates a DuckDB file with an unrestricted connection (as anyone could) and runs <paramref name="statements"/>.</summary>
    public static void Create(string path, params string[] statements)
    {
        using var connection = new DuckDBConnection($"DataSource={path}");
        connection.Open();
        foreach (var sql in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Writes <paramref name="version"/> into the main header and fixes its checksum (DuckDB's
    /// block checksum: 5381 XOR each 8-byte word times 0xbf58476d1ce4e5b9, over bytes 8-4095).
    /// </summary>
    public static void SetStorageVersion(string path, ulong version)
    {
        var bytes = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(12, 8), version);
        ulong sum = 5381;
        for (var i = 8; i + 8 <= 4096; i += 8)
        {
            sum ^= BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i, 8)) * 0xbf58476d1ce4e5b9UL;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), sum);
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>The error DuckDB gives when attaching the file read-only, or null when it attaches.</summary>
    public static string? AttachError(string path)
    {
        using var connection = new DuckDBConnection("DataSource=:memory:");
        connection.Open();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"ATTACH '{path.Replace("'", "''", StringComparison.Ordinal)}' AS f (READ_ONLY)";
            command.ExecuteNonQuery();
            return null;
        }
        catch (DuckDBException ex)
        {
            return ex.Message;
        }
    }
}
