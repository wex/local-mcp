namespace LocalMcp.App.Shell;

/// <summary>
/// What any part of the app may ask of the shell, for example a feature that needs the user's
/// attention bringing the window up.
/// </summary>
public interface IShellCommands
{
    /// <summary>Shows, restores and activates the main window, also when it is hidden in the tray.</summary>
    void ShowMainWindow();

    /// <summary>Ends the app: stops the host and every session (SPEC 4.2).</summary>
    void Exit();
}

/// <summary>
/// Shell decisions that need no window: the lifetime state, closing the main window and
/// minimizing it (SPEC 4.2). The window glue (<see cref="MainWindowPresenter"/>,
/// <see cref="ShellHost"/>) and the app subscribe to its requests.
/// </summary>
public sealed class ShellController : IShellCommands
{
    private int _exiting;

    /// <summary>Raised when the main window should be shown. Handlers run on the caller's thread.</summary>
    public event EventHandler? ShowMainWindowRequested;

    /// <summary>Raised once, when the user asks to exit. Handlers run on the caller's thread.</summary>
    public event EventHandler? ExitRequested;

    public bool IsExiting => Volatile.Read(ref _exiting) != 0;

    public void ShowMainWindow()
    {
        if (!IsExiting)
        {
            ShowMainWindowRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Exit()
    {
        if (Interlocked.Exchange(ref _exiting, 1) == 0)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Marks the app as exiting without raising <see cref="ExitRequested"/> (Windows is ending the session).</summary>
    public void MarkExiting() => Interlocked.Exchange(ref _exiting, 1);

    /// <summary>
    /// The user closed the main window (the X, Alt+F4, the system menu): the app exits at once,
    /// exactly like the tray's "Exit", without asking. A no-op when the app is already exiting,
    /// for example because Windows is ending the session or the exit itself closed the window.
    /// </summary>
    public void OnMainWindowClosed() => Exit();

    /// <summary>
    /// Decides what minimizing the main window does: true hides the window and its taskbar
    /// button, leaving the tray icon to bring it back. False once the app is exiting.
    /// </summary>
    public bool OnMainWindowMinimized() => !IsExiting;
}
