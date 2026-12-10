using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>A real <see cref="WorkspaceManager"/> under a temp <see cref="AppPaths"/>, plus a shared folder for file tests.</summary>
internal sealed class WorkspaceFixture : IAsyncDisposable
{
    public WorkspaceFixture(WorkspaceOptions? options = null, WorkspaceEngineSettings? settings = null)
        : this(new InMemoryWorkspaceSettings(options), settings ?? WorkspaceEngineSettings.Default)
    {
    }

    /// <param name="engine">Null: memory and threads come from the settings, as in the app.</param>
    public WorkspaceFixture(IWorkspaceSettings settings, WorkspaceEngineSettings? engine)
    {
        Paths = AppPaths.ForTemp();
        Directory.CreateDirectory(Paths.DataDirectory);
        FolderPath = Path.Combine(Path.GetDirectoryName(Paths.DataDirectory)!, "shared");
        OutsidePath = Path.Combine(Path.GetDirectoryName(Paths.DataDirectory)!, "outside");
        Directory.CreateDirectory(FolderPath);
        Directory.CreateDirectory(OutsidePath);
        Folder = new SharedFolder { Name = "shared", Path = FolderPath, Access = FolderAccess.ReadWrite };
        Settings = settings;
        Manager = new WorkspaceManager(Paths, settings, engine, new SqlPreparer(), Pause, TimeProvider.System);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AppPaths Paths { get; }

    public IWorkspaceSettings Settings { get; }

    /// <summary>The settings a workspace created now would take.</summary>
    public WorkspaceOptions Options => Settings.Current;

    public PauseState Pause { get; } = new();

    public WorkspaceManager Manager { get; }

    /// <summary>A shared (read-write) folder.</summary>
    public string FolderPath { get; }

    /// <summary>A folder that is not shared.</summary>
    public string OutsidePath { get; }

    public SharedFolder Folder { get; }

    public Task<IWorkspace> GetAsync(string session = "s1") => Manager.GetAsync(session, Ct);

    public ResolvedPath Resolve(string fileName, bool overwrite = false) => new(Path.Combine(FolderPath, fileName), Folder, overwrite);

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        Pause.Dispose();
        try
        {
            Directory.Delete(Path.GetDirectoryName(Paths.DataDirectory)!, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is harmless.
        }
    }
}

internal static class WorkspaceTestExtensions
{
    public static Task<QueryResult> QueryAsync(this IWorkspace workspace, string sql, params object?[] parameters) =>
        workspace.QueryAsync(sql, parameters, null, TestContext.Current.CancellationToken);

    /// <summary>The single value of a one-row, one-column result.</summary>
    public static async Task<System.Text.Json.Nodes.JsonNode?> ScalarAsync(this IWorkspace workspace, string sql, params object?[] parameters)
    {
        var result = await workspace.QueryAsync(sql, parameters);
        Assert.Single(result.Rows);
        return result.Rows[0][result.Columns[0].Name];
    }

    public static async Task<LocalMcpException> FailsAsync(this IWorkspace workspace, string sql, ErrorCode code)
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => workspace.QueryAsync(sql));
        Assert.True(ex.Code == code, $"Expected {code} for `{sql}` but got {ex.Code}: {ex.Message}");
        return ex;
    }
}
