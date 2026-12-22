using System.IO.Compression;
using System.Text.Json;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Portable.Export;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Portable.Export;

/// <summary>
/// One user's copy of the app for portable copy tests (WP 12E): the real stores, a real
/// workspace manager and a made-up program folder with Velopack's stub and <c>Update.exe</c>
/// next to it, as in an installed copy; or, with <c>portable</c>, a portable copy's own layout.
/// </summary>
internal sealed class PortableCopyFixture : IAsyncDisposable
{
    public const string MachineId = "0123456789abcdef";

    private readonly PauseState _pause = new();
    private readonly List<IDisposable> _opened = [];

    public PortableCopyFixture(bool portable = false, bool withProgram = true, ISharedFolders? folders = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
        if (portable)
        {
            AppRoot = Path.Combine(Root, "my project");
            Paths = AppPaths.ForPortable(AppRoot, MachineId);
            Directory.CreateDirectory(Paths.ProjectDirectory!);
            File.WriteAllText(Paths.ProjectFilePath!, "{}");
        }
        else
        {
            AppRoot = Path.Combine(Root, "app");
            Paths = new AppPaths(Path.Combine(Root, "settings"), Path.Combine(Root, "data"));
        }

        ProgramDirectory = Path.Combine(AppRoot, PortableLayout.ProgramFolder);
        Directory.CreateDirectory(Paths.SettingsDirectory);
        Directory.CreateDirectory(Paths.DataDirectory);
        Directory.CreateDirectory(Out);
        if (withProgram)
        {
            WriteProgram();
        }
        else
        {
            // A development build: the program's folder with nothing of Velopack's next to it.
            Write(Path.Combine(ProgramDirectory, "LocalMcp.exe"), 100);
        }

        Profiles = new JsonProfileStore(Paths);
        Apis = new JsonApiSourceStore(Paths, Profiles);
        Scripts = new JsonScriptLibrary(Paths, TimeProvider.System);
        SharedFolders = new JsonSharedFolders(Paths);
        Folders = folders ?? SharedFolders;
        WorkspaceSettings = new InMemoryWorkspaceSettings();
        Manager = new WorkspaceManager(Paths, WorkspaceSettings, WorkspaceEngineSettings.Default, new SqlPreparer(), _pause, TimeProvider.System);
        Exporter = new PortableCopyExporter(
            Paths,
            Profiles,
            Apis,
            Scripts,
            Folders,
            Manager,
            WorkspaceSettings,
            WorkspaceSettingsRules.ForThisMachine(),
            Python,
            new RunningProgramSource(Paths, ProgramDirectory),
            TimeProvider.System);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Everything of this fixture is under it.</summary>
    public string Root { get; }

    /// <summary>The folder that holds the stub, <c>Update.exe</c> and <c>current\</c>.</summary>
    public string AppRoot { get; }

    public string ProgramDirectory { get; }

    public AppPaths Paths { get; }

    public JsonProfileStore Profiles { get; }

    public JsonApiSourceStore Apis { get; }

    public JsonScriptLibrary Scripts { get; }

    /// <summary>The real shared folder store of this copy.</summary>
    public JsonSharedFolders SharedFolders { get; }

    /// <summary>The shared folders the exporter reads: <see cref="SharedFolders"/> unless the test gave its own.</summary>
    public ISharedFolders Folders { get; }

    public InMemoryWorkspaceSettings WorkspaceSettings { get; }

    public InMemoryPythonSettings Python { get; } = new();

    public WorkspaceManager Manager { get; }

    public PortableCopyExporter Exporter { get; }

    /// <summary>Where the tests save copies: outside the app's folders and the shared folders.</summary>
    public string Out => Path.Combine(Root, "out");

    public string PythonRoot => Path.Combine(Paths.DataDirectory, "python");

    public string Zip(string name = "copy.zip") => Path.Combine(Out, name);

    /// <summary>The program's files, by their path in a copy.</summary>
    public Dictionary<string, byte[]> ProgramFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>A relative path written with backslashes, with this system's separator (Core's tests also run on Linux).</summary>
    public static string Native(string relative) => relative.Replace('\\', Path.DirectorySeparatorChar);

