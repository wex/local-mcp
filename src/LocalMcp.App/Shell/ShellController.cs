namespace LocalMcp.App.Shell;

/// <summary>
/// What any part of the app may ask of the shell, for example a feature that needs the user's
/// attention bringing the window up.
/// </summary>
public interface IShellCommands
{
    /// <summary>Shows, restores and activates the main window.</summary>
    void ShowMainWindow();

    /// <summary>Ends the app: stops the host and every session (SPEC 4.2).</summary>
    void Exit();
}

/// <summary>What closing the main window does.</summary>
public enum WindowCloseAction
{
    /// <summary>The app is exiting: let the window close.</summary>
    Close,

    /// <summary>Hide the window; the app keeps running in the tray.</summary>
    HideToTray,

    /// <summary>Hide the window and tell the user, once, that the app is still in the tray.</summary>
    HideToTrayWithHint,
}

/// <summary>
/// Shell decisions that need no window: the lifetime state and close-to-tray. The window glue
/// (<see cref="ShellHost"/>) and the app subscribe to its requests.
/// </summary>
public sealed class ShellController : IShellCommands
{
    private readonly ShellSettingsStore _settings;
    private int _exiting;

    public ShellController(ShellSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <summary>Raised when the main window should be shown. Handlers run on the caller's thread.</summary>
    public event EventHandler? ShowMainWindowRequested;

    /// <summary>Raised once, when the user asks to exit.</summary>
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

    /// <summary>Decides what closing the main window does. The tray notice is given only once per user.</summary>
    public WindowCloseAction OnMainWindowClosing()
    {
        if (IsExiting)
        {
            return WindowCloseAction.Close;
        }

        if (_settings.Load().TrayHintShown)
        {
            return WindowCloseAction.HideToTray;
        }

        _settings.Update(s => s with { TrayHintShown = true });
        return WindowCloseAction.HideToTrayWithHint;
    }
}
