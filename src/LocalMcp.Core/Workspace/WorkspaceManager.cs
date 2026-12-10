using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// One DuckDB workspace per MCP session (WP 2A, SPEC 9.2). Each workspace lives in its own
/// randomly named directory under <see cref="AppPaths.WorkspacesDirectory"/>; closing the
/// session closes the database and deletes the directory. Also the
/// <see cref="ISessionObserver"/> that does so when the server reports a session's end.
/// Each workspace is created with the workspace settings current at that moment
/// (<see cref="IWorkspaceSettings"/>); changing them later does not affect open workspaces.
/// </summary>
internal sealed partial class WorkspaceManager : IWorkspaceManager, ISessionObserver, IAsyncDisposable, IDisposable
{
    private readonly AppPaths _paths;
    private readonly IWorkspaceSettings _settings;
    private readonly WorkspaceEngineSettings? _engine;
    private readonly ISqlPreparer _preparer;
    private readonly IPauseState _pause;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SavedWorkspaceStore _saved;
    private readonly ConcurrentDictionary<string, Lazy<Task<DuckDbWorkspace>>> _workspaces = new(StringComparer.Ordinal);

    /// <summary>Directory names in use or being created; the orphan clean-up leaves them alone.</summary>
    private readonly ConcurrentDictionary<string, byte> _owned = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="settings">
    /// Read when a workspace is created: a new workspace takes <see cref="IWorkspaceSettings.Current"/>,
    /// open workspaces keep the settings they started with.
    /// </param>
    public WorkspaceManager(
        AppPaths paths,
        IWorkspaceSettings settings,
        ISqlPreparer preparer,
        IPauseState pause,
        TimeProvider time,
        ILogger<WorkspaceManager>? logger = null)
        : this(paths, settings, null, preparer, pause, time, logger)
    {
    }

    /// <summary>
    /// For tests: <paramref name="engine"/>, when given, replaces the engine settings derived from
    /// the options (memory, threads) with fixed test knobs such as a low memory limit.
    /// </summary>
    internal WorkspaceManager(
        AppPaths paths,
        IWorkspaceSettings settings,
        WorkspaceEngineSettings? engine,
        ISqlPreparer preparer,
        IPauseState pause,
        TimeProvider time,
        ILogger<WorkspaceManager>? logger = null)
    {
        _paths = paths;
        _settings = settings;
        _engine = engine;
        _preparer = preparer;
        _pause = pause;
        _time = time;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _saved = new SavedWorkspaceStore(paths, settings);
    }

    public async Task<IWorkspace> GetAsync(string sessionId, CancellationToken cancellationToken) =>
        await GetWorkspaceAsync(sessionId, cancellationToken).ConfigureAwait(false);