    public static string Write(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var content = new byte[bytes];
        Random.Shared.NextBytes(content);
        File.WriteAllBytes(path, content);
        return path;
    }

    public static string WriteText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>A folder under <c>shares\</c> with <paramref name="files"/>, shared through the real store.</summary>
    public async Task<string> ShareAsync(string name, FolderAccess access = FolderAccess.ReadOnly, params (string Relative, string Text)[] files)
    {
        var path = Directory.CreateDirectory(Path.Combine(Root, "shares", name + "-folder")).FullName;
        foreach (var (relative, text) in files)
        {
            WriteText(Path.Combine(path, Native(relative)), text);
        }

        await SharedFolders.SaveAsync(new SharedFolder { Name = name, Path = path, Access = access }, Ct);
        return path;
    }

    /// <summary>A saved workspace with one table whose rows came from <paramref name="source"/>.</summary>
    public async Task SaveWorkspaceAsync(string name, SourceProfile source, int rows = 5)
    {
        var session = "session-" + name;
        var workspace = await Manager.GetAsync(session, Ct);
        var writer = await workspace.CreateTableAsync("orders", [new WorkspaceColumn("id", "BIGINT"), new WorkspaceColumn("amount", "DECIMAL(18,4)")], true, source, Ct);
        await using (writer)
        {
            for (var i = 0; i < rows; i++)
            {
                writer.AppendRow([(long)i, 10.5m + i]);
            }

            await writer.CompleteAsync(Ct);
        }

        await Manager.SaveAsync(session, SavedWorkspaceLocation.Saved(name), false, Ct);
        await Manager.CloseAsync(session);
    }

    /// <summary>What uv and CPython leave under <c>python\</c>, with a script environment and a run folder that never travel.</summary>
    public void InstallPython()
    {
        WriteText(Path.Combine(PythonRoot, "install.json"), """{"uv":"0.13.14","python":"3.14.10"}""");
        Write(Path.Combine(PythonRoot, "uv", "uv.exe"), 2000);
        Write(Path.Combine(PythonRoot, "cpython", "cpython-3.14.10-windows-x86_64-none", "python.exe"), 3000);
        WriteText(Path.Combine(PythonRoot, "cpython", "cpython-3.14.10-windows-x86_64-none", "Lib", "os.py"), "# os");
        WriteText(Path.Combine(PythonRoot, "cache", "archive-v0", "abc123", "six.py"), "# six");
        WriteText(Path.Combine(PythonRoot, "cache", "environments-v2", "script-0123", "pyvenv.cfg"), "home = here");
        WriteText(Path.Combine(PythonRoot, "runs", "run-1", "script.py"), "print(1)");
        WriteText(Path.Combine(PythonRoot, "tmp", "t.txt"), "temp");
        Write(Path.Combine(PythonRoot, "uv-new", "uv.exe"), 100);
    }

    public Task<PortableCopyResult> ExportAsync(PortableCopyRequest request, string? zip = null, bool overwrite = false, IProgress<long>? progress = null, CancellationToken? cancellationToken = null) =>
        Exporter.ExportAsync(request, zip ?? Zip(), overwrite, progress, cancellationToken ?? Ct);

    /// <summary>The entry names of a zip, in order.</summary>
    public static List<string> Entries(string zip)
    {
        using var archive = ZipFile.OpenRead(zip);
        return archive.Entries.Select(e => e.FullName).ToList();
    }

    /// <summary>The entries of a zip with their content.</summary>
    public static Dictionary<string, byte[]> Contents(string zip)
    {
        using var archive = ZipFile.OpenRead(zip);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            result[entry.FullName] = memory.ToArray();
        }

