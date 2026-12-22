using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Files;

/// <summary>
/// Shared folders stored relative to a portable project (PLAN 7j, "Project files"): they work,
/// they follow the project when its folder moves, and nothing but <c>project\files</c> can be
/// shared from the project folder.
/// </summary>
public sealed class ProjectFilesTests : IDisposable
{
    private readonly PortableSandbox _box = new();

    private static CancellationToken Ct => FilesSandbox.Ct;

    public void Dispose() => _box.Dispose();

    private async Task<LocalMcpException> Refused(Func<Task> call, string? expected = null)
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(call);
        Assert.Equal(ErrorCode.Usage, ex.Code);

        // SPEC 8.3: a message never tells where the project is.
        Assert.DoesNotContain(_box.Base, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("outside secret", ex.Message, StringComparison.Ordinal);
        if (expected is not null)
        {
            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        return ex;
    }

    private Task<LocalMcpException> SaveRefused(JsonSharedFolders store, string path, string? expected = null, FolderAccess access = FolderAccess.ReadOnly) =>
        Refused(() => store.SaveAsync(new SharedFolder { Name = "x" + Guid.NewGuid().ToString("N")[..8], Path = path, Access = access }, Ct), expected);

    // ---- A relative folder works ---------------------------------------------------------------

    [Fact]
    public async Task The_files_folder_and_its_subfolders_are_shared_by_relative_paths()
    {
        var data = _box.MakeFolder("data");
        FilesSandbox.WriteFile(data, "orders.csv");
        FilesSandbox.WriteFile(_box.Files, "readme.txt", "hello");
        using var store = _box.NewStore();

        await FilesSandbox.ShareAsync(store, "all", "files");
        await FilesSandbox.ShareAsync(store, "data", "files/data", FolderAccess.ReadWrite);

        // Stored and listed as written in the project, with one spelling.
        var list = await store.ListAsync(Ct);
        Assert.Equal(["files", @"files\data"], list.Select(f => f.Path));
        using (var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(store.FilePath, Ct)))
        {
            Assert.Equal(["files", @"files\data"], doc.RootElement.GetProperty("folders").EnumerateArray().Select(f => f.GetProperty("path").GetString()));
        }

        var read = await store.ResolveAsync("all/data/orders.csv", FileIntent.Read, false, Ct);
        Assert.Equal(FilesSandbox.Final(Path.Combine(data, "orders.csv")), read.FullPath);

        // Callers get the folder's full path of this moment, not the stored text.
        Assert.Equal("all", read.Folder.Name);
        Assert.Equal(FilesSandbox.Final(_box.Files), read.Folder.Path);

        var write = await store.ResolveAsync("data/new.csv", FileIntent.Write, false, Ct);
        Assert.Equal(Path.Join(FilesSandbox.Final(data), "new.csv"), write.FullPath);
        Assert.Equal(FilesSandbox.Final(data), write.Folder.Path);

        var listing = await store.ListFilesAsync("all", 100, Ct);
        Assert.Equal(["data", "readme.txt"], listing.Entries.Select(e => e.Name));
        await Refused(() => store.ResolveAsync("all/new.csv", FileIntent.Write, false, Ct), "read-only");
    }

    [Theory]
    [InlineData("files", "files")]
    [InlineData("FILES", "files")]
    [InlineData(" files/Data ", @"files\Data")]
    [InlineData(@"Files\Data\2026", @"files\Data\2026")]
    public async Task A_relative_path_is_stored_in_one_form(string given, string stored)
    {
        _box.MakeFolder(Path.Combine("Data", "2026"));
        using var store = _box.NewStore();

        await FilesSandbox.ShareAsync(store, "x", given);

        Assert.Equal(stored, Assert.Single(await store.ListAsync(Ct)).Path);
    }

    [Fact]
    public async Task A_relative_folder_follows_the_project_to_another_root()
    {
        var data = _box.MakeFolder("data");
        FilesSandbox.WriteFile(data, "orders.csv", "a\n1\n");
        Directory.CreateDirectory(Path.Combine(data, "out"));
        SharedFolder shared;
        using (var store = _box.NewStore())
        {
            shared = await FilesSandbox.ShareAsync(store, "data", @"files\data", FolderAccess.ReadWrite);
            Assert.StartsWith(Path.Combine(_box.Base, "copy-a"), (await store.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct)).FullPath, StringComparison.OrdinalIgnoreCase);
        }

        var moved = _box.MoveTo("copy b");
        Assert.False(Directory.Exists(Path.Combine(_box.Base, "copy-a")));

