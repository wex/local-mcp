using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Portable.FirstUse;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Portable.FirstUse;

/// <summary>
/// A portable project folder in the temp folder, opened as one Windows account on one computer
/// (<paramref name="machineId"/>): the real JSON stores, a real workspace manager and the
/// first-use service over them. <see cref="Reopen"/> opens the same folder again, as a new
/// start of the app would, for the same or another machine id.
/// </summary>
internal sealed class FirstUseFixture : IAsyncDisposable
{
    public const string ProjectName = "My project";

    public static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 30, 0, TimeSpan.Zero);

    private readonly bool _ownsFolder;

    public FirstUseFixture(string machineId = "id-a", ISharedFolders? folders = null)
        : this(Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N")), machineId, folders, ownsFolder: true)
    {
    }

    private FirstUseFixture(string baseFolder, string machineId, ISharedFolders? folders, bool ownsFolder)
    {
        _ownsFolder = ownsFolder;
        BaseFolder = baseFolder;
        Paths = AppPaths.ForPortable(Path.Combine(baseFolder, ProjectName), machineId);
        Directory.CreateDirectory(Paths.ProjectFilesDirectory!);
        Directory.CreateDirectory(Paths.SettingsDirectory);
        Directory.CreateDirectory(OutsideFolder);
        if (!File.Exists(Paths.ProjectFilePath!))
        {
            // As in a freshly unpacked release zip.
            File.WriteAllText(Paths.ProjectFilePath!, string.Empty);
        }

        Profiles = new JsonProfileStore(Paths);
        Apis = new JsonApiSourceStore(Paths, Profiles);
        Scripts = new JsonScriptLibrary(Paths, Time);
        JsonFolders = folders is null ? new JsonSharedFolders(Paths) : null;
        Folders = folders ?? JsonFolders!;
        Python = new JsonPythonSettings(Paths);
        Manager = new WorkspaceManager(Paths, new InMemoryWorkspaceSettings(), WorkspaceEngineSettings.Default, new SqlPreparer(), Pause, TimeProvider.System);

        // The project file gets its id and name when the app's start checks the folder, before the first-use step.
        var projectStore = new ProjectStore(Paths);
        _ = projectStore.Current;
        Service = new FirstUseService(Paths, projectStore, Profiles, Apis, Scripts, Folders, Python, Manager.Saved, Time);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The folder that holds the project's root and <see cref="OutsideFolder"/>.</summary>
    public string BaseFolder { get; }

    public AppPaths Paths { get; }

    /// <summary>A folder on "this computer" that is not part of the project.</summary>
    public string OutsideFolder => Path.Combine(BaseFolder, "outside");

    public FakeTimeProvider Time { get; } = new(Now);

    public JsonProfileStore Profiles { get; }

    public JsonApiSourceStore Apis { get; }

    public JsonScriptLibrary Scripts { get; }

    public ISharedFolders Folders { get; }

    public JsonPythonSettings Python { get; }

    public PauseState Pause { get; } = new();

    public WorkspaceManager Manager { get; }

    public FirstUseService Service { get; }

    public string AnswerPath => Path.Combine(Paths.ProjectDirectory!, "machine", MachineId, "first-use.json");

    public string SettingsFile(string name) => Path.Combine(Paths.SettingsDirectory, name);

    private JsonSharedFolders? JsonFolders { get; }

    private string MachineId => Path.GetFileName(Paths.MachineDirectory);

    /// <summary>The same folder at a new start of the app, for this or another account and computer.</summary>
    public FirstUseFixture Reopen(string? machineId = null) => new(BaseFolder, machineId ?? MachineId, null, ownsFolder: false);

    public JsonObject ReadAnswer() => (JsonObject)JsonNode.Parse(File.ReadAllText(AnswerPath))!;

    /// <summary>
    /// Writes <c>shared-folders.json</c> as another computer left it. The store's own save would
    /// refuse a folder that is missing here or inside the project, which is exactly what a moved
    /// project brings along. Call it before anything reads the folders.
    /// </summary>
    public void WriteSharedFolders(params (string Name, string Path, FolderAccess Access)[] folders)
    {
        var file = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["folders"] = new JsonArray(folders.Select(f => (JsonNode?)new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["name"] = f.Name,
                ["path"] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Path)),
                ["access"] = f.Access.ToString(),
            }).ToArray()),
        };
        File.WriteAllText(SettingsFile(JsonSharedFolders.FileName), file.ToJsonString());
    }

    /// <summary>A saved workspace with one table loaded from <paramref name="source"/>, so its sources are recorded.</summary>
    public async Task SaveWorkspaceAsync(string name, SourceProfile source, string session = "s1")
    {
        var workspace = await Manager.GetAsync(session, Ct);
        var writer = await workspace.CreateTableAsync("orders", [new WorkspaceColumn("id", "BIGINT")], true, source, Ct);
        await using (writer)
        {
            writer.AppendRow([1L]);
            await writer.CompleteAsync(Ct);
        }

        await Manager.SaveAsync(session, SavedWorkspaceLocation.Saved(name), false, Ct);
    }

    /// <summary>The bytes of every file under the project folder, by relative path.</summary>
    public Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFiles(Paths.ProjectDirectory!, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(Paths.ProjectDirectory!, f).StartsWith("workspaces" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(Paths.ProjectDirectory!, f), f => Convert.ToHexString(File.ReadAllBytes(f)), StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        Pause.Dispose();
        Profiles.Dispose();
        Apis.Dispose();
        Scripts.Dispose();
        JsonFolders?.Dispose();
        Python.Dispose();
        if (!_ownsFolder)
        {
            return;
        }

        try
        {
            Directory.Delete(BaseFolder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is harmless.
        }
    }
}

/// <summary>A project with something of every kind, some of it acting without asking.</summary>
internal static class SampleProject
{
    public const string PythonSource = "# /// script\n# dependencies = [\"six\"]\n# ///\nimport localmcp\n";

    public static Profile Warehouse => new()
    {
        Name = "warehouse",
        Kind = DatabaseKind.PostgreSql,
        ConnectionString = "Host=db.example.test;Database=warehouse;Username=reader",
        WriteMode = WriteMode.Allow,
    };

    public static Profile Shop => new()
    {
        Name = "shop",
        Kind = DatabaseKind.MySql,
        ConnectionString = "Server=db.example.test;Database=shop;User ID=shop",
        WriteMode = WriteMode.Ask,
    };

    public static Profile Memory => TestProfiles.Sqlite("memory");

    /// <summary>A database file somewhere on the computer the project came from.</summary>
    public static Profile Elsewhere => TestProfiles.Sqlite("elsewhere", @"C:\Users\someone\Documents\crm.db", WriteMode.Ask);

    public static Profile InProject => TestProfiles.Sqlite("in-project", @"files\data\shop.db", WriteMode.Ask);

    public static ApiSource Crm => new()
    {
        Name = "crm",
        Kind = ApiKind.Rest,
        BaseUrl = "https://api.example.test/v1",
        Auth = new ApiAuth { Kind = ApiAuthKind.Bearer },
        WriteMode = WriteMode.Allow,
    };

    public static ApiSource Graph => new()
    {
        Name = "graph",
        Kind = ApiKind.GraphQl,
        BaseUrl = "https://api.example.test/graphql",
        Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" },
        WriteMode = WriteMode.Ask,
    };

    public static ApiSource Open => new()
    {
        Name = "open-data",
        Kind = ApiKind.Rest,
        BaseUrl = "https://open.example.test",
    };

    public static SavedScript Plain => new() { Name = "plain", Source = "output(1)" };

    public static SavedScript Writer => new() { Name = "writer", Source = "output(2)", AllowWritesWithoutAsking = true };

    public static SavedScript Runner => new() { Name = "runner", Language = ScriptLanguage.Python, Source = PythonSource, RunWithoutAsking = true };

    public static SavedScript Careful => new() { Name = "careful", Language = ScriptLanguage.Python, Source = PythonSource, EnabledForAgents = false };

    public static PythonSettings Python => new() { Enabled = true, Timeout = TimeSpan.FromSeconds(90), AllowedPackages = ["six"] };

    /// <summary>
    /// Fills <paramref name="project"/>: five profiles, three APIs, four scripts, Python on, one
    /// saved workspace with recorded sources, a shared folder outside the project and one inside it.
    /// </summary>
    public static async Task FillAsync(FirstUseFixture project)
    {
        var ct = FirstUseFixture.Ct;
        var inside = Path.Combine(project.Paths.ProjectFilesDirectory!, "reports");
        Directory.CreateDirectory(inside);
        project.WriteSharedFolders(("documents", project.OutsideFolder, FolderAccess.ReadWrite), ("reports", inside, FolderAccess.ReadOnly));

        var warehouse = Warehouse;
        foreach (var profile in new[] { warehouse, Shop, Memory, Elsewhere, InProject })
        {
            await project.Profiles.SaveAsync(profile, ct);
        }

        foreach (var api in new[] { Crm, Graph, Open })
        {
            await project.Apis.SaveAsync(api, ct);
        }

        foreach (var script in new[] { Plain, Writer, Runner, Careful })
        {
            await project.Scripts.SaveAsync(script, ct);
        }

        await project.Python.SaveAsync(Python, ct);
        await project.SaveWorkspaceAsync("sales", new SourceProfile(warehouse.Id, warehouse.Name));
    }
}
