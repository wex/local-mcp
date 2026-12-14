using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>
/// <see cref="IWorkspaceManager"/> that hands out <see cref="FakeWorkspace"/> instances, one per
/// session id, and records closes.
/// </summary>
public sealed class FakeWorkspaceManager : IWorkspaceManager, ISessionObserver
{
    private readonly ConcurrentDictionary<string, FakeWorkspace> _workspaces = new();
    private readonly ConcurrentQueue<string> _closed = new();

    public IReadOnlyList<string> Closed => _closed.ToArray();

    /// <summary>Configures each new workspace (set its On... handlers).</summary>
    public Action<FakeWorkspace>? Configure { get; set; }

    public FakeWorkspace For(string sessionId) =>
        _workspaces.GetOrAdd(sessionId, id =>
        {
            var ws = new FakeWorkspace(id);
            Configure?.Invoke(ws);
            return ws;
        });

    public Task<IWorkspace> GetAsync(string sessionId, CancellationToken cancellationToken) =>
        Task.FromResult<IWorkspace>(For(sessionId));

    public ValueTask CloseAsync(string sessionId)
    {
        _workspaces.TryRemove(sessionId, out _);
        _closed.Enqueue(sessionId);
        return ValueTask.CompletedTask;
    }

    public Task CleanUpOrphansAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask SessionEndedAsync(string sessionId) => CloseAsync(sessionId);

    public InMemorySavedWorkspaces SavedStore { get; } = new();

    public ISavedWorkspaces Saved => SavedStore;

    /// <summary>Handles <see cref="SaveAsync"/>; unset throws <see cref="NotImplementedException"/>.</summary>
    public Func<string, SavedWorkspaceLocation, bool, CancellationToken, Task<WorkspaceSaveResult>>? OnSave { get; set; }

    /// <summary>Handles <see cref="OpenAsync"/>; unset throws <see cref="NotImplementedException"/>.</summary>
    public Func<string, SavedWorkspaceLocation, bool, CancellationToken, Task<WorkspaceOpenResult>>? OnOpen { get; set; }

    public Task<WorkspaceSaveResult> SaveAsync(string sessionId, SavedWorkspaceLocation target, bool overwrite, CancellationToken cancellationToken) =>
        (OnSave ?? throw new NotImplementedException("Set OnSave on FakeWorkspaceManager in this test."))(sessionId, target, overwrite, cancellationToken);

    public Task<WorkspaceOpenResult> OpenAsync(string sessionId, SavedWorkspaceLocation source, bool replace, CancellationToken cancellationToken) =>
        (OnOpen ?? throw new NotImplementedException("Set OnOpen on FakeWorkspaceManager in this test."))(sessionId, source, replace, cancellationToken);
}

/// <summary>
/// In-memory <see cref="ISavedWorkspaces"/>: a list of entries the test sets, with the name
/// rule and case-insensitive uniqueness of the real store. <see cref="OnList"/> can make the
/// listing fail or block.
/// </summary>
public sealed class InMemorySavedWorkspaces : ISavedWorkspaces
{
    private readonly Lock _lock = new();
    private readonly List<SavedWorkspaceInfo> _items = [];

    public InMemorySavedWorkspaces(params SavedWorkspaceInfo[] items)
    {
        _items.AddRange(items);
    }

    public event EventHandler? Changed;

    public string Directory { get; set; } = @"C:\data\local-mcp\workspaces-saved";

    /// <summary>Runs before each listing.</summary>
    public Func<CancellationToken, Task>? OnList { get; set; }

