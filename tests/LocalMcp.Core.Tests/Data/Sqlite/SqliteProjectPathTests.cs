using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tests.Files;
using LocalMcp.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Data.Sqlite;

/// <summary>
/// A SQLite profile whose database is named relative to a portable project (PLAN 7j, SPEC
/// 8.1): it opens, it still opens after the project folder moved, nothing but a file in
/// <c>project\files</c> can be named that way, and an installed copy refuses it as before.
/// </summary>
public sealed class SqliteProjectPathTests : IDisposable
{
    private readonly PortableSandbox _box = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _box.Dispose();
    }

    private static Profile Relative(string dataSource, WriteMode writeMode = WriteMode.Never) =>
        TestProfiles.Sqlite("shop", writeMode: writeMode) with { ConnectionString = "Data Source=" + dataSource };

    private static QueryRunner Runner(Profile profile, AppPaths? paths, PauseState pause) =>
        new(new InMemoryProfileStore(profile), new InMemorySecretStore(), [new SqliteDriver(paths)], new FakeSqlPreparer(), pause, TimeProvider.System);

    /// <summary>Creates a database with one table and one row holding <paramref name="marker"/>.</summary>
    private static string CreateDatabase(string directory, string name, string marker = "from the project")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE notes (text TEXT); INSERT INTO notes VALUES ($marker)";
        command.Parameters.AddWithValue("$marker", marker);
        command.ExecuteNonQuery();
        return path;
    }

    private static async Task<string?> ReadMarkerAsync(Profile profile, AppPaths? paths)
    {
        using var pause = new PauseState();
        var result = await Runner(profile, paths, pause).QueryAsync(new StatementRequest(profile.Name, "SELECT text FROM notes", []), Ct);
        return result.Rows[0]["text"]?.GetValue<string>();
    }

    private async Task<LocalMcpException> Refused(Profile profile, AppPaths? paths, ErrorCode code = ErrorCode.Usage)
    {
        using var pause = new PauseState();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(
            () => Runner(profile, paths, pause).QueryAsync(new StatementRequest(profile.Name, "SELECT 1", []), Ct));
        Assert.Equal(code, ex.Code);

        // The message reaches the agent: it never says where the project is.
        Assert.DoesNotContain(_box.Base, ex.Message, StringComparison.OrdinalIgnoreCase);
        return ex;
    }

    [Theory]
    [InlineData(@"files\data\shop.db")]
    [InlineData("files/data/shop.db")]
    [InlineData(@"FILES\Data\shop.db")]
    public async Task A_database_in_the_files_folder_opens_by_its_relative_path(string dataSource)
    {
        Assert.SkipUnless(
            OperatingSystem.IsWindows() || dataSource.StartsWith("files", StringComparison.Ordinal),
            "Another case names the same file only on a file system that ignores case.");
        CreateDatabase(Path.Combine(_box.Files, "data"), "shop.db");

        Assert.Equal("from the project", await ReadMarkerAsync(Relative(dataSource), _box.Paths));
    }

    [Fact]
    public async Task Writes_go_to_the_database_in_the_project()
    {
        var path = CreateDatabase(_box.Files, "shop.db");
        var profile = Relative(@"files\shop.db", WriteMode.Allow);
        using var pause = new PauseState();

        await Runner(profile, _box.Paths, pause).ExecAsync(new StatementRequest("shop", "INSERT INTO notes VALUES ('added')", []), Ct);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM notes";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public async Task The_relative_path_follows_the_project_to_another_root()
    {
        CreateDatabase(Path.Combine(_box.Files, "data"), "shop.db");
        var profile = Relative(@"files\data\shop.db");
        Assert.Equal("from the project", await ReadMarkerAsync(profile, _box.Paths));

        var moved = _box.MoveTo("moved copy");

        Assert.False(Directory.Exists(Path.Combine(_box.Base, "copy-a")));
        Assert.Equal("from the project", await ReadMarkerAsync(profile, moved));
    }

    [Fact]
    public async Task Each_copy_of_the_project_opens_its_own_database()
    {
        CreateDatabase(Path.Combine(_box.Files, "data"), "shop.db", "copy a");
        var other = AppPaths.ForPortable(Path.Combine(_box.Base, "copy-c"), "machine-c");
        CreateDatabase(Path.Combine(other.ProjectFilesDirectory!, "data"), "shop.db", "copy c");
        var profile = Relative(@"files\data\shop.db");

        Assert.Equal("copy a", await ReadMarkerAsync(profile, _box.Paths));
        Assert.Equal("copy c", await ReadMarkerAsync(profile, other));
    }

    [Fact]
    public async Task An_absolute_path_still_works_in_a_portable_copy()
    {
        var path = CreateDatabase(_box.Outside, "elsewhere.db", "absolute");

        Assert.Equal("absolute", await ReadMarkerAsync(Relative(path), _box.Paths));
        Assert.Equal("absolute", await ReadMarkerAsync(Relative(Path.Combine(_box.Files, "..", "..", "..", "outside", "elsewhere.db")), _box.Paths));
    }

    [Theory]
    [InlineData("shop.db")]
    [InlineData(@"data\shop.db")]
    [InlineData(@"settings\profiles.json")]
    [InlineData(@"..\outside\elsewhere.db")]
    [InlineData(@"files\..\..\outside\elsewhere.db")]
    [InlineData(@"files\..\settings\shop.db")]
    [InlineData(@"files\.\shop.db")]
    [InlineData(@"files\shop.db?mode=rwc")]
    [InlineData("file:files/shop.db?mode=rwc")]
    [InlineData(@"files\shop.db:stream")]
    [InlineData(@"\outside\elsewhere.db")]
    [InlineData("")]
    public async Task Any_other_relative_path_is_a_usage_error(string dataSource)
    {
        CreateDatabase(_box.Files, "shop.db");
        CreateDatabase(_box.Outside, "elsewhere.db");
        CreateDatabase(_box.Paths.SettingsDirectory, "shop.db");
        var profile = TestProfiles.Sqlite("shop") with
        {
            ConnectionString = new SqliteConnectionStringBuilder { DataSource = dataSource }.ConnectionString,
        };

        var ex = await Refused(profile, _box.Paths);

        Assert.Contains("an absolute file path, or by a path in the project's files folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_database_is_connection_failed_and_is_never_created()
    {
        Directory.CreateDirectory(Path.Combine(_box.Files, "data"));
        var profile = Relative(@"files\data\new.db", WriteMode.Allow);

        await Refused(profile, _box.Paths, ErrorCode.ConnectionFailed);
        using var pause = new PauseState();
        var exec = await Assert.ThrowsAsync<LocalMcpException>(
            () => Runner(profile, _box.Paths, pause).ExecAsync(new StatementRequest("shop", "CREATE TABLE x (a)", []), Ct));

        Assert.Equal(ErrorCode.ConnectionFailed, exec.Code);
        Assert.DoesNotContain(_box.Base, exec.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_box.Files, "data")));
    }

    [Fact]
    public async Task A_junction_inside_files_does_not_take_the_database_outside()
    {
        CreateDatabase(_box.Outside, "elsewhere.db", "outside");
        FilesSandbox.CreateJunction(Path.Combine(_box.Files, "link"), _box.Outside);

        var ex = await Refused(Relative(@"files\link\elsewhere.db"), _box.Paths);

        Assert.Contains("leads outside the project's files folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_symlink_inside_files_does_not_take_the_database_outside()
    {
        var outside = CreateDatabase(_box.Outside, "elsewhere.db", "outside");
        FilesSandbox.CreateSymlink(Path.Combine(_box.Files, "shop.db"), outside, directory: false);

        var ex = await Refused(Relative(@"files\shop.db"), _box.Paths);

        Assert.Contains("leads outside the project's files folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_that_stays_inside_files_is_followed()
    {
        CreateDatabase(Path.Combine(_box.Files, "real"), "shop.db", "inside");
        FilesSandbox.CreateJunction(Path.Combine(_box.Files, "alias"), Path.Combine(_box.Files, "real"));

        Assert.Equal("inside", await ReadMarkerAsync(Relative(@"files\alias\shop.db"), _box.Paths));
    }

    [Theory]
    [InlineData(@"files\data\shop.db")]
    [InlineData("files/data/shop.db")]
    [InlineData("files")]
    public async Task An_installed_copy_refuses_the_relative_path_as_before(string dataSource)
    {
        var installed = AppPaths.ForTemp();
        try
        {
            // Even when such a file exists under the data folder and the working directory.
            CreateDatabase(Path.Combine(installed.DataDirectory, "files", "data"), "shop.db");
            var profile = Relative(dataSource);

            foreach (var paths in new[] { installed, null })
            {
                var ex = await Refused(profile, paths);
                Assert.Equal("Profile 'shop' must name the SQLite database by an absolute file path.", ex.Message);
            }
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(installed.DataDirectory)!, recursive: true);
        }
    }

    [Fact]
    public async Task The_registered_driver_knows_the_copys_paths()
    {
        CreateDatabase(_box.Files, "shop.db");
        var services = new ServiceCollection()
            .AddSingleton(_box.Paths)
            .AddSingleton<IProfileStore>(new InMemoryProfileStore(Relative(@"files\shop.db")))
            .AddSingleton<ISecretStore>(new InMemorySecretStore())
            .AddSingleton<ISqlPreparer>(new FakeSqlPreparer())
            .AddServiceModules(typeof(QueryRunner).Assembly);
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IQueryRunner>().QueryAsync(new StatementRequest("shop", "SELECT text FROM notes", []), Ct);

        Assert.Equal(1, result.RowCount);
    }

    // ---- SqliteDatabasePath, as the Profiles page uses it ---------------------------------------

    [Fact]
    public void The_data_source_is_read_from_and_written_to_a_connection_string()
    {
        Assert.True(SqliteDatabasePath.TryGetDataSource(@"Data Source=files\data\shop.db;Foreign Keys=True", out var dataSource));
        Assert.Equal(@"files\data\shop.db", dataSource);
        Assert.True(SqliteDatabasePath.TryGetDataSource(@"Filename=""C:\My Data\a;b.db""", out dataSource));
        Assert.Equal(@"C:\My Data\a;b.db", dataSource);
        Assert.False(SqliteDatabasePath.TryGetDataSource(null, out _));
        Assert.False(SqliteDatabasePath.TryGetDataSource("  ", out _));
        Assert.False(SqliteDatabasePath.TryGetDataSource("No Such Keyword=1", out _));

        Assert.Equal(@"Data Source=files\shop.db", SqliteDatabasePath.WithDataSource(null, @"files\shop.db"));
        Assert.Equal(@"Data Source=files\shop.db", SqliteDatabasePath.WithDataSource("not a connection string", @"files\shop.db"));

        var kept = new SqliteConnectionStringBuilder(SqliteDatabasePath.WithDataSource(@"Data Source=C:\old.db;Foreign Keys=True", @"C:\My Data\a;b.db"));
        Assert.Equal(@"C:\My Data\a;b.db", kept.DataSource);
        Assert.True(kept.ForeignKeys);
    }

    [Fact]
    public void Only_a_valid_relative_path_in_a_portable_copy_is_in_the_project()
    {
        Assert.True(SqliteDatabasePath.IsInProject(_box.Paths, @"Data Source=files\data\shop.db"));
        Assert.True(SqliteDatabasePath.IsInProject(_box.Paths, "Data Source=files/shop.db;Foreign Keys=True"));
        Assert.False(SqliteDatabasePath.IsInProject(_box.Paths, @"Data Source=files\..\shop.db"));
        Assert.False(SqliteDatabasePath.IsInProject(_box.Paths, @"Data Source=data\shop.db"));
        Assert.False(SqliteDatabasePath.IsInProject(_box.Paths, "Data Source=" + Path.Combine(_box.Files, "shop.db")));
        Assert.False(SqliteDatabasePath.IsInProject(_box.Paths, "Data Source=:memory:"));
        Assert.False(SqliteDatabasePath.IsInProject(_box.Paths, null));
        Assert.False(SqliteDatabasePath.IsInProject(AppPaths.ForTemp(), @"Data Source=files\data\shop.db"));
    }
}
