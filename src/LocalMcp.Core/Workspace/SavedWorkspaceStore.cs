using System.Collections.Concurrent;
using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// The saved workspaces (WP 4C): <c>&lt;name&gt;.duckdb</c> files in
/// <c>&lt;data directory&gt;\workspaces-saved</c>, outside the session workspaces folder, so the
/// orphan clean-up and the end of a session never touch them.
/// </summary>
/// <remarks>
/// <para>Each name has a lock (case-insensitive) that a save, an open, a delete, a rename and
/// reading the table list take, so a file is never replaced, renamed or deleted while it is
/// read. A save writes <c>.&lt;name&gt;.&lt;random&gt;.tmp</c> next to the target and moves it
/// into place; temporary files left by a crash are removed at the next start.</para>
/// <para>The table list of a file is read by attaching it read-only to a separate in-memory
/// DuckDB instance in file mode (only that file allowed, external access off, configuration
/// locked), after <see cref="DuckDbFile.CheckHeader"/>, and cached by file size and time.</para>
/// </remarks>
internal sealed class SavedWorkspaceStore : ISavedWorkspaces
{
    /// <summary>Folder name under the data directory.</summary>
    public const string FolderName = "workspaces-saved";

    private const string TempSuffix = ".tmp";

    private readonly IWorkspaceSettings _settings;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedTables> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _tempInUse = new(StringComparer.OrdinalIgnoreCase);

    public SavedWorkspaceStore(AppPaths paths, IWorkspaceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        Directory = paths.SavedWorkspacesDirectory;
        _settings = settings;
    }

    public event EventHandler? Changed;

    public string Directory { get; }

    /// <summary>The cap on all saved workspaces together, from the current settings.</summary>
    public long MaxTotalBytes => _settings.Current.MaxBytesSavedWorkspaces;

    public async Task<IReadOnlyList<SavedWorkspaceInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<SavedWorkspaceInfo>();
        foreach (var file in SavedFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file.Name);
            var size = DuckDbWorkspace.FileSize(file.FullName);
            var modified = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            if (!SavedWorkspaceNames.IsValid(name))
            {
                result.Add(new SavedWorkspaceInfo(name, size, [], modified, $"The name is not valid, so agents cannot use it. Rename it. {SavedWorkspaceNames.Rule}"));
                continue;
            }