        return result;
    }

    /// <summary>Unpacks a copy into a new folder (with a space in its name) and opens it with the real stores.</summary>
    public UnpackedCopy Unpack(string zip)
    {
        var folder = Path.Combine(Root, "unpacked " + Guid.NewGuid().ToString("N")[..8]);
        ZipFile.ExtractToDirectory(zip, folder);
        var copy = new UnpackedCopy(folder);
        _opened.Add(copy);
        return copy;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var opened in _opened)
        {
            opened.Dispose();
        }

        await Manager.DisposeAsync();
        _pause.Dispose();
        Apis.Dispose();
        Profiles.Dispose();
        Scripts.Dispose();
        SharedFolders.Dispose();
        try
        {
            if (Directory.Exists(Root))
            {
                RemoveLinks(Root);
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is harmless.
        }
    }

    private void WriteProgram()
    {
        void Add(string relative, int bytes, string? inCopy = null)
        {
            var path = Write(Path.Combine(AppRoot, Native(relative)), bytes);
            ProgramFiles[inCopy ?? relative.Replace('\\', '/')] = File.ReadAllBytes(path);
        }

        Add(PortableLayout.StubExecutable, 700);
        Add(PortableLayout.UpdaterExecutable, 900);
        Add(@"current\LocalMcp.exe", 600_000);
        Add(@"current\LocalMcp.dll", 5000);
        Add(@"current\sq.version", 120);
        Add(@"current\runtimes\win-x64\native\duckdb.dll", 9000);

        // Part of the program whatever its attributes: the folder goes byte for byte.
        Add(@"current\.hidden.json", 64);
        File.SetAttributes(Path.Combine(AppRoot, "current", ".hidden.json"), FileAttributes.Hidden);
        Directory.CreateDirectory(Path.Combine(AppRoot, "current", "empty"));

        // An installed copy's update packages, and anything else next to the program, stay behind.
        Write(Path.Combine(AppRoot, "packages", "LocalMcp-0.9.0-full.nupkg"), 4000);
        WriteText(Path.Combine(AppRoot, "notes.txt"), "not part of the program");
    }

    /// <summary>Deletes links first so a recursive delete never walks into a link's target.</summary>
    private static void RemoveLinks(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.None }))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                entry.Delete();
            }
            else if (entry is DirectoryInfo sub)
            {
                RemoveLinks(sub.FullName);
            }
        }
    }
}

/// <summary>An unpacked portable copy, read the way the app reads it: the real stores over <see cref="AppPaths.ForPortable"/>.</summary>
internal sealed class UnpackedCopy : IDisposable
{
    public UnpackedCopy(string folder)
    {
        Folder = folder;
        Paths = AppPaths.ForPortable(folder, "any");
        Profiles = new JsonProfileStore(Paths);
        Apis = new JsonApiSourceStore(Paths, Profiles);
        Scripts = new JsonScriptLibrary(Paths, TimeProvider.System);
        Python = new JsonPythonSettings(Paths);
        WorkspaceSettings = new JsonWorkspaceSettings(Paths, WorkspaceSettingsRules.ForThisMachine());
        Saved = new SavedWorkspaceStore(Paths, new InMemoryWorkspaceSettings());
        Project = new ProjectStore(Paths);
    }

    public string Folder { get; }

    public AppPaths Paths { get; }

    public JsonProfileStore Profiles { get; }

    public JsonApiSourceStore Apis { get; }

    public JsonScriptLibrary Scripts { get; }

    public JsonPythonSettings Python { get; }

    public JsonWorkspaceSettings WorkspaceSettings { get; }

    public SavedWorkspaceStore Saved { get; }

    public ProjectStore Project { get; }

    public string File(params string[] parts) => Path.Combine([Folder, .. parts]);

    /// <summary>
    /// The shared folders as the copy's settings file holds them. Read with the store's own
    /// file shape rather than the store: reading a project-relative folder is WP 12C's part of
    /// the shared folder store, which this branch does not have.
    /// </summary>
    public List<SharedFolder> SharedFolders()
    {
        var path = Path.Combine(Paths.SettingsDirectory, JsonSharedFolders.FileName);
        if (!System.IO.File.Exists(path))
        {
            return [];
        }

        var file = JsonSerializer.Deserialize(System.IO.File.ReadAllBytes(path), SharedFoldersJsonContext.Default.SharedFoldersFileDto)!;
        Assert.Equal(SharedFoldersFileDto.CurrentSchemaVersion, file.SchemaVersion);
        return file.Folders!.Select(f => f!.ToFolder(out _)!).ToList();
    }

    public void Dispose()
    {
        Apis.Dispose();
        Profiles.Dispose();
        Scripts.Dispose();
        Python.Dispose();
        WorkspaceSettings.Dispose();
    }
}