        using var reopened = new JsonSharedFolders(moved);
        Assert.Equal([shared], await reopened.ListAsync(Ct));

        var read = await reopened.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct);
        Assert.Equal(FilesSandbox.Final(Path.Combine(moved.ProjectFilesDirectory!, "data", "orders.csv")), read.FullPath);
        Assert.Equal("a\n1\n", await File.ReadAllTextAsync(read.FullPath, Ct));

        var write = await reopened.ResolveAsync("data/out/result.csv", FileIntent.Write, false, Ct);
        Assert.StartsWith(FilesSandbox.Final(moved.ProjectFilesDirectory!), write.FullPath, StringComparison.Ordinal);
        Assert.Single((await reopened.ListFilesAsync("data", 10, Ct)).Entries, e => e.Name == "orders.csv");

        // And a new share is still made relative to where the project is now.
        await reopened.SaveAsync(shared with { Access = FolderAccess.ReadOnly }, Ct);
        await Refused(() => reopened.ResolveAsync("data/out/result.csv", FileIntent.Write, false, Ct), "read-only");
    }

    [Fact]
    public async Task A_copy_of_the_project_content_under_another_root_works_too()
    {
        FilesSandbox.WriteFile(_box.MakeFolder("data"), "orders.csv");
        using (var store = _box.NewStore())
        {
            await FilesSandbox.ShareAsync(store, "data", @"files\data");
        }

        // What unpacking a zip of the folder does: new files in a new place, the old ones stay.
        var copy = AppPaths.ForPortable(Path.Combine(_box.Base, "copy-c"), "machine-c");
        CopyDirectory(_box.Project, copy.ProjectDirectory!);

        using var original = _box.NewStore();
        using var copied = new JsonSharedFolders(copy);
        var a = await original.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct);
        var c = await copied.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct);

        Assert.NotEqual(a.FullPath, c.FullPath);
        Assert.Equal(FilesSandbox.Final(Path.Combine(copy.ProjectFilesDirectory!, "data", "orders.csv")), c.FullPath);
    }

    [Fact]
    public async Task A_hand_written_file_may_use_either_slash()
    {
        _box.MakeFolder("data");
        var json = """
            { "schemaVersion": 1, "folders": [
              { "id": "5f0c6b0e-63a5-4b53-9c4b-6f4b3e0a7d11", "name": "data", "path": "Files/data", "access": "ReadOnly" } ] }
            """;
        await File.WriteAllTextAsync(Path.Combine(_box.Paths.SettingsDirectory, JsonSharedFolders.FileName), json, Ct);
        using var store = _box.NewStore();

        Assert.Equal(@"files\data", Assert.Single(await store.ListAsync(Ct)).Path);
    }

    // ---- Nothing escapes files\ -----------------------------------------------------------------

    [Theory]
    [InlineData(@"files\..")]
    [InlineData(@"files\..\settings")]
    [InlineData(@"files\data\..\..\machine")]
    [InlineData(@"files\.")]
    [InlineData(@"files\\data")]
    [InlineData(@"files\data.")]
    [InlineData(@"files\data::$DATA")]
    [InlineData(@"files\C:")]
    public async Task A_relative_path_that_is_not_plainly_inside_files_is_refused(string path)
    {
        _box.MakeFolder("data");
        using var store = _box.NewStore();

        await SaveRefused(store, path, "is not a valid path in the project's files folder");
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("machine")]
    [InlineData(@"machine\machine-a")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"..\project\files")]
    [InlineData("filesystem")]
    [InlineData(@"data\files")]
    public async Task Other_relative_paths_are_not_folder_paths_at_all(string path)
    {
        Directory.CreateDirectory(Path.Combine(_box.Project, "filesystem"));
        using var store = _box.NewStore();

        await SaveRefused(store, path, "is not an absolute folder path");
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task The_rest_of_the_project_folder_cannot_be_shared()
    {
        Directory.CreateDirectory(Path.Combine(_box.Project, "workspaces-saved"));
        Directory.CreateDirectory(Path.Combine(_box.Project, "python"));
        using var store = _box.NewStore();

        await SaveRefused(store, _box.Project, "this project's own folder");
        await SaveRefused(store, _box.Paths.SettingsDirectory, "this project's own folder");
        await SaveRefused(store, Path.Combine(_box.Project, "machine"), "this project's own folder");
        await SaveRefused(store, _box.Paths.MachineDirectory, "this project's own folder");
        await SaveRefused(store, Path.Combine(_box.Project, "workspaces-saved"), "this project's own folder");
        await SaveRefused(store, Path.Combine(_box.Project, "python"), "this project's own folder", FolderAccess.ReadWrite);

        // Nor a folder that contains the project.
        await SaveRefused(store, _box.Paths.PortableRoot!, "contains this project's own folder");
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task The_program_folder_of_a_portable_copy_cannot_be_shared()
    {
        var program = Path.Combine(_box.Paths.PortableRoot!, "current");
        Directory.CreateDirectory(Path.Combine(program, "runtimes"));
        using var store = _box.NewStore();

        await SaveRefused(store, program, "local-mcp's program folder");
        await SaveRefused(store, program, "local-mcp's program folder", FolderAccess.ReadWrite);
        await SaveRefused(store, Path.Combine(program, "runtimes"), "local-mcp's program folder", FolderAccess.ReadWrite);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task An_absolute_path_into_the_files_folder_is_refused_with_the_relative_form()
    {
        var data = _box.MakeFolder(Path.Combine("data", "2026"));
        using var store = _box.NewStore();

        await SaveRefused(store, _box.Files, "'files'");
        await SaveRefused(store, data, @"'files\data\2026'");
        if (OperatingSystem.IsWindows())
        {
            // Another case names the same folder only on a file system that ignores case.
            await SaveRefused(store, data.ToUpperInvariant(), @"'files\data\2026'");
        }

        // Also when a link somewhere else leads there: the final place decides.
        var link = Path.Combine(_box.Outside, "to-data");
        FilesSandbox.CreateJunction(link, data);
        await SaveRefused(store, link, @"'files\data\2026'");
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task A_junction_inside_files_that_leads_outside_cannot_be_shared_or_read_through()
    {
        FilesSandbox.WriteFile(_box.Files, "readme.txt");
        FilesSandbox.CreateJunction(Path.Combine(_box.Files, "link"), _box.Outside);
        using var store = _box.NewStore();

        await SaveRefused(store, @"files\link", "leads outside the project's files folder");

        await FilesSandbox.ShareAsync(store, "all", "files", FolderAccess.ReadWrite);
        await Refused(() => store.ResolveAsync("all/link/secret.txt", FileIntent.Read, false, Ct), "leads outside");
        await Refused(() => store.ResolveAsync("all/link/new.csv", FileIntent.Write, false, Ct), "leads outside");
        Assert.Equal(["readme.txt"], (await store.ListFilesAsync("all", 10, Ct)).Entries.Select(e => e.Name));
        Assert.False(File.Exists(Path.Combine(_box.Outside, "new.csv")));
    }

    [Fact]
    public async Task A_symlink_inside_files_that_leads_outside_cannot_be_shared_or_read_through()
    {
        FilesSandbox.CreateSymlink(Path.Combine(_box.Files, "dir"), _box.Outside, directory: true);
        FilesSandbox.CreateSymlink(Path.Combine(_box.Files, "secret.txt"), Path.Combine(_box.Outside, "secret.txt"), directory: false);
        using var store = _box.NewStore();

        await SaveRefused(store, @"files\dir", "leads outside the project's files folder");

        await FilesSandbox.ShareAsync(store, "all", "files");
        await Refused(() => store.ResolveAsync("all/dir/secret.txt", FileIntent.Read, false, Ct), "leads outside");
        await Refused(() => store.ResolveAsync("all/secret.txt", FileIntent.Read, false, Ct), "leads outside");
        Assert.Empty((await store.ListFilesAsync("all", 10, Ct)).Entries);
    }

    [Fact]
    public async Task A_link_from_files_into_the_rest_of_the_project_is_outside_too()
    {
        File.WriteAllText(Path.Combine(_box.Paths.SettingsDirectory, "profiles.json"), "{}");
        FilesSandbox.CreateJunction(Path.Combine(_box.Files, "cfg"), _box.Paths.SettingsDirectory);
        using var store = _box.NewStore();

        await SaveRefused(store, @"files\cfg", "leads outside the project's files folder");
        await FilesSandbox.ShareAsync(store, "all", "files");
        await Refused(() => store.ResolveAsync("all/cfg/profiles.json", FileIntent.Read, false, Ct), "leads outside");
    }

    [Fact]
    public async Task A_files_folder_that_is_itself_a_link_is_not_the_files_folder()
    {
        Directory.Delete(_box.Files);
        FilesSandbox.CreateJunction(_box.Files, _box.Outside);
        using var store = _box.NewStore();

        await SaveRefused(store, "files", "leads outside the project's files folder");
    }

    [Fact]
    public async Task A_shared_subfolder_swapped_for_a_link_stops_working()
    {
        var data = _box.MakeFolder("data");
        FilesSandbox.WriteFile(data, "orders.csv");
        using var store = _box.NewStore();
        await FilesSandbox.ShareAsync(store, "data", @"files\data");
        await store.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct);

        Directory.Delete(data, recursive: true);
        FilesSandbox.CreateJunction(data, _box.Outside);

        await Refused(() => store.ResolveAsync("data/secret.txt", FileIntent.Read, false, Ct), "may not be shared");
        await Refused(() => store.ListFilesAsync("data", 10, Ct), "may not be shared");
    }

    [Fact]
    public async Task A_missing_relative_folder_is_reported_by_its_relative_path()
    {
        using var store = _box.NewStore();

        await SaveRefused(store, @"files\nothing", @"The folder 'files\nothing' does not exist");

        var data = _box.MakeFolder("data");
        await FilesSandbox.ShareAsync(store, "data", @"files\data");
        Directory.Delete(data);
        await Refused(() => store.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct), "not available right now");
    }

    // ---- The other rules apply to the resolved paths --------------------------------------------

    [Fact]
    public async Task Overlap_rules_see_relative_and_absolute_folders_alike()
    {
        _box.MakeFolder(Path.Combine("data", "in"));
        using var store = _box.NewStore();
        await FilesSandbox.ShareAsync(store, "all", "files", FolderAccess.ReadWrite);

        await SaveRefused(store, @"files\data", "inside the read-write shared folder 'all'");
        await SaveRefused(store, "FILES", "already shared as 'all'", FolderAccess.ReadWrite);

        var all = (await store.ListAsync(Ct)).Single(f => f.Name == "all");
        await store.RemoveAsync(all.Id, Ct);
        await FilesSandbox.ShareAsync(store, "in", @"files\data\in");
        await SaveRefused(store, "files", "The read-only shared folder 'in' is inside this folder", FolderAccess.ReadWrite);

        // A folder outside the project is shared by its absolute path, as in an installed copy.
        var outside = await FilesSandbox.ShareAsync(store, "outside", _box.Outside);
        Assert.Equal(_box.Outside, outside.Path);
        var secret = await store.ResolveAsync("outside/secret.txt", FileIntent.Read, false, Ct);
        Assert.Equal(_box.Outside, secret.Folder.Path);
    }

    // ---- An installed copy -----------------------------------------------------------------------

    [Theory]
    [InlineData("files")]
    [InlineData(@"files\data")]
    [InlineData("files/data")]
    public async Task An_installed_copy_refuses_relative_paths_as_before(string path)
    {
        using var box = new FilesSandbox();
        Directory.CreateDirectory(Path.Combine(box.Paths.DataDirectory, "files", "data"));
        using var store = box.NewStore();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", path));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal($"'{path}' is not an absolute folder path. Use a full path such as C:\\Data\\Exports.", ex.Message);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task An_installed_copy_does_not_read_a_file_with_a_relative_path()
    {
        using var box = new FilesSandbox();
        Directory.CreateDirectory(box.Paths.SettingsDirectory);
        var json = """
            { "schemaVersion": 1, "folders": [
              { "id": "5f0c6b0e-63a5-4b53-9c4b-6f4b3e0a7d11", "name": "data", "path": "files\\data", "access": "ReadOnly" } ] }
            """;
        await File.WriteAllTextAsync(box.SettingsFile, json, Ct);
        using var store = box.NewStore();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("folder 1 has an invalid path", ex.Message, StringComparison.Ordinal);

        var resolve = await Assert.ThrowsAsync<LocalMcpException>(() => store.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct));
        Assert.Equal(ErrorCode.Usage, resolve.Code);
        Assert.Equal(json, await File.ReadAllTextAsync(box.SettingsFile, Ct));
    }

    [Fact]
    public void The_location_rule_of_an_installed_copy_knows_no_project()
    {
        using var box = new FilesSandbox();
        var rules = new SharedFolderRules(box.Paths);
        var folder = FilesSandbox.Final(box.MakeShare("files"));

        Assert.Null(rules.CheckLocation(folder));
        Assert.False(rules.TryGetFullPath("files", out _));
        Assert.True(rules.TryGetFullPath(folder, out var full));
        Assert.Equal(folder, full);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}