            var (tables, problem) = await ReadTablesAsync(name, file, cancellationToken).ConfigureAwait(false);
            result.Add(new SavedWorkspaceInfo(name, size, tables, modified, problem) { Sources = problem is null ? SavedWorkspaceSources.Read(file.FullName) : [] });
        }

        return result;
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        var path = RequireExisting(name);
        var gate = Lock(name);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            path = RequireExisting(name);
            try
            {
                File.Delete(path);
                File.Delete(path + ".wal");
                SavedWorkspaceSources.Delete(SavedWorkspaceSources.PathFor(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The saved workspace '{name}' could not be deleted: {ex.Message}", ex);
            }

            _tables.TryRemove(name, out _);
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RenameAsync(string name, string newName, CancellationToken cancellationToken = default)
    {
        RequireName(newName);
        RequireExisting(name);
        var sameName = string.Equals(name, newName, StringComparison.OrdinalIgnoreCase);

        // Two locks, always taken in the same order.
        var first = sameName || StringComparer.OrdinalIgnoreCase.Compare(name, newName) < 0 ? name : newName;
        var second = sameName ? null : (ReferenceEquals(first, name) ? newName : name);
        var firstGate = Lock(first);
        await firstGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var secondGate = second is null ? null : Lock(second);
            if (secondGate is not null)
            {
                await secondGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var source = RequireExisting(name);
                var target = PathFor(newName);
                if (!sameName && ExistingPath(newName) is { } taken)
                {
                    throw new LocalMcpException(ErrorCode.Usage, $"A saved workspace named '{ActualName(taken)}' already exists.");
                }

                try
                {
                    // The sidecar follows the file; one left under the new name by anything else goes first.
                    var sourceSidecar = SavedWorkspaceSources.PathFor(source);
                    var targetSidecar = SavedWorkspaceSources.PathFor(target);
                    if (!sameName)
                    {
                        SavedWorkspaceSources.Delete(targetSidecar);
                    }

                    File.Move(source, target);
                    if (File.Exists(sourceSidecar))
                    {
                        File.Move(sourceSidecar, targetSidecar, overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new LocalMcpException(ErrorCode.Usage, $"The saved workspace '{name}' could not be renamed: {ex.Message}", ex);
                }

                _tables.TryRemove(name, out _);
                _tables.TryRemove(newName, out _);
            }
            finally
            {
                secondGate?.Release();
            }
        }
        finally
        {
            firstGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Throws <see cref="ErrorCode.Usage"/> unless <paramref name="name"/> follows <see cref="SavedWorkspaceNames"/>.</summary>
    public static void RequireName(string? name)
    {
        if (!SavedWorkspaceNames.IsValid(name))
        {
            var shown = name is null ? string.Empty : name.Length <= 80 ? name : string.Concat(name.AsSpan(0, 80), "...");
            throw new LocalMcpException(ErrorCode.Usage, $"'{shown}' is not a valid saved workspace name. {SavedWorkspaceNames.Rule}");
        }
    }

    /// <summary>The file of a saved workspace (it may not exist).</summary>
    public string PathFor(string name) => Path.Combine(Directory, name + SavedWorkspaceNames.FileExtension);

    /// <summary>
    /// The file of an existing saved workspace with the case it has on disk, or null. DuckDB
    /// compares <c>allowed_paths</c> with the file's real name, case included.
    /// </summary>
    public string? ExistingPath(string name) =>
        SavedFiles().FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f.Name), name, StringComparison.OrdinalIgnoreCase))?.FullName;

    /// <summary>The name of an existing saved workspace in the case it is stored with.</summary>
    public string ActualName(string path)
    {
        var match = SavedFiles().FirstOrDefault(f => string.Equals(f.FullName, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        return match is null ? Path.GetFileNameWithoutExtension(path) : Path.GetFileNameWithoutExtension(match.Name);
    }

    /// <summary>
    /// Takes the lock of one name, waiting at most <paramref name="timeout"/>; fails with
    /// <see cref="ErrorCode.Timeout"/> when another session keeps it longer.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(string name, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var gate = Lock(name);
        if (!await gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            throw new LocalMcpException(ErrorCode.Timeout, $"The saved workspace '{name}' is being saved or opened by another session; try again later.");
        }

        return new Lease(gate);
    }

    /// <summary>
    /// The listing entry of the saved workspace in <paramref name="path"/>, with its recorded
    /// sources, for a caller that holds the name's lock (<see cref="AcquireAsync"/>).
    /// </summary>
    public async Task<SavedWorkspaceInfo> DescribeHeldAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        var name = Path.GetFileNameWithoutExtension(file.Name);
        var key = new CacheKey(file.Length, file.LastWriteTimeUtc.Ticks);
        IReadOnlyList<string> tables;
        string? problem;
        if (_tables.TryGetValue(name, out var cached) && cached.Key == key)
        {
            (tables, problem) = (cached.Tables, cached.Problem);
        }
        else
        {
            (tables, problem) = await Task.Run(() => Probe(file.FullName, name), cancellationToken).ConfigureAwait(false);
            _tables[name] = new CachedTables(key, tables, problem);
        }

        return new SavedWorkspaceInfo(name, DuckDbWorkspace.FileSize(file.FullName), tables, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), problem)
        {
            Sources = problem is null ? SavedWorkspaceSources.Read(file.FullName) : [],
        };
    }

    /// <summary>
    /// Records where the tables of the saved workspace just written to <paramref name="path"/>
    /// came from. Best effort: without the record every table is of unknown origin.
    /// </summary>
    public static void WriteSources(string path, IReadOnlyList<TableSource> sources)
    {
        try
        {
            SavedWorkspaceSources.Write(path, sources);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown origin is the safe default.
        }
    }

    /// <summary>Total size of the saved workspaces, without <paramref name="except"/> (a name) when given.</summary>
    public long TotalBytes(string? except = null) =>
        SavedFiles()
            .Where(f => except is null || !string.Equals(Path.GetFileNameWithoutExtension(f.Name), except, StringComparison.OrdinalIgnoreCase))
            .Sum(f => DuckDbWorkspace.FileSize(f.FullName));

    /// <summary>A new temporary file for saving <paramref name="name"/>; <see cref="ReleaseTemp"/> when done.</summary>
    public string NewTempPath(string name)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, "." + name + "." + Guid.NewGuid().ToString("N") + TempSuffix);
        _tempInUse[Path.GetFileName(path)] = 0;
        return path;
    }

    /// <summary>Deletes a temporary file (and its WAL names) if it is still there.</summary>
    public void ReleaseTemp(string path)
    {
        foreach (var file in DuckDbEngine.AllowedFor(path))
        {
            TryDelete(file);
        }

        _tempInUse.TryRemove(Path.GetFileName(path), out _);
    }

    /// <summary>Called after a save replaced or created <paramref name="name"/>.</summary>
    public void Saved(string name)
    {
        _tables.TryRemove(name, out _);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Deletes temporary files of saves that did not finish (none is running at start-up). Never the saved workspaces.</summary>
    public void CleanUpTempFiles()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return;
        }

        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, ".*"))
        {
            // .<name>.<random>.tmp, or its WAL names.
            var baseName = Path.GetFileName(file);
            foreach (var suffix in new[] { ".wal.checkpoint", ".wal" })
            {
                if (baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    baseName = baseName[..^suffix.Length];
                    break;
                }
            }

            if (baseName.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) && !_tempInUse.ContainsKey(baseName))
            {
                TryDelete(file);
            }
        }
    }

    private List<FileInfo> SavedFiles()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        return new DirectoryInfo(Directory)
            .EnumerateFiles("*" + SavedWorkspaceNames.FileExtension, new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint, MatchCasing = MatchCasing.CaseInsensitive })
            .Where(f => !f.Name.StartsWith('.') && f.Extension.Equals(SavedWorkspaceNames.FileExtension, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string RequireExisting(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        // Looked up case-insensitively, like every name here, also where the file system is case-sensitive.
        var path = name.Length == 0 || name.IndexOfAny(['/', '\\', ':']) >= 0 ? null : ExistingPath(name);
        if (path is null)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"There is no saved workspace named '{name}'.");
        }

        return path;
    }

    private SemaphoreSlim Lock(string name) => _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));

    private async Task<(IReadOnlyList<string> Tables, string? Problem)> ReadTablesAsync(string name, FileInfo file, CancellationToken cancellationToken)
    {
        var key = new CacheKey(file.Length, file.LastWriteTimeUtc.Ticks);
        if (_tables.TryGetValue(name, out var cached) && cached.Key == key)
        {
            return (cached.Tables, cached.Problem);
        }

        // A save or open of this name is running: report what is known instead of waiting.
        var gate = Lock(name);
        if (!await gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            return cached is null ? ([], "In use by a save or open right now.") : (cached.Tables, cached.Problem);
        }

        try
        {
            var (tables, problem) = await Task.Run(() => Probe(file.FullName, name), cancellationToken).ConfigureAwait(false);
            _tables[name] = new CachedTables(key, tables, problem);
            return (tables, problem);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads the table names of one file without trusting it (see the remarks).</summary>
    private (IReadOnlyList<string> Tables, string? Problem) Probe(string path, string name)
    {
        try
        {
            DuckDbFile.CheckHeader(path, name);
        }
        catch (LocalMcpException ex)
        {
            return ([], ex.Message);
        }

        var settings = new WorkspaceEngineSettings { MemoryLimit = DuckDbSql.Memory(64L * 1024 * 1024), Threads = 1 };
        var tempDirectory = Path.Combine(Directory, ".probe");
        DuckDBConnection? connection = null;
        try
        {
            connection = DuckDbEngine.OpenFileMode(":memory:", tempDirectory, 16L * 1024 * 1024, settings, DuckDbEngine.AllowedFor(path));
            var alias = "local_mcp_probe_" + Guid.NewGuid().ToString("N");
            DuckDbSql.Execute(connection, $"ATTACH {DuckDbSql.Literal(path)} AS {DuckDbSql.Identifier(alias)} (READ_ONLY)");
            var tables = DuckDbWorkspace.BaseTables(connection, alias)
                .Select(t => string.Equals(t.Schema, "main", StringComparison.Ordinal) ? t.Name : t.Schema + "." + t.Name)
                .ToList();
            DuckDbSql.Execute(connection, $"DETACH {DuckDbSql.Identifier(alias)}");
            return (tables, null);
        }
        catch (DuckDBException ex)
        {
            var message = ex.Message.Replace(path, name + SavedWorkspaceNames.FileExtension, StringComparison.OrdinalIgnoreCase)
                .Replace(Directory, "<saved workspaces>", StringComparison.OrdinalIgnoreCase);
            return ([], $"Could not be read as a DuckDB database: {message}");
        }
        finally
        {
            if (connection is not null)
            {
                DuckDbEngine.CloseSafely(connection);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed at the next start.
        }
    }

    private readonly record struct CacheKey(long Length, long WriteTicks);

    private sealed record CachedTables(CacheKey Key, IReadOnlyList<string> Tables, string? Problem);

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
