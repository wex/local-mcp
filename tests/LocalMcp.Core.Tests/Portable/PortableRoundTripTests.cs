using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Files;
using LocalMcp.Core.Portable.FirstUse;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tests.Data;
using LocalMcp.Core.Tests.Portable.Export;
using LocalMcp.Testing;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Tests.Portable;

/// <summary>
/// A portable copy from end to end (PLAN 7j): what the Sharing page's export writes is what
/// the receiving computer's own stores read. The export, the project-relative paths and the
/// first-use summary were built apart, each against the others' file formats; this is where
/// they meet.
/// </summary>
public sealed class PortableRoundTripTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => SqliteConnection.ClearAllPools();

    private static void CreateDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE notes (text TEXT); INSERT INTO notes VALUES ('from the copy')";
        command.ExecuteNonQuery();
    }

    private static async Task<string?> ReadNoteAsync(Profile profile, AppPaths paths)
    {
        using var pause = new PauseState();
        // A copy that waits for review has its profiles off for agents; the path is what is tested here.
        var runner = new QueryRunner(new InMemoryProfileStore(profile with { EnabledForAgents = true }), new InMemorySecretStore(), [new SqliteDriver(paths)], new FakeSqlPreparer(), pause, TimeProvider.System);
        var result = await runner.QueryAsync(new StatementRequest(profile.Name, "SELECT text FROM notes", []), Ct);
        return result.Rows[0]["text"]?.GetValue<string>();
    }

    [Theory]
    [InlineData(PortableStartState.ReadyToUse)]
    [InlineData(PortableStartState.NeedsReview)]
    public async Task A_copy_is_read_by_the_stores_of_the_computer_that_receives_it(PortableStartState state)
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadWrite, ("readme.txt", "hello"));
        CreateDatabase(Path.Combine(docs, "sales.db"));
        await source.Profiles.SaveAsync(TestProfiles.Sqlite("shop") with { ConnectionString = "Data Source=" + Path.Combine(docs, "sales.db") }, Ct);
        await source.ExportAsync(new PortableCopyRequest { ProjectName = "Sales project", StartState = state, Profiles = ["shop"], SharedFolders = ["docs"] });

        var copy = source.Unpack(source.Zip());

        // The shared folder: stored relative to the project, read and resolved by the real store.
        using var folders = new JsonSharedFolders(copy.Paths);
        var folder = Assert.Single(await folders.ListAsync(Ct));
        Assert.Equal(("docs", @"files\docs", FolderAccess.ReadWrite), (folder.Name, folder.Path, folder.Access));
        var readme = await folders.ResolveAsync("docs/readme.txt", FileIntent.Read, false, Ct);
        Assert.Equal("hello", File.ReadAllText(readme.FullPath));
        Assert.Contains(Path.GetFileName(copy.Folder), readme.FullPath, StringComparison.OrdinalIgnoreCase);

        // The SQLite profile: its database came along in the folder, and the driver opens it there.
        var profile = Assert.Single(await copy.Profiles.ListAsync(Ct));
        Assert.Equal(state == PortableStartState.ReadyToUse, profile.EnabledForAgents);
        Assert.True(SqliteDatabasePath.TryGetDataSource(profile.ConnectionString, out var dataSource));
        Assert.Equal(@"files\docs\sales.db", dataSource);
        Assert.True(SqliteDatabasePath.IsInProject(copy.Paths, profile.ConnectionString));
        Assert.Equal("from the copy", await ReadNoteAsync(profile, copy.Paths));

        // First use on this computer: nothing in the copy points outside it.
        var firstUse = new FirstUseService(copy.Paths, copy.Project, copy.Profiles, copy.Apis, copy.Scripts, folders, copy.Python, copy.Saved, TimeProvider.System);
        var summary = await firstUse.GetPendingAsync(Ct);
        Assert.NotNull(summary);
        Assert.Equal("Sales project", summary.ProjectName);
        Assert.Equal((1, 1), (summary.Profiles, summary.SharedFolders));
        Assert.Empty(summary.AbsoluteFolders);
        Assert.Empty(summary.AbsoluteSqliteProfiles);
        Assert.Equal(0, summary.SecretsToEnter);
        Assert.False(Directory.Exists(copy.Paths.MachineDirectory));

        await firstUse.UseAsIsAsync(Ct);

        Assert.Null(await firstUse.GetPendingAsync(Ct));
        Assert.True(File.Exists(Path.Combine(copy.Paths.MachineDirectory, PortableLayout.FirstUseFile)));
        Assert.Equal(@"files\docs", Assert.Single(await folders.ListAsync(Ct)).Path);
        var kept = Assert.Single(await copy.Profiles.ListAsync(Ct));
        Assert.Equal(profile.ConnectionString, kept.ConnectionString);
        Assert.Equal("from the copy", await ReadNoteAsync(kept, copy.Paths));
    }

    [Fact]
    public async Task A_copy_made_by_a_portable_copy_opens_the_same_way()
    {
        // The sender's own copy is portable too: its folder and database are already relative.
        await using var source = new PortableCopyFixture(portable: true);
        var data = Directory.CreateDirectory(Path.Combine(source.Paths.ProjectFilesDirectory!, "data")).FullName;
        File.WriteAllText(Path.Combine(data, "readme.txt"), "hello");
        CreateDatabase(Path.Combine(data, "sales.db"));
        await source.SharedFolders.SaveAsync(new SharedFolder { Name = "data", Path = @"files\data", Access = FolderAccess.ReadOnly }, Ct);
        await source.Profiles.SaveAsync(TestProfiles.Sqlite("shop") with { ConnectionString = @"Data Source=files\data\sales.db" }, Ct);
        await source.ExportAsync(new PortableCopyRequest { ProjectName = "Sales project", StartState = PortableStartState.ReadyToUse, Profiles = ["shop"], SharedFolders = ["data"] });

        var copy = source.Unpack(source.Zip());

        using var folders = new JsonSharedFolders(copy.Paths);
        var folder = Assert.Single(await folders.ListAsync(Ct));
        Assert.Equal(("data", @"files\data", FolderAccess.ReadOnly), (folder.Name, folder.Path, folder.Access));
        var readme = await folders.ResolveAsync("data/readme.txt", FileIntent.Read, false, Ct);
        Assert.Equal("hello", File.ReadAllText(readme.FullPath));
        Assert.Contains(Path.GetFileName(copy.Folder), readme.FullPath, StringComparison.OrdinalIgnoreCase);
        var profile = Assert.Single(await copy.Profiles.ListAsync(Ct));
        Assert.True(SqliteDatabasePath.IsInProject(copy.Paths, profile.ConnectionString));
        Assert.Equal("from the copy", await ReadNoteAsync(profile, copy.Paths));

        // Nothing of the sender's machine folder or lock came along.
        Assert.False(Directory.Exists(Path.Combine(copy.Paths.ProjectDirectory!, PortableLayout.MachineFolder)));
        Assert.False(File.Exists(Path.Combine(copy.Paths.ProjectDirectory!, PortableLayout.LockFile)));
    }
}
