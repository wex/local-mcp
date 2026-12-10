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
    }

    public async Task<IWorkspace> GetAsync(string sessionId, CancellationToken cancellationToken)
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

    public async Task CleanUpOrphansAsync(CancellationToken cancellationToken)
    {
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
