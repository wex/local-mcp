using System.Windows;

namespace LocalMcp.App.Shell;

/// <summary>
/// Window glue for the main window (SPEC 4.2): creates it on first show, hides it and its
/// taskbar button when it is minimized (the tray icon brings it back), and turns closing it into
/// the app's exit. The decisions live in <see cref="ShellController"/>. Create, use and dispose
/// it on the UI thread.
/// </summary>
internal sealed class MainWindowPresenter : IDisposable
{
    private readonly Func<Window> _create;
    private readonly ShellController _controller;

    private Window? _window;
    private WindowState _restoreState = WindowState.Normal;

    /// <param name="create">Creates the main window; called on the first show only.</param>
    /// <param name="controller">Decides what closing and minimizing do.</param>
    public MainWindowPresenter(Func<Window> create, ShellController controller)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(controller);
        _create = create;
        _controller = controller;
    }

    /// <summary>The main window, or null before the first show and after it was closed.</summary>
    public Window? Window => _window;

    /// <summary>
    /// Shows, restores and activates the main window, creating it on the first call. Works from
    /// the hidden-minimized state: the window comes back in the state it had before minimizing.
    /// </summary>
    public void Show()
    {
        var window = GetOrCreateWindow();
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = _restoreState;
        }

        window.Activate();

        // Activate alone may only flash the taskbar button when another process had the focus.
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    /// <summary>Closes the window without treating it as the user's request to exit.</summary>
    public void Dispose()
    {
        var window = Detach();
        window?.Close();
    }

    private Window GetOrCreateWindow()
    {
        if (_window is null)
        {
            _window = _create();
            _restoreState = _window.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            _window.StateChanged += OnStateChanged;
            _window.Closed += OnClosed;
        }

        return _window;
    }

    private Window? Detach()
    {
        var window = _window;
        if (window is not null)
        {
            window.StateChanged -= OnStateChanged;
            window.Closed -= OnClosed;
            _window = null;
        }

        return window;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_window is not { } window)
        {
            return;
        }

        if (window.WindowState != WindowState.Minimized)
        {
            _restoreState = window.WindowState;
            return;
        }

        if (_controller.OnMainWindowMinimized())
        {
            // Hiding removes the taskbar button too; the tray icon is how the user gets back.
            window.Hide();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        // Forget the window first: the exit that follows disposes the shell, which must not
        // close a window that is already closed.
        Detach();

        // Closing is exiting (SPEC 4.2). The exit handler only starts stopping the host and
        // awaits it, so the dispatcher keeps running while sessions end.
        _controller.OnMainWindowClosed();
    }
}
