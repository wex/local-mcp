using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Files;

/// <summary>Persistence, validation and corrupt-file handling of the shared folders list.</summary>
public sealed class JsonSharedFoldersStoreTests : IDisposable
{
    private readonly FilesSandbox _box = new();

    private static CancellationToken Ct => FilesSandbox.Ct;

    public void Dispose() => _box.Dispose();

    [Fact]
    public async Task Missing_file_means_no_folders_and_is_not_created()
    {
        using var store = _box.NewStore();
        Assert.Empty(await store.ListAsync(Ct));
        Assert.False(File.Exists(_box.SettingsFile));
    }

    [Fact]
    public async Task Folders_round_trip_through_the_file_sorted_by_name()
    {
        var a = _box.MakeShare("a");
        var b = _box.MakeShare("b");
        SharedFolder exports, imports;
        using (var store = _box.NewStore())
        {
            exports = await FilesSandbox.ShareAsync(store, "exports", a, FolderAccess.ReadWrite);
            imports = await FilesSandbox.ShareAsync(store, "Imports", b);
        }

        using var reopened = _box.NewStore();
        var list = await reopened.ListAsync(Ct);
        Assert.Equal([exports, imports], list);

        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(_box.SettingsFile, Ct));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("folders").GetArrayLength());
        Assert.Equal("ReadWrite", doc.RootElement.GetProperty("folders")[0].GetProperty("access").GetString());

        // Atomic write: no temporary files left behind.
        Assert.Equal([_box.SettingsFile], Directory.GetFiles(_box.Paths.SettingsDirectory));
    }

    [Fact]
    public async Task Save_updates_by_id_and_raises_changed()
    {
        var path = _box.MakeShare("a");
        using var store = _box.NewStore();
        var changes = 0;
        store.Changed += (_, _) => changes++;

        var folder = await FilesSandbox.ShareAsync(store, "first", path);
        await store.SaveAsync(folder with { Name = "renamed", Access = FolderAccess.ReadWrite }, Ct);

        var saved = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(folder.Id, saved.Id);
        Assert.Equal("renamed", saved.Name);
        Assert.Equal(FolderAccess.ReadWrite, saved.Access);
        Assert.Equal(2, changes);

        await store.RemoveAsync(folder.Id, Ct);
        Assert.Empty(await store.ListAsync(Ct));
        Assert.Equal(3, changes);

        // Removing something unknown changes nothing.
        await store.RemoveAsync(Guid.NewGuid(), Ct);
        Assert.Equal(3, changes);
    }

    [Fact]
    public async Task Saved_path_is_normalised()
    {
        var path = _box.MakeShare("a");
        using var store = _box.NewStore();
        await FilesSandbox.ShareAsync(store, "a", path + Path.DirectorySeparatorChar + "." + Path.DirectorySeparatorChar);
        Assert.Equal(path, Assert.Single(await store.ListAsync(Ct)).Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task Invalid_names_fail_with_usage(string name)
    {
        var path = _box.MakeShare("a");
        using var store = _box.NewStore();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(new SharedFolder { Name = name, Path = path }, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("not a valid name", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(_box.SettingsFile));
    }

    [Fact]
    public async Task Duplicate_names_fail_case_insensitively()
    {
        using var store = _box.NewStore();
        await FilesSandbox.ShareAsync(store, "data", _box.MakeShare("a"));
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "DATA", _box.MakeShare("b")));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("already exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_access_and_empty_id_fail()
    {
        using var store = _box.NewStore();
        var path = _box.MakeShare("a");
        await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(new SharedFolder { Name = "a", Path = path, Access = (FolderAccess)7 }, Ct));
        await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(new SharedFolder { Id = Guid.Empty, Name = "a", Path = path }, Ct));
    }

    public static TheoryData<string, string> BadPaths => new()
    {
        { string.Empty, "Choose a folder" },
        { "relative\\folder", "not an absolute folder path" },
        { "..\\up", "not an absolute folder path" },
        { "\\\\?\\C:\\Windows", "device path" },
        { "\\\\.\\C:\\Windows", "device path" },
        { "//?/C:/Windows", "device path" },
        { "//./PhysicalDrive0", "device path" },
        { "\\??\\C:\\Windows", "device path" },
    };

    [Theory]
    [MemberData(nameof(BadPaths))]
    public async Task Bad_paths_fail_with_usage(string path, string expected)
    {
        using var store = _box.NewStore();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", path));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Drive_relative_and_stream_paths_fail_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Drive letters and streams are Windows paths.");
        using var store = _box.NewStore();
        var share = _box.MakeShare("a");
        await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", "C:folder"));
        await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", share + ":stream"));
        await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", share + "::$INDEX_ALLOCATION"));
    }

    [Fact]
    public async Task Missing_folder_and_file_fail()
    {
        using var store = _box.NewStore();
        var missing = Path.Combine(_box.Shares, "missing");
        Assert.Contains("does not exist", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", missing))).Message, StringComparison.Ordinal);

        var file = FilesSandbox.WriteFile(_box.Shares, "file.txt");
        Assert.Contains("does not exist", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "x", file))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Drive_roots_cannot_be_shared()
    {
        using var store = _box.NewStore();
        var root = Path.GetPathRoot(_box.Shares)!;
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "root", root));
        Assert.Contains("whole drive", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task System_and_profile_folders_cannot_be_shared()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows system folders.");
        using var store = _box.NewStore();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Contains("Windows folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "win", windows))).Message, StringComparison.Ordinal);
        Assert.Contains("Windows folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "sys", Path.Combine(windows, "System32")))).Message, StringComparison.Ordinal);
        Assert.Contains("is your user profile folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "me", profile))).Message, StringComparison.Ordinal);
        Assert.Contains("contains your user profile folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "users", Path.GetDirectoryName(profile)!))).Message, StringComparison.Ordinal);

        // The rules alone, with the app's folders on another drive.
        var rules = new SharedFolderRules(new AppPaths(@"Q:\local-mcp\settings", @"Q:\local-mcp\data"));
        Assert.Contains("is your user profile folder", rules.CheckLocation(FilesSandbox.Final(profile)), StringComparison.Ordinal);
        Assert.Contains("contains your user profile folder", rules.CheckLocation(FilesSandbox.Final(Path.GetDirectoryName(profile)!)), StringComparison.Ordinal);
        Assert.Null(rules.CheckLocation(FilesSandbox.Final(Path.GetTempPath())));
        Assert.Null(rules.CheckLocation(FilesSandbox.Final(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))));
        Assert.Contains("too broad", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "appdata", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)))).Message, StringComparison.Ordinal);
        Assert.Contains("too broad", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "pf", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))).Message, StringComparison.Ordinal);
        Assert.Contains("too broad", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "pd", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)))).Message, StringComparison.Ordinal);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task The_apps_own_folders_cannot_be_shared_nor_contained()
    {
        Directory.CreateDirectory(_box.Paths.SettingsDirectory);
        Directory.CreateDirectory(_box.Paths.DataDirectory);
        var inside = Directory.CreateDirectory(Path.Combine(_box.Paths.DataDirectory, "workspaces")).FullName;
        using var store = _box.NewStore();

        Assert.Contains("settings folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "s", _box.Paths.SettingsDirectory))).Message, StringComparison.Ordinal);
        Assert.Contains("data folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "d", inside))).Message, StringComparison.Ordinal);
        Assert.Contains("contains local-mcp's settings folder", (await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "r", _box.Root))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_to_a_forbidden_folder_is_refused_like_the_folder()
    {
        Directory.CreateDirectory(_box.Paths.SettingsDirectory);
        var link = Path.Combine(_box.Shares, "innocent");
        FilesSandbox.CreateJunction(link, _box.Paths.SettingsDirectory);
        using var store = _box.NewStore();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "innocent", link));
        Assert.Contains("settings folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_folder_cannot_be_shared_twice()
    {
        var path = _box.MakeShare("a");
        using var store = _box.NewStore();
        await FilesSandbox.ShareAsync(store, "one", path);
        // Spelled differently (case on Windows, a trailing separator) it is still the same folder.
        var spelled = (OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path) + Path.DirectorySeparatorChar;
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "two", spelled, FolderAccess.ReadWrite));
        Assert.Contains("already shared as 'one'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_only_folder_cannot_hide_inside_a_read_write_one()
    {
        var outer = _box.MakeShare("outer");
        var inner = Directory.CreateDirectory(Path.Combine(outer, "inner")).FullName;

        using (var store = _box.NewStore())
        {
            await FilesSandbox.ShareAsync(store, "outer", outer, FolderAccess.ReadWrite);
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "inner", inner));
            Assert.Contains("inside the read-write shared folder 'outer'", ex.Message, StringComparison.Ordinal);

            // Read-write inside read-write, and read-write inside read-only, are fine.
            await FilesSandbox.ShareAsync(store, "inner", inner, FolderAccess.ReadWrite);
        }

        File.Delete(_box.SettingsFile);
        using (var store = _box.NewStore())
        {
            await FilesSandbox.ShareAsync(store, "inner", inner);
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "outer", outer, FolderAccess.ReadWrite));
            Assert.Contains("read-only shared folder 'inner' is inside this folder", ex.Message, StringComparison.Ordinal);

            await FilesSandbox.ShareAsync(store, "outer", outer);
            Assert.Equal(2, (await store.ListAsync(Ct)).Count);
        }
    }

    [Fact]
    public async Task Concurrent_saves_are_all_kept()
    {
        using var store = _box.NewStore();
        var tasks = Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => FilesSandbox.ShareAsync(store, $"f{i:00}", _box.MakeShare($"f{i:00}")), Ct))
            .ToArray();
        await Task.WhenAll(tasks);

        using var reopened = _box.NewStore();
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"f{i:00}"), (await reopened.ListAsync(Ct)).Select(f => f.Name));
    }

    public static TheoryData<string, string> CorruptFiles => new()
    {
        { "{ not json", "not valid JSON" },
        { "null", "empty" },
        { "{}", "no schemaVersion" },
        { "{\"schemaVersion\": 99, \"folders\": []}", "newer version" },
        { "{\"schemaVersion\": 1, \"folders\": [null]}", "folder 1 is null" },
        { "{\"schemaVersion\": 1, \"folders\": [{\"name\": \"a\", \"path\": \"/x\", \"access\": \"ReadOnly\"}]}", "has no 'id'" },
        { "{\"schemaVersion\": 1, \"folders\": [{\"id\": \"7d7c1a3e-0f53-4bb8-9c43-0d3a3f1e2b11\", \"name\": \"..\", \"path\": \"/x\", \"access\": \"ReadOnly\"}]}", "invalid name" },
        { "{\"schemaVersion\": 1, \"folders\": [{\"id\": \"7d7c1a3e-0f53-4bb8-9c43-0d3a3f1e2b11\", \"name\": \"a\", \"path\": \"relative\", \"access\": \"ReadOnly\"}]}", "invalid path" },
        { "{\"schemaVersion\": 1, \"folders\": [{\"id\": \"7d7c1a3e-0f53-4bb8-9c43-0d3a3f1e2b11\", \"name\": \"a\", \"path\": \"/x\", \"access\": \"Admin\"}]}", "not valid JSON" },
        { "{\"schemaVersion\": 1, \"folders\": [{\"id\": \"7d7c1a3e-0f53-4bb8-9c43-0d3a3f1e2b11\", \"name\": \"a\", \"path\": \"/x\", \"access\": 5}]}", "unknown access" },
    };

    [Theory]
    [MemberData(nameof(CorruptFiles))]
    public async Task A_corrupt_file_is_never_overwritten(string content, string expected)
    {
        Directory.CreateDirectory(_box.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(_box.SettingsFile, content, Ct);
        var path = _box.MakeShare("a");
        using var store = _box.NewStore();

        var list = await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));
        Assert.Equal(ErrorCode.Internal, list.Code);
        Assert.Contains(expected, list.Message, StringComparison.Ordinal);
        Assert.Contains(_box.SettingsFile, list.Message, StringComparison.Ordinal);

        var save = await Assert.ThrowsAsync<LocalMcpException>(() => FilesSandbox.ShareAsync(store, "a", path));
        Assert.Equal(ErrorCode.Internal, save.Code);
        await Assert.ThrowsAsync<LocalMcpException>(() => store.RemoveAsync(Guid.NewGuid(), Ct));
        Assert.Equal(content, await File.ReadAllTextAsync(_box.SettingsFile, Ct));

        // The agent gets USAGE and nothing about where the settings live.
        var resolve = await Assert.ThrowsAsync<LocalMcpException>(() => store.ResolveAsync("a/x.csv", FileIntent.Read, false, Ct));
        Assert.Equal(ErrorCode.Usage, resolve.Code);
        Assert.DoesNotContain(_box.Root, resolve.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(JsonSharedFolders.FileName, resolve.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Duplicates_in_the_file_make_it_unusable()
    {
        Directory.CreateDirectory(_box.Paths.SettingsDirectory);
        var path = JsonSerializer.Serialize(_box.MakeShare("a"));
        var id = Guid.NewGuid();
        var sameId = $"{{\"schemaVersion\":1,\"folders\":[{{\"id\":\"{id}\",\"name\":\"a\",\"path\":{path},\"access\":\"ReadOnly\"}},{{\"id\":\"{id}\",\"name\":\"b\",\"path\":{path},\"access\":\"ReadOnly\"}}]}}";
        await File.WriteAllTextAsync(_box.SettingsFile, sameId, Ct);
        using (var store = _box.NewStore())
        {
            Assert.Contains("same id", (await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct))).Message, StringComparison.Ordinal);
        }

        var sameName = $"{{\"schemaVersion\":1,\"folders\":[{{\"id\":\"{Guid.NewGuid()}\",\"name\":\"a\",\"path\":{path},\"access\":\"ReadOnly\"}},{{\"id\":\"{Guid.NewGuid()}\",\"name\":\"A\",\"path\":{path},\"access\":\"ReadOnly\"}}]}}";
        await File.WriteAllTextAsync(_box.SettingsFile, sameName, Ct);
        using (var store = _box.NewStore())
        {
            Assert.Contains("same name", (await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct))).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_fixed_file_is_read_on_the_next_call()
    {
        Directory.CreateDirectory(_box.Paths.SettingsDirectory);
        await File.WriteAllTextAsync(_box.SettingsFile, "{ broken", Ct);
        using var store = _box.NewStore();
        await Assert.ThrowsAsync<LocalMcpException>(() => store.ListAsync(Ct));

        await File.WriteAllTextAsync(_box.SettingsFile, "{\"schemaVersion\":1,\"folders\":[]}", Ct);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public void Module_registers_the_store_as_a_singleton()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_box.Paths);
        services.AddServiceModules(typeof(JsonSharedFolders).Assembly);
        using var provider = services.BuildServiceProvider();

        var folders = provider.GetRequiredService<ISharedFolders>();
        Assert.IsType<JsonSharedFolders>(folders);
        Assert.Same(folders, provider.GetRequiredService<ISharedFolders>());
    }
}
