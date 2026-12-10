using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.Server.Tests.Tools.Workspace;

/// <summary>A temporary directory, deleted on dispose.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = Directory.CreateTempSubdirectory("local-mcp-2d-").FullName;
    }

    public string Path { get; }

    public string File(string relative, string content = "a,b\n1,2\n")
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// <see cref="ISharedFolders"/> over <see cref="InMemorySharedFolders"/> whose listing can be
/// made to fail or block, for the error, cancellation and pause paths of list_shared_folders.
/// </summary>
internal sealed class ScriptableSharedFolders : ISharedFolders
{
    private readonly InMemorySharedFolders _inner;

    public ScriptableSharedFolders(params SharedFolder[] folders)
    {
        _inner = new InMemorySharedFolders(folders);
    }

    public event EventHandler? Changed
    {
        add => _inner.Changed += value;
        remove => _inner.Changed -= value;
    }

    public Func<CancellationToken, Task>? OnList { get; set; }

    public async Task<IReadOnlyList<SharedFolder>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (OnList is { } onList)
        {
            await onList(cancellationToken);
        }

        return await _inner.ListAsync(cancellationToken);
    }

    public Task SaveAsync(SharedFolder folder, CancellationToken cancellationToken = default) => _inner.SaveAsync(folder, cancellationToken);

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => _inner.RemoveAsync(id, cancellationToken);

    public Task<ResolvedPath> ResolveAsync(string path, FileIntent intent, bool overwrite, CancellationToken cancellationToken = default) =>
        _inner.ResolveAsync(path, intent, overwrite, cancellationToken);

    public async Task<SharedListing> ListFilesAsync(string path, int maxEntries, CancellationToken cancellationToken = default)
    {
        if (OnList is { } onList)
        {
            await onList(cancellationToken);
        }

        return await _inner.ListFilesAsync(path, maxEntries, cancellationToken);
    }
}

/// <summary>
/// A test server with a read-write shared folder <c>data</c> (holding <c>in.csv</c>) and a
/// way to make every workspace dependency behave the same, so one test can run against each
/// of the workspace tools.
/// </summary>
internal sealed class WorkspaceHarness : IAsyncDisposable
{
    public static readonly string[] AllTools =
        ["list_shared_folders", "workspace_tables", "workspace_load", "workspace_query", "workspace_import", "workspace_export", "workspace_save", "workspace_open", "list_saved_workspaces"];

    private WorkspaceHarness(TestServer server, TempFolder folder, ScriptableSharedFolders folders)
    {
        Server = server;
        Folder = folder;
        Folders = folders;
    }

    public TestServer Server { get; }

    public TempFolder Folder { get; }

    public ScriptableSharedFolders Folders { get; }

    public static async Task<WorkspaceHarness> StartAsync()
    {
        var folder = new TempFolder();
        folder.File("in.csv");
        var folders = new ScriptableSharedFolders(new SharedFolder { Name = "data", Path = folder.Path, Access = FolderAccess.ReadWrite });
        var server = await TestServer.StartAsync(configure: s => s.AddSingleton<ISharedFolders>(folders));
        return new WorkspaceHarness(server, folder, folders);
    }

    public static Dictionary<string, object?> ValidArguments(string tool) => tool switch
    {
        "list_shared_folders" or "workspace_tables" or "list_saved_workspaces" => [],
        "workspace_load" => ToolResultAssert.Args(("profile", "local"), ("sql", "select * from orders"), ("table", "orders")),
        "workspace_query" => ToolResultAssert.Args(("sql", "select count(*) from orders")),
        "workspace_import" => ToolResultAssert.Args(("path", "data/in.csv"), ("table", "imported")),
        "workspace_export" => ToolResultAssert.Args(("sql", "select * from orders"), ("path", "data/out.csv")),
        "workspace_save" => ToolResultAssert.Args(("name", "monthly")),
        "workspace_open" => ToolResultAssert.Args(("name", "monthly")),
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null),
    };

    /// <summary>
    /// Runs <paramref name="behaviour"/> at the start of whatever the tools call (folder
    /// listing, workspace methods, loader) and then returns a small valid result.
    /// </summary>
    public void Behave(Func<CancellationToken, Task> behaviour)
    {
        Folders.OnList = behaviour;
        Server.Workspaces.Configure = ws =>
        {
            ws.OnListTables = async ct =>
            {
                await behaviour(ct);
                return [Samples.Orders(2)];
            };
            ws.OnQuery = async (_, _, _, ct) =>
            {
                await behaviour(ct);
                return Samples.QueryResult();
            };
            ws.OnImport = async (table, _, _, _, ct) =>
            {
                await behaviour(ct);
                return Samples.Orders(2) with { Name = table };
            };
            ws.OnExport = async (_, _, file, format, ct) =>
            {
                await behaviour(ct);
                return new ExportResult(file.FullPath, format, 2, 10, 1);
            };
        };
        Server.Loader.OnLoad = async (_, request, ct) =>
        {
            await behaviour(ct);
            return new LoadResult(Samples.Orders(2) with { Name = request.Table }, false, 1);
        };
        Server.Workspaces.OnSave = async (_, _, _, ct) =>
        {
            await behaviour(ct);
            return new WorkspaceSaveResult([Samples.Orders(2)], 4096, 1);
        };
        Server.Workspaces.OnOpen = async (_, _, _, ct) =>
        {
            await behaviour(ct);
            return new WorkspaceOpenResult([Samples.Orders(2)], 1);
        };
        Server.Workspaces.SavedStore.OnList = behaviour;
    }

    public Task<McpClient> ConnectAsync(CancellationToken ct) => Server.ConnectAsync("x", ct);

    public static ValueTask<CallToolResult> CallAsync(McpClient client, string tool, CancellationToken ct) =>
        client.CallToolAsync(tool, ValidArguments(tool), cancellationToken: ct);

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        Folder.Dispose();
    }
}

internal static class Samples
{
    public static WorkspaceTableInfo Orders(long rows) =>
        new("orders", [new ColumnInfo("id", "BIGINT"), new ColumnInfo("total", "DECIMAL(18,4)")], rows);

    public static QueryResult QueryResult(bool truncated = false) => new(
        [new ColumnInfo("id", "BIGINT"), new ColumnInfo("total", "DECIMAL(18,4)")],
        [new JsonObject { ["id"] = 1, ["total"] = "10.5000" }, new JsonObject { ["id"] = 2, ["total"] = null }],
        2,
        truncated,
        7);
}