    public void Add(SavedWorkspaceInfo item)
    {
        lock (_lock)
        {
            _items.Add(item);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<SavedWorkspaceInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (OnList is { } onList)
        {
            await onList(cancellationToken);
        }

        lock (_lock)
        {
            return _items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"There is no saved workspace named '{name}'.");
            }

            _items.RemoveAt(index);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RenameAsync(string name, string newName, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!SavedWorkspaceNames.IsValid(newName))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"'{newName}' is not a valid name. {SavedWorkspaceNames.Rule}");
            }

            var index = _items.FindIndex(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"There is no saved workspace named '{name}'.");
            }

            if (!string.Equals(name, newName, StringComparison.OrdinalIgnoreCase)
                && _items.Exists(i => string.Equals(i.Name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"A saved workspace named '{newName}' already exists.");
            }

            _items[index] = _items[index] with { Name = newName };
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

/// <summary><see cref="IWorkspace"/> whose behaviour is set per test. Unset members throw <see cref="NotImplementedException"/>.</summary>
public sealed class FakeWorkspace : IWorkspace
{
    public FakeWorkspace(string sessionId)
    {
        SessionId = sessionId;
    }

    public string SessionId { get; }

    public long SizeBytes { get; set; }

    public Func<CancellationToken, Task<IReadOnlyList<WorkspaceTableInfo>>>? OnListTables { get; set; }

    public Func<string, IReadOnlyList<object?>, RequestedLimits?, CancellationToken, Task<QueryResult>>? OnQuery { get; set; }

    public Func<string, IReadOnlyList<WorkspaceColumn>, bool, CancellationToken, Task<IWorkspaceTableWriter>>? OnCreateTable { get; set; }

    public Func<string, ResolvedPath, FileFormat, bool, CancellationToken, Task<WorkspaceTableInfo>>? OnImport { get; set; }

    public Func<string, IReadOnlyList<object?>, ResolvedPath, FileFormat, CancellationToken, Task<ExportResult>>? OnExport { get; set; }

    public Task<IReadOnlyList<WorkspaceTableInfo>> ListTablesAsync(CancellationToken cancellationToken) =>
        Require(OnListTables)(cancellationToken);

    public Task<QueryResult> QueryAsync(string sql, IReadOnlyList<object?> parameters, RequestedLimits? limits, CancellationToken cancellationToken) =>
        Require(OnQuery)(sql, parameters, limits, cancellationToken);

    public Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, CancellationToken cancellationToken) =>
        Require(OnCreateTable)(table, columns, replace, cancellationToken);

    public Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken) =>
        Require(OnImport)(table, file, format, replace, cancellationToken);

    public Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, CancellationToken cancellationToken) =>
        Require(OnExport)(sql, parameters, file, format, cancellationToken);

    /// <summary>The options of the last export that passed any (PLAN 7i).</summary>
    public ExportOptions? LastExportOptions { get; private set; }

    public Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, ExportOptions options, CancellationToken cancellationToken)
    {
        LastExportOptions = options;
        return Require(OnExport)(sql, parameters, file, format, cancellationToken);
    }

    private static T Require<T>(T? handler)
        where T : class =>
        handler ?? throw new NotImplementedException("Set the matching On... handler on FakeWorkspace in this test.");
}

/// <summary><see cref="IWorkspaceLoader"/> with a per-test handler; records requests.</summary>
public sealed class FakeWorkspaceLoader : IWorkspaceLoader
{
    private readonly ConcurrentQueue<LoadRequest> _requests = new();

    public IReadOnlyList<LoadRequest> Requests => _requests.ToArray();

    public Func<IWorkspace, LoadRequest, CancellationToken, Task<LoadResult>>? OnLoad { get; set; }

    public Task<LoadResult> LoadAsync(IWorkspace workspace, LoadRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return (OnLoad ?? throw new NotImplementedException("Set OnLoad on FakeWorkspaceLoader in this test."))(workspace, request, cancellationToken);
    }
}

/// <summary>
/// <see cref="ISharedFolders"/> that resolves <c>&lt;name&gt;/&lt;relative&gt;</c> with a plain
/// full-path prefix check. It does not resolve links; tests of the real rules belong to WP 2B.
/// </summary>
public sealed class InMemorySharedFolders : ISharedFolders
{
    private readonly ConcurrentDictionary<Guid, SharedFolder> _folders = new();

    public InMemorySharedFolders(params SharedFolder[] folders)
    {
        foreach (var f in folders)
        {
            _folders[f.Id] = f;
        }
    }

    public event EventHandler? Changed;

    public Task<IReadOnlyList<SharedFolder>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SharedFolder>>(_folders.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList());

    public Task SaveAsync(SharedFolder folder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        _folders[folder.Id] = folder;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        _folders.TryRemove(id, out _);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<ResolvedPath> ResolveAsync(string path, FileIntent intent, bool overwrite, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        var normalized = path.Replace('\\', '/');
        var slash = normalized.IndexOf('/', StringComparison.Ordinal);
        var name = slash < 0 ? normalized : normalized[..slash];
        var folder = _folders.Values.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new LocalMcpException(ErrorCode.Usage, $"There is no shared folder named '{name}'.");
        var root = Path.GetFullPath(folder.Path);
        var full = Path.GetFullPath(Path.Combine(root, slash < 0 ? string.Empty : normalized[(slash + 1)..]));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalMcpException(ErrorCode.Usage, "The path leaves the shared folder.");
        }

        if (intent == FileIntent.Write && folder.Access != FolderAccess.ReadWrite)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"Shared folder '{folder.Name}' is read-only.");
        }

        if (intent == FileIntent.Write && File.Exists(full) && !overwrite)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The file exists; pass overwrite to replace it.");
        }

        if (intent == FileIntent.Read && !File.Exists(full))
        {
            throw new LocalMcpException(ErrorCode.Usage, "The file does not exist.");
        }

        return Task.FromResult(new ResolvedPath(full, folder, Overwrite: intent == FileIntent.Write && overwrite && File.Exists(full)));
    }

    /// <summary>Lists real files under the folder's path without link checks.</summary>
    public Task<SharedListing> ListFilesAsync(string path, int maxEntries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var slash = normalized.IndexOf('/', StringComparison.Ordinal);
        var name = slash < 0 ? normalized : normalized[..slash];
        var folder = _folders.Values.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new LocalMcpException(ErrorCode.Usage, $"There is no shared folder named '{name}'.");
        var dir = Path.GetFullPath(Path.Combine(folder.Path, slash < 0 ? string.Empty : normalized[(slash + 1)..]));
        if (!Directory.Exists(dir))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"'{normalized}' does not exist.");
        }

        var entries = new DirectoryInfo(dir).EnumerateFileSystemInfos()
            .Select(i => new SharedEntry(
                i.Name,
                i is DirectoryInfo ? SharedEntryKind.Folder : SharedEntryKind.File,
                i is FileInfo f ? f.Length : null,
                new DateTimeOffset(i.LastWriteTimeUtc, TimeSpan.Zero)))
            .OrderBy(e => e.Kind == SharedEntryKind.Folder ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult(new SharedListing(normalized, entries.Take(maxEntries).ToList(), entries.Count > maxEntries));
    }
}