    private async Task<DuckDbWorkspace> GetWorkspaceAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            throw new ArgumentException("A session id is required.", nameof(sessionId));
        }

        var lazy = _workspaces.GetOrAdd(sessionId, id => new Lazy<Task<DuckDbWorkspace>>(() => CreateAsync(id)));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (lazy.Value.IsFaulted)
        {
            // Do not cache a failed open: the next call tries again.
            _workspaces.TryRemove(new KeyValuePair<string, Lazy<Task<DuckDbWorkspace>>>(sessionId, lazy));
            var error = lazy.Value.Exception!.InnerException!;
            LogOpenFailed(_logger, error, sessionId);
            throw error as LocalMcpException
                ?? new LocalMcpException(ErrorCode.Internal, "The workspace could not be opened; see the app log.", error);
        }
    }

    public async ValueTask CloseAsync(string sessionId)
    {
        if (sessionId is null || !_workspaces.TryRemove(sessionId, out var lazy))
        {
            return;
        }

        try
        {
            var workspace = await lazy.Value.ConfigureAwait(false);
            await workspace.DisposeAsync().ConfigureAwait(false);
            await DeleteDirectoryAsync(workspace.Directory).ConfigureAwait(false);
            _owned.TryRemove(Path.GetFileName(workspace.Directory), out _);
        }
        catch (Exception e)
        {
            // Never throws (contract); a directory that could not be deleted is an orphan for the next start.
            LogCloseFailed(_logger, e, sessionId);
        }
    }

    public ValueTask SessionEndedAsync(string sessionId) => CloseAsync(sessionId);

    public ISavedWorkspaces Saved => _saved;

    public Task<WorkspaceSaveResult> SaveAsync(string sessionId, SavedWorkspaceLocation target, bool overwrite, CancellationToken cancellationToken) =>
        SaveAsync(sessionId, target, overwrite, mayReplace: null, cancellationToken);

    public async Task<WorkspaceSaveResult> SaveAsync(string sessionId, SavedWorkspaceLocation target, bool overwrite, Func<SavedWorkspaceInfo, bool>? mayReplace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var started = _time.GetTimestamp();
        if (target.Name is { } name)
        {
            SavedWorkspaceStore.RequireName(name);
            var workspace = await GetWorkspaceAsync(sessionId, cancellationToken).ConfigureAwait(false);
            using var lease = await _saved.AcquireAsync(name, workspace.Options.FileTimeout, cancellationToken).ConfigureAwait(false);
            var existing = _saved.ExistingPath(name);
            var final = existing ?? _saved.PathFor(name);
            var exists = existing is not null;
            if (exists && !overwrite)
            {
                throw new LocalMcpException(
                    ErrorCode.Usage,
                    $"A saved workspace named '{_saved.ActualName(final)}' already exists. Pass overwrite true to replace it, or choose another name (list_saved_workspaces shows the names).");
            }

            if (exists && mayReplace is not null && !mayReplace(await _saved.DescribeHeldAsync(final, cancellationToken).ConfigureAwait(false)))
            {
                throw SavedWorkspaceRefusals.MayNotReplace(_saved.ActualName(final));
            }

            var cap = _saved.MaxTotalBytes;
            var others = _saved.TotalBytes(except: name);
            LocalMcpException Full(Exception? inner) => new(
                ErrorCode.LimitExceeded,
                $"The saved workspaces would exceed their total size limit set in the app ({WorkspaceSettingsRules.FormatBytes(cap)}; {WorkspaceSettingsRules.FormatBytes(others)} used by other saved workspaces). Ask the user to delete saved workspaces they no longer need on the Workspace page, or drop tables before saving.",
                inner);
            if (others >= cap)
            {
                throw Full(null);
            }

            var temp = _saved.NewTempPath(name);
            try
            {
                var saved = await workspace.SaveToFileAsync(temp, name, cap - others, Full, cancellationToken).ConfigureAwait(false);
                try
                {
                    // The old record goes first: a crash before the new one is written leaves the
                    // tables of unknown origin, never attributed to the old file's profiles.
                    SavedWorkspaceSources.Delete(SavedWorkspaceSources.PathFor(final));
                    File.Move(temp, final, overwrite: exists);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new LocalMcpException(ErrorCode.Internal, $"The saved workspace '{name}' could not be written; see the app log.", ex);
                }

                SavedWorkspaceStore.WriteSources(final, saved.Sources);
                _saved.Saved(name);
                return new WorkspaceSaveResult(saved.Tables, DuckDbWorkspace.FileSize(final), ElapsedMs(started));
            }
            finally
            {
                _saved.ReleaseTemp(temp);
            }
        }

        var file = target.File!;
        var workspaceForFile = await GetWorkspaceAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var path = Path.GetFullPath(file.FullPath);
        var display = DuckDbWorkspace.AgentPath(file, path);
        var tempFile = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var savedToFile = await workspaceForFile.SaveToFileAsync(
                tempFile,
                display,
                maxBytes: null,
                inner => new LocalMcpException(ErrorCode.LimitExceeded, "The file grew past its limit.", inner),
                cancellationToken).ConfigureAwait(false);
            try
            {
                // Replace an existing file only when the resolver saw it and the agent asked.
                File.Move(tempFile, path, overwrite: file.Overwrite);
            }
            catch (IOException ex) when (!file.Overwrite && File.Exists(path))
            {
                throw new LocalMcpException(
                    ErrorCode.Usage,
                    $"'{display}' was created by someone else while the save ran. Pass overwrite true to replace it, or choose another name.",
                    ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"'{display}' could not be written.", ex);
            }

            return new WorkspaceSaveResult(savedToFile.Tables, DuckDbWorkspace.FileSize(path), ElapsedMs(started));
        }
        finally
        {
            foreach (var leftover in DuckDbEngine.AllowedFor(tempFile))
            {
                TryDeleteFile(leftover);
            }
        }
    }

    public Task<WorkspaceOpenResult> OpenAsync(string sessionId, SavedWorkspaceLocation source, bool replace, CancellationToken cancellationToken) =>
        OpenAsync(sessionId, source, replace, mayOpen: null, cancellationToken);

    public async Task<WorkspaceOpenResult> OpenAsync(string sessionId, SavedWorkspaceLocation source, bool replace, Func<SavedWorkspaceInfo, bool>? mayOpen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var started = _time.GetTimestamp();
        if (source.Name is { } name)
        {
            SavedWorkspaceStore.RequireName(name);
            var workspace = await GetWorkspaceAsync(sessionId, cancellationToken).ConfigureAwait(false);
            using var lease = await _saved.AcquireAsync(name, workspace.Options.FileTimeout, cancellationToken).ConfigureAwait(false);
            var path = _saved.ExistingPath(name) ?? throw SavedWorkspaceRefusals.NotFound(name);

            // Read under the lock: the sources checked are those of the file that is opened.
            var info = await _saved.DescribeHeldAsync(path, cancellationToken).ConfigureAwait(false);
            if (mayOpen is not null && !mayOpen(info))
            {
                throw SavedWorkspaceRefusals.NotFound(name);
            }

            RequireFits(DuckDbWorkspace.FileSize(path), name, workspace);
            DuckDbFile.CheckHeader(path, name);
            var tables = await workspace.OpenFromFileAsync(path, name, replace, table => TableOrigin.From(info.SourceOf(table)), cancellationToken).ConfigureAwait(false);
            return new WorkspaceOpenResult(tables, ElapsedMs(started));
        }

        // A file from a shared folder is copied first into the session's own directory: DuckDB
        // then reads a private file that cannot change underneath, and no WAL or other file next
        // to the user's file is ever opened.
        var file = source.File!;
        var target = await GetWorkspaceAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var display = DuckDbWorkspace.AgentPath(file, Path.GetFullPath(file.FullPath));
        var copy = Path.Combine(target.Directory, "open-" + Guid.NewGuid().ToString("N") + SavedWorkspaceNames.FileExtension);
        try
        {
            await CopyBoundedAsync(file.FullPath, copy, display, target, cancellationToken).ConfigureAwait(false);
            DuckDbFile.CheckHeader(copy, display);
            var tables = await target.OpenFromFileAsync(copy, display, replace, _ => TableOrigin.Unknown, cancellationToken).ConfigureAwait(false);
            return new WorkspaceOpenResult(tables, ElapsedMs(started));
        }
        finally
        {
            foreach (var leftover in DuckDbEngine.AllowedFor(copy))
            {
                TryDeleteFile(leftover);
            }
        }
    }

    public async Task CleanUpOrphansAsync(CancellationToken cancellationToken)
    {
        // Saved workspaces live in their own folder and are never removed; only the temporary
        // files of saves that did not finish are.
        _saved.CleanUpTempFiles();

        var root = _paths.WorkspacesDirectory;
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_owned.ContainsKey(Path.GetFileName(entry)))
            {
                continue;
            }

            try
            {
                if (Directory.Exists(entry))
                {
                    await DeleteDirectoryAsync(entry).ConfigureAwait(false);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogOrphanFailed(_logger, e, entry);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sessionId in _workspaces.Keys.ToList())
        {
            await CloseAsync(sessionId).ConfigureAwait(false);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task<DuckDbWorkspace> CreateAsync(string sessionId)
    {
        var name = Guid.NewGuid().ToString("N");
        _owned[name] = 0;
        try
        {
            var directory = Path.Combine(_paths.WorkspacesDirectory, name);
            var options = _settings.Current;
            var engine = _engine ?? WorkspaceEngineSettings.FromOptions(options);
            return await DuckDbWorkspace.CreateAsync(sessionId, directory, options, engine, _preparer, _pause, _time, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            _owned.TryRemove(name, out _);
            throw;
        }
    }

    /// <summary>Fails with <see cref="ErrorCode.LimitExceeded"/> when a file is larger than the workspace may become.</summary>
    private static void RequireFits(long bytes, string display, DuckDbWorkspace workspace)
    {
        if (bytes > workspace.Options.MaxBytesPerWorkspace)
        {
            throw new LocalMcpException(
                ErrorCode.LimitExceeded,
                $"'{display}' ({WorkspaceSettingsRules.FormatBytes(bytes)}) is larger than the workspace size limit set in the app ({WorkspaceSettingsRules.FormatBytes(workspace.Options.MaxBytesPerWorkspace)}).");
        }
    }

    /// <summary>
    /// Copies a file from a shared folder to <paramref name="copy"/>, refusing one larger than
    /// the workspace may become, within the import/export timeout.
    /// </summary>
    private async Task CopyBoundedAsync(string source, string copy, string display, DuckDbWorkspace workspace, CancellationToken cancellationToken)
    {
        var limit = workspace.Options.MaxBytesPerWorkspace;
        using var timeout = new CancellationTokenSource(workspace.Options.FileTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, _pause.RunningToken);
        try
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
            RequireFits(input.Length, display, workspace);
            await using var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
            var buffer = new byte[1 << 16];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
                RequireFits(total, display, workspace);
                await output.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw _pause.RunningToken.IsCancellationRequested
                ? new LocalMcpException(ErrorCode.Paused, "The user paused the server; opening the file was cancelled.", ex)
                : new LocalMcpException(ErrorCode.Timeout, $"Reading '{display}' did not finish in time.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"'{display}' could not be read.", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover in a session directory goes with the session; one in a shared folder is a hidden .tmp file.
        }
    }

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;

    /// <summary>Deletes a directory, retrying briefly: Windows may hold a just-closed file for a moment.</summary>
    private async Task DeleteDirectoryAsync(string directory)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 10)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), _time).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not open the workspace of session {SessionId}.")]
    private static partial void LogOpenFailed(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the workspace of session {SessionId} failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the orphaned workspace {Path}.")]
    private static partial void LogOrphanFailed(ILogger logger, Exception exception, string path);
}
