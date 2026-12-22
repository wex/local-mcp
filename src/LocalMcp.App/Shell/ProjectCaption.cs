using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Shell;

/// <summary>
/// How the shell names the running copy (PLAN 7j): a portable copy shows its project's name and
/// says that it is portable, in the window title, the window's header and the tray tooltip. An
/// installed copy is "local-mcp" as always. Follows <see cref="IProjectStore.Changed"/>.
/// </summary>
public sealed class ProjectCaption : IDisposable
{
    private readonly AppPaths _paths;
    private readonly IProjectStore _store;

    public ProjectCaption(AppPaths paths, IProjectStore store)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(store);
        _paths = paths;
        _store = store;
        if (_paths.IsPortable)
        {
            _store.Changed += OnProjectChanged;
        }
    }

    /// <summary>Raised when the project's name may have changed, on the thread that changed it.</summary>
    public event EventHandler? Changed;

    public bool IsPortable => _paths.IsPortable;

    /// <summary>
    /// The project's name, or null in an installed copy. A project file that cannot be read (the
    /// start-up check refuses it, so only before that) gives the name the folder would give.
    /// </summary>
    public string? ProjectName
    {
        get
        {
            if (!_paths.IsPortable)
            {
                return null;
            }

            try
            {
                return _store.Current?.Name ?? ProjectStore.DefaultName(_paths.PortableRoot!);
            }
            catch (LocalMcpException)
            {
                return ProjectStore.DefaultName(_paths.PortableRoot!);
            }
        }
    }

    /// <summary>The main window's title: "local-mcp", or "Sales - local-mcp (portable)".</summary>
    public string WindowTitle => ProjectName is { } name ? T.Format("Shell.PortableTitle", name) : MainWindowViewModel.AppName;

    /// <summary>Shown next to the app's name in the window's header: "Sales (portable)"; null in an installed copy.</summary>
    public string? HeaderLabel => ProjectName is { } name ? T.Format("Shell.PortableLabel", name) : null;

    /// <summary>
    /// The tray tooltip: <paramref name="status"/> ("local-mcp: Running") as it is in an installed
    /// copy, otherwise with the project's name in front. Windows shows at most
    /// <paramref name="maxLength"/> characters of a tooltip, so a long name is cut, never the status.
    /// </summary>
    public string ToolTip(string status, int maxLength = 127)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (ProjectName is not { } name)
        {
            return status;
        }

        var text = T.Format("Tray.ToolTipPortable", name, status);
        var excess = text.Length - maxLength;
        if (excess <= 0)
        {
            return text;
        }

        // One more for the ellipsis; never split a surrogate pair.
        var keep = Math.Max(0, name.Length - excess - 1);
        if (keep > 0 && char.IsHighSurrogate(name[keep - 1]))
        {
            keep--;
        }

        return T.Format("Tray.ToolTipPortable", name[..keep].TrimEnd() + "…", status);
    }

    public void Dispose() => _store.Changed -= OnProjectChanged;

    private void OnProjectChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);
}
