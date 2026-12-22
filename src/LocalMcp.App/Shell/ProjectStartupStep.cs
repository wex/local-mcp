using System.IO;
using System.Windows;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Shell;

/// <summary>The message boxes of a start-up step, behind an interface so the decisions can be tested.</summary>
public interface IStartupPrompt
{
    /// <summary>Tells the user why the app cannot start.</summary>
    void ShowError(string message);

    /// <summary>Warns the user and asks whether to go on. True continues.</summary>
    bool ConfirmWarning(string message);
}

/// <summary>The real <see cref="IStartupPrompt"/>: message boxes without an owner, since no window exists yet.</summary>
internal sealed class MessageBoxStartupPrompt : IStartupPrompt
{
    public void ShowError(string message) =>
        MessageBox.Show(message, MainWindowViewModel.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);

    public bool ConfirmWarning(string message) =>
        MessageBox.Show(message, MainWindowViewModel.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}

/// <summary>
/// The checks of a portable copy's project folder (PLAN 7j), run before the host starts: the
/// copy is not in a temporary folder, the folder is writable, nobody else has the project open, the project file can be read, and the
/// user knows when a newer local-mcp has opened it. In an installed copy the step does nothing.
/// </summary>
/// <remarks>
/// The order matters: nothing is written into the folder (completing <c>project.json</c>
/// included) before the lock is held. The lock is kept until the step is disposed with the host,
/// which is when the process ends.
/// </remarks>
public sealed class ProjectStartupStep : IStartupStep, IDisposable
{
    private readonly AppPaths _paths;
    private readonly IProjectStore _store;
    private readonly IProjectFolder _folder;
    private readonly IStartupPrompt _prompt;
    private readonly ProjectLockOwner _owner;
    private readonly string _appVersion;
    private readonly IReadOnlyList<string> _temporaryFolders;
    private IDisposable? _lock;

    public ProjectStartupStep(AppPaths paths, IProjectStore store, IProjectFolder folder, IStartupPrompt prompt)
        : this(paths, store, folder, prompt, ProjectLockOwner.Current(), AppVersion.Current, TemporaryFolders())
    {
    }

    /// <param name="paths">Where the app keeps its files; the step acts only on a portable copy.</param>
    /// <param name="store">The project.</param>
    /// <param name="folder">The file system.</param>
    /// <param name="prompt">The message boxes.</param>
    /// <param name="owner">Written into the lock file.</param>
    /// <param name="appVersion">This app's version, recorded as the one that last opened the project.</param>
    internal ProjectStartupStep(AppPaths paths, IProjectStore store, IProjectFolder folder, IStartupPrompt prompt, ProjectLockOwner owner, string appVersion, IReadOnlyList<string>? temporaryFolders = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);
        _paths = paths;
        _store = store;
        _folder = folder;
        _prompt = prompt;
        _owner = owner;
        _appVersion = appVersion;
        _temporaryFolders = temporaryFolders ?? [];
    }

    public int Order => 100;

    /// <summary>Whether this process holds the project's lock.</summary>
    public bool HoldsLock => _lock is not null;

    public Task<bool> RunAsync(CancellationToken cancellationToken) => Task.FromResult(Run());

    /// <summary>Runs the checks. False ends the app; the user has been told why.</summary>
    public bool Run()
    {
        if (!_paths.IsPortable || HoldsLock)
        {
            return true;
        }

        if (Open())
        {
            return true;
        }

        ReleaseLock();
        return false;
    }

    public void Dispose() => ReleaseLock();

    /// <summary>
    /// The folders Windows and archive programs unpack into for a moment. A program started from
    /// inside a zip runs from one of them when the archive program unpacks the whole zip there;
    /// the folder is writable, so the next check would pass, and it is emptied later.
    /// </summary>
    internal static IReadOnlyList<string> TemporaryFolders()
    {
        var folders = new List<string> { Path.GetTempPath() };
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!string.IsNullOrEmpty(local))
        {
            folders.Add(Path.Combine(local, "Temp"));
        }

        return folders;
    }

    internal static bool IsInside(string folder, string parent)
    {
        if (string.IsNullOrWhiteSpace(parent) || !Path.IsPathFullyQualified(parent))
        {
            return false;
        }

        var inner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var outer = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return inner.Length > outer.Length
            && inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase)
            && inner[outer.Length] is '\\' or '/';
    }

    private bool Open()
    {
        var project = _paths.ProjectDirectory!;
        var root = _paths.PortableRoot!;
        if (_temporaryFolders.Any(temp => IsInside(root, temp)))
        {
            _prompt.ShowError(T.Format("Shell.ProjectInTemporaryFolder", root));
            return false;
        }

        try
        {
            _folder.ProbeWritable(project);
            var attempt = _folder.TryLock(Path.Combine(project, PortableLayout.LockFile), _owner);
            if (attempt.Lock is null)
            {
                _prompt.ShowError(attempt.HeldBy is { } holder
                    ? T.Format("Shell.ProjectLockedBy", project, holder.User, holder.Computer)
                    : T.Format("Shell.ProjectLocked", project));
                return false;
            }

            _lock = attempt.Lock;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _prompt.ShowError(T.Format("Shell.ProjectNotWritable", project, ex.Message));
            return false;
        }

        try
        {
            // The first read completes a freshly unpacked project.json, now that the lock is held.
            var info = _store.Current
                ?? throw new InvalidOperationException("A portable copy has no project.");
            if (AppVersion.IsNewer(info.LastOpenedBy, _appVersion)
                && !_prompt.ConfirmWarning(T.Format("Shell.ProjectNewerVersion", info.Name, info.LastOpenedBy, _appVersion)))
            {
                return false;
            }

            _store.MarkOpened(_appVersion);
            return true;
        }
        catch (LocalMcpException ex)
        {
            _prompt.ShowError(T.Format("Shell.ProjectNotOpened", CoreText.ForUser(ex)));
            return false;
        }
    }

    private void ReleaseLock()
    {
        _lock?.Dispose();
        _lock = null;
    }
}
