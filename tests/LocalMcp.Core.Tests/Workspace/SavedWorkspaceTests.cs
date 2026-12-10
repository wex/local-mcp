using LocalMcp.Core.Contracts;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>WP 4C: saving the workspace's tables by name or to a shared-folder file, and opening them again.</summary>
public sealed class SavedWorkspaceTests
{
    private const long MiB = 1024 * 1024;

    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static SavedWorkspaceLocation Named(string name) => SavedWorkspaceLocation.Saved(name);

    private static async Task FillAsync(IWorkspace ws)
    {
        await ws.QueryAsync("""
            CREATE TABLE orders AS
            SELECT range AS id, 'name ' || range AS name, (range * 1.25)::DECIMAL(12,2) AS amount,
                   TIMESTAMPTZ '2024-01-02 03:04:05+00' + to_days(range::INTEGER) AS ts
            FROM range(1000)
            """);
        await ws.QueryAsync("CREATE SCHEMA stats");
        await ws.QueryAsync("CREATE TABLE stats.daily AS SELECT 1 AS day, 42.5::DOUBLE AS total");
        await ws.QueryAsync("CREATE TYPE mood AS ENUM ('ok', 'sad')");
        await ws.QueryAsync("CREATE TABLE moods AS SELECT 'ok'::mood AS m");
        await ws.QueryAsync("CREATE VIEW recent AS SELECT * FROM orders WHERE id > 990");
    }

    [Fact]
    public async Task Save_by_name_and_open_in_another_session_round_trips()
    {
        await using var fx = new WorkspaceFixture();
        var s1 = await fx.GetAsync("s1");
        await FillAsync(s1);

        var saved = await fx.Manager.SaveAsync("s1", Named("Monthly-2026"), overwrite: false, Ct);

        Assert.Equal(["moods", "orders", "stats.daily"], saved.Tables.Select(t => t.Name));
        Assert.Equal(1000, saved.Tables.Single(t => t.Name == "orders").RowCount);
        var file = Path.Combine(fx.Paths.DataDirectory, "workspaces-saved", "Monthly-2026.duckdb");
        Assert.True(File.Exists(file));
        Assert.Equal(new FileInfo(file).Length, saved.Bytes);
        Assert.Equal([file, Path.ChangeExtension(file, ".sources.json")], Directory.GetFiles(Path.GetDirectoryName(file)!).Order(StringComparer.OrdinalIgnoreCase));

        var listed = Assert.Single(await fx.Manager.Saved.ListAsync(Ct));
        Assert.Equal("Monthly-2026", listed.Name);
        Assert.Equal(saved.Bytes, listed.SizeBytes);
        Assert.Equal(["moods", "orders", "stats.daily"], listed.Tables);
        Assert.Null(listed.Problem);
        Assert.True(DateTimeOffset.UtcNow - listed.Modified < TimeSpan.FromMinutes(5));

        // Names are case-insensitive.
        var opened = await fx.Manager.OpenAsync("s2", Named("monthly-2026"), replace: false, Ct);
        Assert.Equal(["moods", "orders", "stats.daily"], opened.Tables.Select(t => t.Name));
        var orders = opened.Tables.Single(t => t.Name == "orders");
        Assert.Equal(["BIGINT", "VARCHAR", "DECIMAL(12,2)", "TIMESTAMP WITH TIME ZONE"], orders.Columns.Select(c => c.Type));

        var s2 = await fx.GetAsync("s2");
        Assert.Equal("1248.75", (await s2.ScalarAsync("SELECT amount::VARCHAR FROM orders WHERE id = 999"))!.GetValue<string>());
        Assert.Equal(42.5, (await s2.ScalarAsync("SELECT total FROM stats.daily"))!.GetValue<double>());
        Assert.Equal("ok", (await s2.ScalarAsync("SELECT m::VARCHAR FROM moods"))!.GetValue<string>());
        Assert.Equal(["moods", "orders", "stats.daily"], (await s2.ListTablesAsync(Ct)).Select(t => t.Name));

        // Only tables are saved: the view is not.
        await s2.FailsAsync("SELECT * FROM recent", ErrorCode.QueryError);
    }