/// <summary><see cref="IScriptHost"/> with per-test handlers; records every call as "method:profile:sql".</summary>
public sealed class FakeScriptHost : IScriptHost
{
    private readonly ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> Calls => _calls.ToArray();

    /// <summary>Checks <c>open(profile)</c>; unset accepts every name as it is.</summary>
    public Func<string, CancellationToken, Task<string>>? OnOpen { get; set; }

    public Func<string, string, IReadOnlyList<object?>, CancellationToken, Task<QueryResult>>? OnQuery { get; set; }

    public Func<string, string, IReadOnlyList<object?>, CancellationToken, Task<ExecResult>>? OnExec { get; set; }

    public Func<string, string?, CancellationToken, Task<IReadOnlyList<TableInfo>>>? OnTables { get; set; }

    public Func<string, string, CancellationToken, Task<TableDescription>>? OnDescribe { get; set; }

    public Func<string, IReadOnlyList<object?>, CancellationToken, Task<QueryResult>>? OnWorkspaceQuery { get; set; }

    public Task<string> OpenAsync(string profile, CancellationToken cancellationToken) =>
        OnOpen is { } open ? open(profile, cancellationToken) : Task.FromResult(profile);

    public Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"query:{profile}:{sql}");
        return Require(OnQuery)(profile, sql, parameters, cancellationToken);
    }

    public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"exec:{profile}:{sql}");
        return Require(OnExec)(profile, sql, parameters, cancellationToken);
    }

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"tables:{profile}:{schema}");
        return Require(OnTables)(profile, schema, cancellationToken);
    }

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"describe:{profile}:{table}");
        return Require(OnDescribe)(profile, table, cancellationToken);
    }

    public Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"workspace:{sql}");
        return Require(OnWorkspaceQuery)(sql, parameters, cancellationToken);
    }

    private static T Require<T>(T? handler)
        where T : class =>
        handler ?? throw new NotImplementedException("Set the matching On... handler on FakeScriptHost in this test.");
}

/// <summary><see cref="IScriptRunner"/> with a per-test handler; records requests.</summary>
public sealed class FakeScriptRunner : IScriptRunner
{
    private readonly ConcurrentQueue<ScriptRequest> _requests = new();

    public IReadOnlyList<ScriptRequest> Requests => _requests.ToArray();

    public Func<ScriptRequest, IScriptHost, CancellationToken, Task<ScriptResult>>? OnRun { get; set; }

    public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return (OnRun ?? throw new NotImplementedException("Set OnRun on FakeScriptRunner in this test."))(request, host, cancellationToken);
    }
}

/// <summary>In-memory <see cref="IScriptLibrary"/> with the name rule's uniqueness check.</summary>
public sealed class InMemoryScriptLibrary : IScriptLibrary
{
    private readonly ConcurrentDictionary<Guid, SavedScript> _scripts = new();

    public InMemoryScriptLibrary(params SavedScript[] scripts)
    {
        foreach (var s in scripts)
        {
            _scripts[s.Id] = s;
        }
    }

    public event EventHandler? Changed;

    public Task<IReadOnlyList<SavedScript>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SavedScript>>(_scripts.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList());

    public Task<SavedScript?> FindAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_scripts.Values.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)));

    public Task SaveAsync(SavedScript script, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (_scripts.Values.Any(s => s.Id != script.Id && string.Equals(s.Name, script.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"A script named '{script.Name}' already exists.");
        }

        if (string.IsNullOrWhiteSpace(script.Source))
        {
            throw new LocalMcpException(ErrorCode.Usage, "The script has no source.");
        }

        _scripts[script.Id] = script with { Updated = DateTimeOffset.UtcNow };
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_scripts.TryRemove(id, out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}

/// <summary>In-memory <see cref="IWorkspaceSettings"/> without validation.</summary>
public sealed class InMemoryWorkspaceSettings : IWorkspaceSettings
{
    public InMemoryWorkspaceSettings(WorkspaceOptions? initial = null)
    {
        Current = initial ?? new WorkspaceOptions();
    }

    public WorkspaceOptions Current { get; private set; }

    public event EventHandler? Changed;

    public Task SaveAsync(WorkspaceOptions options, CancellationToken cancellationToken = default)
    {
        Current = options ?? throw new ArgumentNullException(nameof(options));
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}
