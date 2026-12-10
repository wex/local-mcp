using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>Workspace lifetime: one file per session, deletion at session end, orphans, size cap, registration.</summary>
public sealed class WorkspaceManagerTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    [Fact]
    public async Task Each_session_gets_its_own_file_on_first_use()
    {
        await using var fx = new WorkspaceFixture();
        Assert.False(Directory.Exists(fx.Paths.WorkspacesDirectory) && Directory.EnumerateFileSystemEntries(fx.Paths.WorkspacesDirectory).Any());

        var a = await fx.GetAsync("a");
        var again = await fx.GetAsync("a");
        var b = await fx.GetAsync("b");
        Assert.Same(a, again);
        Assert.NotSame(a, b);
        Assert.Equal("a", a.SessionId);
        Assert.Equal(2, Directory.GetDirectories(fx.Paths.WorkspacesDirectory).Length);
        Assert.All(Directory.GetDirectories(fx.Paths.WorkspacesDirectory), d => Assert.True(File.Exists(Path.Combine(d, "workspace.duckdb"))));
        Assert.True(a.SizeBytes > 0);

        await a.QueryAsync("CREATE TABLE only_in_a AS SELECT 1 AS x");
        Assert.Single(await a.ListTablesAsync(Ct));
        Assert.Empty(await b.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Session_end_closes_and_deletes_the_workspace()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync("gone");
        await ws.QueryAsync("CREATE TABLE t AS SELECT range FROM range(1000)");
        var directory = Assert.Single(Directory.GetDirectories(fx.Paths.WorkspacesDirectory));

        await ((ISessionObserver)fx.Manager).SessionEndedAsync("gone");

        Assert.False(Directory.Exists(directory));
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.QueryAsync("SELECT 1"));
        Assert.Equal(ErrorCode.Cancelled, ex.Code);

        // A later call for the same id starts a fresh, empty workspace.
        var fresh = await fx.GetAsync("gone");
        Assert.Empty(await fresh.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Close_of_an_unknown_session_does_nothing()
    {
        await using var fx = new WorkspaceFixture();
        await fx.Manager.CloseAsync("never-seen");
        await fx.Manager.CloseAsync(null!);
    }

    [Fact]
    public async Task Close_waits_for_a_writer_and_stops_it()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var writer = await ws.CreateTableAsync("t", [new WorkspaceColumn("a", "INTEGER")], false, Ct);
        writer.AppendRow([1]);

        var closing = fx.Manager.CloseAsync("s1").AsTask();
        await Task.Delay(100, Ct);
        Assert.False(closing.IsCompleted);

        var ex = Assert.Throws<LocalMcpException>(() => writer.AppendRow([2]));
        Assert.Equal(ErrorCode.Cancelled, ex.Code);
        await writer.DisposeAsync();
        await closing;
        Assert.Empty(Directory.GetDirectories(fx.Paths.WorkspacesDirectory));
    }

    [Fact]
    public async Task New_workspaces_take_the_current_settings_and_open_ones_keep_theirs()
    {
        var first = new WorkspaceOptions
        {
            MemoryLimitBytes = 128L * 1024 * 1024,
            Threads = 1,
            MaxBytesPerWorkspace = 200L * 1024 * 1024,
            QueryLimits = new QueryLimits(7, 32 * 1024, TimeSpan.FromSeconds(30)),
        };
        var settings = new InMemoryWorkspaceSettings(first);
        await using var fx = new WorkspaceFixture(settings, engine: null);

        var before = await fx.GetAsync("before");
        var second = first with
        {
            MemoryLimitBytes = 256L * 1024 * 1024,
            Threads = Math.Min(2, Environment.ProcessorCount),
            MaxBytesPerWorkspace = 300L * 1024 * 1024,
            QueryLimits = first.QueryLimits with { MaxRows = 3 },
        };
        await settings.SaveAsync(second, Ct);
        var after = await fx.GetAsync("after");

        // The engine settings (DuckDB memory_limit and threads) and the app-side limits.
        Assert.Equal(1, (await before.ScalarAsync("SELECT current_setting('threads')"))!.GetValue<long>());
        Assert.Equal(second.Threads, (await after.ScalarAsync("SELECT current_setting('threads')"))!.GetValue<long>());
        Assert.Equal("128.0 MiB", (await before.ScalarAsync("SELECT current_setting('memory_limit')"))!.GetValue<string>());
        Assert.Equal("256.0 MiB", (await after.ScalarAsync("SELECT current_setting('memory_limit')"))!.GetValue<string>());
        Assert.Equal(first, ((DuckDbWorkspace)before).Options);
        Assert.Equal(second, ((DuckDbWorkspace)after).Options);
        Assert.Equal(7, (await before.QueryAsync("SELECT * FROM range(100)")).RowCount);
        Assert.Equal(3, (await after.QueryAsync("SELECT * FROM range(100)")).RowCount);

        // The same session keeps its workspace (and settings) until it ends.
        Assert.Same(before, await fx.GetAsync("before"));
        await fx.Manager.CloseAsync("before");
        var reopened = await fx.GetAsync("before");
        Assert.Equal(second, ((DuckDbWorkspace)reopened).Options);
    }

    [Fact]
    public async Task Orphans_are_deleted_and_live_workspaces_kept()
    {
        await using var fx = new WorkspaceFixture();
        var live = await fx.GetAsync("live");
        await live.QueryAsync("CREATE TABLE keep AS SELECT 1 AS x");

        // What a crash leaves: a workspace directory and a stray file.
        var orphanDir = Path.Combine(fx.Paths.WorkspacesDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(orphanDir, "tmp"));
        await File.WriteAllTextAsync(Path.Combine(orphanDir, "workspace.duckdb"), "left over", Ct);
        var orphanFile = Path.Combine(fx.Paths.WorkspacesDirectory, "stray.duckdb.wal");
        await File.WriteAllTextAsync(orphanFile, "left over", Ct);

        await fx.Manager.CleanUpOrphansAsync(Ct);

        Assert.False(Directory.Exists(orphanDir));
        Assert.False(File.Exists(orphanFile));
        Assert.Single(Directory.GetDirectories(fx.Paths.WorkspacesDirectory));
        Assert.Single(await live.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Clean_up_without_a_workspaces_directory_does_nothing()
    {
        await using var fx = new WorkspaceFixture();
        await fx.Manager.CleanUpOrphansAsync(Ct);
    }

    [Fact]
    public async Task Size_cap_stops_a_growing_statement_and_rolls_it_back()
    {
        await using var fx = new WorkspaceFixture(new WorkspaceOptions { MaxBytesPerWorkspace = 4L * 1024 * 1024 });
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE small AS SELECT 1 AS x");

        var ex = await ws.FailsAsync("CREATE TABLE big AS SELECT range AS i, md5(range::VARCHAR) || md5((range + 1)::VARCHAR) AS s FROM range(2000000)", ErrorCode.LimitExceeded);
        Assert.Contains("size limit", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["small"], (await ws.ListTablesAsync(Ct)).Select(t => t.Name));

        // Over the cap, statements that do not grow the file still run.
        Assert.Equal(1, (await ws.ScalarAsync("SELECT count(*) FROM small"))!.GetValue<long>());
        await ws.QueryAsync("DROP TABLE small");
    }

    [Fact]
    public async Task Size_cap_stops_a_table_writer()
    {
        await using var fx = new WorkspaceFixture(
            new WorkspaceOptions { MaxBytesPerWorkspace = 4L * 1024 * 1024 },
            WorkspaceEngineSettings.Default with { SizeCheckRows = 1024 });
        var ws = await fx.GetAsync();
        var writer = await ws.CreateTableAsync("t", [new WorkspaceColumn("s", "VARCHAR")], false, Ct);
        await using (writer)
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(async () =>
            {
                for (var i = 0; i < 2_000_000; i++)
                {
                    writer.AppendRow([Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")]);
                }

                await writer.CompleteAsync(Ct);
            });
            Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        }

        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Size_cap_stops_an_import()
    {
        await using var fx = new WorkspaceFixture(new WorkspaceOptions { MaxBytesPerWorkspace = 2L * 1024 * 1024 });
        var big = fx.Resolve("big.csv");
        await using (var stream = File.CreateText(big.FullPath))
        {
            await stream.WriteLineAsync("id,s");
            for (var i = 0; i < 300_000; i++)
            {
                await stream.WriteLineAsync($"{i},{Guid.NewGuid():N}{Guid.NewGuid():N}");
            }
        }

        var ws = await fx.GetAsync();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("big", big, FileFormat.Csv, false, Ct));
        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public void Module_registers_one_manager_that_is_also_the_session_observer()
    {
        var services = new ServiceCollection();
        services.AddSingleton(AppPaths.ForTemp());
        services.AddServiceModules(typeof(WorkspaceManager).Assembly);
        using var provider = services.BuildServiceProvider();

        var manager = provider.GetRequiredService<IWorkspaceManager>();
        Assert.IsType<WorkspaceManager>(manager);
        Assert.Contains(provider.GetServices<ISessionObserver>(), o => ReferenceEquals(o, manager));
        Assert.IsType<JsonWorkspaceSettings>(provider.GetRequiredService<IWorkspaceSettings>());
        Assert.NotNull(provider.GetRequiredService<IWorkspaceLoader>());
    }
}