    [Fact]
    public async Task An_existing_name_needs_overwrite_which_replaces_it()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS v");
        await fx.Manager.SaveAsync("s1", Named("keep"), false, Ct);
        await ws.QueryAsync("DROP TABLE t");
        await ws.QueryAsync("CREATE TABLE u AS SELECT 2 AS v");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named("KEEP"), false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("'keep' already exists", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["t"], Assert.Single(await fx.Manager.Saved.ListAsync(Ct)).Tables);

        await fx.Manager.SaveAsync("s1", Named("keep"), true, Ct);
        Assert.Equal(["u"], Assert.Single(await fx.Manager.Saved.ListAsync(Ct)).Tables);
        Assert.Single(Directory.GetFiles(fx.Manager.Saved.Directory, "*.duckdb"));
    }

    [Fact]
    public async Task Open_fails_on_existing_names_without_replace_and_changes_nothing()
    {
        await using var fx = new WorkspaceFixture();
        var s1 = await fx.GetAsync("s1");
        await s1.QueryAsync("CREATE TABLE a AS SELECT 1 AS v");
        await s1.QueryAsync("CREATE TABLE b AS SELECT 2 AS v");
        await fx.Manager.SaveAsync("s1", Named("ab"), false, Ct);

        var s2 = await fx.GetAsync("s2");
        await s2.QueryAsync("CREATE TABLE B AS SELECT 'mine' AS v");
        await s2.QueryAsync("CREATE VIEW a AS SELECT 'view' AS v");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s2", Named("ab"), false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("view 'a'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("table 'B'", ex.Message, StringComparison.Ordinal);
        Assert.Equal("mine", (await s2.ScalarAsync("SELECT v FROM b"))!.GetValue<string>());
        Assert.Equal("view", (await s2.ScalarAsync("SELECT v FROM a"))!.GetValue<string>());
        Assert.Single(await s2.ListTablesAsync(Ct));

        var opened = await fx.Manager.OpenAsync("s2", Named("ab"), true, Ct);
        Assert.Equal(["a", "b"], opened.Tables.Select(t => t.Name));
        Assert.Equal(1, (await s2.ScalarAsync("SELECT v FROM a"))!.GetValue<long>());
        Assert.Equal(2, (await s2.ScalarAsync("SELECT v FROM b"))!.GetValue<long>());
    }

    [Fact]
    public async Task Saving_an_empty_workspace_and_opening_an_unknown_name_are_USAGE()
    {
        await using var fx = new WorkspaceFixture();
        await fx.GetAsync();

        var empty = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named("nothing"), false, Ct));
        Assert.Equal(ErrorCode.Usage, empty.Code);
        Assert.Contains("no tables", empty.Message, StringComparison.Ordinal);
        Assert.Empty(await fx.Manager.Saved.ListAsync(Ct));

        var unknown = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s1", Named("nothing"), false, Ct));
        Assert.Equal(ErrorCode.Usage, unknown.Code);
        Assert.Contains("no saved workspace named 'nothing'", unknown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("x.")]
    [InlineData("a/b")]
    [InlineData(@"..\x")]
    [InlineData("CON")]
    [InlineData("lpt1.data")]
    [InlineData("C:x")]
    public async Task Bad_names_are_USAGE(string name)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS v");

        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named(name), false, Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s1", Named(name), false, Ct))).Code);
        Assert.False(Directory.Exists(fx.Manager.Saved.Directory) && Directory.EnumerateFiles(fx.Manager.Saved.Directory).Any());
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("Sales_2026-11.v2", true)]
    [InlineData("9lives", true)]
    [InlineData("-x", false)]
    [InlineData("_x", false)]
    [InlineData("com9", false)]
    [InlineData("Con.backup", false)]
    [InlineData("console", true)]
    public void The_name_rule(string name, bool valid)
    {
        Assert.Equal(valid, SavedWorkspaceNames.IsValid(name));
        Assert.False(SavedWorkspaceNames.IsValid(new string('a', SavedWorkspaceNames.MaxLength + 1)));
        Assert.True(SavedWorkspaceNames.IsValid(new string('a', SavedWorkspaceNames.MaxLength)));
    }

    [Fact]
    public async Task The_total_size_cap_stops_a_save_and_leaves_nothing_behind()
    {
        await using var fx = new WorkspaceFixture(new WorkspaceOptions { MaxBytesSavedWorkspaces = 2 * MiB });
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE small AS SELECT 1 AS v");
        var first = await fx.Manager.SaveAsync("s1", Named("small"), false, Ct);
        Assert.True(first.Bytes < 2 * MiB);

        await ws.QueryAsync("CREATE TABLE big AS SELECT range AS id, md5(range::VARCHAR) AS h FROM range(300000)");
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named("big"), false, Ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Contains("Workspace page", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["small.duckdb", "small.sources.json"], Directory.GetFiles(fx.Manager.Saved.Directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // The workspace itself is fine afterwards.
        Assert.Equal(300000, (await ws.ScalarAsync("SELECT count(*) FROM big"))!.GetValue<long>());
    }

    [Fact]
    public async Task Overwriting_does_not_count_the_old_file_against_the_cap()
    {
        var settings = new InMemoryWorkspaceSettings();
        await using var fx = new WorkspaceFixture(settings, WorkspaceEngineSettings.Default);
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT range AS id, md5(range::VARCHAR) AS h FROM range(60000)");
        var first = await fx.Manager.SaveAsync("s1", Named("one"), false, Ct);

        // Room for just under two copies: the old file must not count when it is replaced, and
        // a second name does not fit. (A save's file grows past its final size while it is
        // written and the cap is polled meanwhile, so one and a half copies was flaky.)
        await settings.SaveAsync(settings.Current with { MaxBytesSavedWorkspaces = (first.Bytes * 2) - 1 }, Ct);
        await fx.Manager.SaveAsync("s1", Named("one"), true, Ct);
        await fx.Manager.SaveAsync("s1", Named("ONE"), true, Ct);
        Assert.Single(await fx.Manager.Saved.ListAsync(Ct));

        // A second copy under another name does not fit. The size of a save varies a little
        // from run to run, so the cap is set from the file now on disk: room for one and a half.
        var onDisk = new FileInfo(Assert.Single(Directory.GetFiles(fx.Manager.Saved.Directory, "*.duckdb"))).Length;
        await settings.SaveAsync(settings.Current with { MaxBytesSavedWorkspaces = onDisk * 3 / 2 }, Ct);
        var second = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named("two"), false, Ct));
        Assert.Equal(ErrorCode.LimitExceeded, second.Code);
        Assert.Single(Directory.GetFiles(fx.Manager.Saved.Directory, "*.duckdb"));
    }

    [Fact]
    public async Task A_full_store_fails_before_writing()
    {
        await using var fx = new WorkspaceFixture(new WorkspaceOptions { MaxBytesSavedWorkspaces = 1 * MiB });
        Directory.CreateDirectory(fx.Manager.Saved.Directory);
        await File.WriteAllBytesAsync(Path.Combine(fx.Manager.Saved.Directory, "filler.duckdb"), new byte[(int)MiB], Ct);
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS v");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named("x"), false, Ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Equal(["filler.duckdb"], Directory.GetFiles(fx.Manager.Saved.Directory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Opening_respects_the_workspace_size_cap()
    {
        var settings = new InMemoryWorkspaceSettings();
        await using var fx = new WorkspaceFixture(settings, WorkspaceEngineSettings.Default);
        var s1 = await fx.GetAsync("s1");
        await s1.QueryAsync("CREATE TABLE big AS SELECT range AS id, md5(range::VARCHAR) AS h FROM range(300000)");
        await fx.Manager.SaveAsync("s1", Named("big"), false, Ct);

        // A session created now has a 2 MiB workspace.
        await settings.SaveAsync(settings.Current with { MaxBytesPerWorkspace = 2 * MiB }, Ct);
        var s2 = await fx.GetAsync("s2");
        await s2.QueryAsync("CREATE TABLE mine AS SELECT 1 AS v");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s2", Named("big"), false, Ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Equal(["mine"], (await s2.ListTablesAsync(Ct)).Select(t => t.Name));
    }

    [Fact]
    public async Task Opening_stops_at_the_cap_while_copying()
    {
        var settings = new InMemoryWorkspaceSettings();
        await using var fx = new WorkspaceFixture(settings, WorkspaceEngineSettings.Default with { SizePollInterval = TimeSpan.FromMilliseconds(5) });
        var s1 = await fx.GetAsync("s1");
        await s1.QueryAsync("CREATE TABLE big AS SELECT range AS id, md5(range::VARCHAR) AS h FROM range(400000)");
        var saved = await fx.Manager.SaveAsync("s1", Named("big"), false, Ct);

        // The file fits, but the copy (with the workspace's own data) does not.
        await settings.SaveAsync(settings.Current with { MaxBytesPerWorkspace = saved.Bytes + (256 * 1024) }, Ct);
        var s2 = await fx.GetAsync("s2");
        await s2.QueryAsync("CREATE TABLE mine AS SELECT range AS id, md5(range::VARCHAR) AS h FROM range(200000)");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s2", Named("big"), false, Ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Equal(["mine"], (await s2.ListTablesAsync(Ct)).Select(t => t.Name));
    }

    [Fact]
    public async Task Save_to_and_open_from_a_shared_folder_file()
    {
        await using var fx = new WorkspaceFixture();
        var s1 = await fx.GetAsync("s1");
        await FillAsync(s1);
        var target = fx.Resolve("handover.duckdb");

        var saved = await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.InFile(target), false, Ct);

        Assert.Equal(["handover.duckdb"], Directory.GetFiles(fx.FolderPath).Select(Path.GetFileName));
        Assert.Equal(new FileInfo(target.FullPath).Length, saved.Bytes);
        Assert.Empty(await fx.Manager.Saved.ListAsync(Ct));

        var opened = await fx.Manager.OpenAsync("s2", SavedWorkspaceLocation.InFile(fx.Resolve("handover.duckdb")), false, Ct);
        Assert.Equal(["moods", "orders", "stats.daily"], opened.Tables.Select(t => t.Name));
        var s2 = await fx.GetAsync("s2");
        Assert.Equal(1000, (await s2.ScalarAsync("SELECT count(*) FROM orders"))!.GetValue<long>());

        // The private copy is gone and the user's file is unchanged.
        Assert.Empty(Directory.GetDirectories(fx.Paths.WorkspacesDirectory).SelectMany(d => Directory.GetFiles(d, "open-*")));
        Assert.Equal(saved.Bytes, new FileInfo(target.FullPath).Length);
        Assert.Equal(["handover.duckdb"], Directory.GetFiles(fx.FolderPath).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Saving_over_a_file_needs_the_resolvers_overwrite()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS v");
        var path = Path.Combine(fx.FolderPath, "x.duckdb");
        await File.WriteAllTextAsync(path, "appeared after the check", Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("x.duckdb")), false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("shared/x.duckdb", ex.Message, StringComparison.Ordinal);
        Assert.Equal("appeared after the check", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal(["x.duckdb"], Directory.GetFiles(fx.FolderPath).Select(Path.GetFileName));

        await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("x.duckdb", overwrite: true)), true, Ct);
        Assert.Equal(["t"], (await fx.Manager.OpenAsync("s2", SavedWorkspaceLocation.InFile(fx.Resolve("x.duckdb")), false, Ct)).Tables.Select(t => t.Name));
    }

    [Fact]
    public async Task A_file_that_is_not_DuckDB_is_USAGE()
    {
        await using var fx = new WorkspaceFixture();
        await File.WriteAllTextAsync(Path.Combine(fx.FolderPath, "fake.duckdb"), "SQLite format 3\0 but not really", Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("fake.duckdb")), false, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal("'shared/fake.duckdb' is not a DuckDB database file.", ex.Message);
    }

    [Theory]
    [InlineData(69UL, "newer version of DuckDB")]
    [InlineData(1000UL, "newer version of DuckDB")]
    [InlineData(63UL, "older than 0.10")]
    public async Task A_file_from_another_DuckDB_storage_version_is_refused_with_a_clear_message(ulong version, string expected)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS v");
        await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("v.duckdb")), false, Ct);
        DuckDbTestFiles.SetStorageVersion(Path.Combine(fx.FolderPath, "v.duckdb"), version);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s2", SavedWorkspaceLocation.InFile(fx.Resolve("v.duckdb")), false, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Contains("'shared/v.duckdb'", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fx.FolderPath, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_storage_version_bounds_match_the_engine()
    {
        var dir = Directory.CreateTempSubdirectory("local-mcp-4c-").FullName;
        try
        {
            var file = Path.Combine(dir, "v.duckdb");
            DuckDbTestFiles.Create(file, "CREATE TABLE t AS SELECT 1 AS v");

            DuckDbTestFiles.SetStorageVersion(file, DuckDbFile.MaxStorageVersion);
            Assert.Null(DuckDbTestFiles.AttachError(file));
            DuckDbTestFiles.SetStorageVersion(file, DuckDbFile.MinStorageVersion);
            Assert.Null(DuckDbTestFiles.AttachError(file));

            DuckDbTestFiles.SetStorageVersion(file, DuckDbFile.MaxStorageVersion + 1);
            Assert.Contains("version number", DuckDbTestFiles.AttachError(file), StringComparison.Ordinal);
            DuckDbTestFiles.SetStorageVersion(file, DuckDbFile.MinStorageVersion - 1);
            Assert.Contains("version number", DuckDbTestFiles.AttachError(file), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Saved_workspaces_survive_session_end_restart_and_orphan_clean_up()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 7 AS v");
        await fx.Manager.SaveAsync("s1", Named("keep"), false, Ct);
        await fx.Manager.CloseAsync("s1");

        // A save that crashed half-way left a temporary file.
        var stale = Path.Combine(fx.Manager.Saved.Directory, ".keep." + Guid.NewGuid().ToString("N") + ".tmp");
        await File.WriteAllTextAsync(stale, "half", Ct);
        await File.WriteAllTextAsync(stale + ".wal", "half", Ct);
        await fx.Manager.DisposeAsync();

        // The next start: a new manager on the same folders.
        await using var restarted = new WorkspaceManager(fx.Paths, fx.Settings, WorkspaceEngineSettings.Default, new SqlPreparer(), fx.Pause, TimeProvider.System);
        await restarted.CleanUpOrphansAsync(Ct);

        Assert.False(File.Exists(stale));
        Assert.False(File.Exists(stale + ".wal"));
        Assert.Equal(["keep"], (await restarted.Saved.ListAsync(Ct)).Select(s => s.Name));
        await restarted.OpenAsync("later", Named("keep"), false, Ct);
        var later = await restarted.GetAsync("later", Ct);
        Assert.Equal(7, (await later.ScalarAsync("SELECT v FROM t"))!.GetValue<long>());
    }

    [Fact]
    public async Task Rename_and_delete_are_for_the_user_and_follow_the_rules()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS v");
        await fx.Manager.SaveAsync("s1", Named("one"), false, Ct);
        await fx.Manager.SaveAsync("s1", Named("two"), false, Ct);
        var changes = 0;
        fx.Manager.Saved.Changed += (_, _) => Interlocked.Increment(ref changes);
        var store = fx.Manager.Saved;

        await store.RenameAsync("one", "First", Ct);
        await store.RenameAsync("first", "FIRST", Ct);
        Assert.Equal(["FIRST", "two"], (await store.ListAsync(Ct)).Select(s => s.Name));

        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.RenameAsync("first", "Two", Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.RenameAsync("first", "bad name", Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.RenameAsync("missing", "other", Ct))).Code);

        await store.DeleteAsync("two", Ct);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => store.DeleteAsync("two", Ct))).Code);
        Assert.Equal(["FIRST"], (await store.ListAsync(Ct)).Select(s => s.Name));
        Assert.Equal(["FIRST.duckdb", "FIRST.sources.json"], Directory.GetFiles(store.Directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(3, changes);

        // The renamed one still opens.
        Assert.Equal(["t"], (await fx.Manager.OpenAsync("s2", Named("first"), false, Ct)).Tables.Select(t => t.Name));
    }

    [Fact]
    public async Task Files_the_user_put_in_the_folder_are_listed_with_their_problems()
    {
        await using var fx = new WorkspaceFixture();
        Directory.CreateDirectory(fx.Manager.Saved.Directory);
        await File.WriteAllTextAsync(Path.Combine(fx.Manager.Saved.Directory, "junk.duckdb"), "not a database", Ct);
        DuckDbTestFiles.Create(Path.Combine(fx.Manager.Saved.Directory, "my copy.duckdb"), "CREATE TABLE t AS SELECT 1 AS v");

        var listed = await fx.Manager.Saved.ListAsync(Ct);

        Assert.Equal(["junk", "my copy"], listed.Select(s => s.Name));
        Assert.Contains("not a DuckDB database file", listed[0].Problem, StringComparison.Ordinal);
        Assert.Contains("not valid", listed[1].Problem, StringComparison.Ordinal);

        // The user can rename the second to a valid name; then agents can use it.
        await fx.Manager.Saved.RenameAsync("my copy", "my_copy", Ct);
        var renamed = (await fx.Manager.Saved.ListAsync(Ct)).Single(s => s.Name == "my_copy");
        Assert.Null(renamed.Problem);
        Assert.Equal(["t"], renamed.Tables);
    }

    [Fact]
    public async Task A_table_with_a_generated_column_is_not_saved()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE g (x INTEGER, y VARCHAR GENERATED ALWAYS AS (current_setting('temp_directory')) VIRTUAL)");
        await ws.QueryAsync("INSERT INTO g (x) VALUES (1)");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s1", Named("g"), false, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("generated column", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await fx.Manager.Saved.ListAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_saves_and_opens_of_one_name_do_not_collide()
    {
        await using var fx = new WorkspaceFixture();
        for (var i = 0; i < 4; i++)
        {
            var ws = await fx.GetAsync($"s{i}");
            await ws.QueryAsync($"CREATE TABLE t AS SELECT {i} AS v FROM range(10000)");
        }

        await fx.Manager.SaveAsync("s0", Named("shared"), false, Ct);
        var tasks = Enumerable.Range(0, 4).Select(i => i % 2 == 0
            ? (Task)fx.Manager.SaveAsync($"s{i}", Named("shared"), true, Ct)
            : fx.Manager.OpenAsync($"s{i}", Named("shared"), true, Ct));
        await Task.WhenAll(tasks);

        Assert.Single(Directory.GetFiles(fx.Manager.Saved.Directory, "*.duckdb"));
        Assert.Equal(["t"], Assert.Single(await fx.Manager.Saved.ListAsync(Ct)).Tables);
    }
}
