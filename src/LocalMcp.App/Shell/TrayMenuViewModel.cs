using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace LocalMcp.App.Shell;

/// <summary>One entry of the tray menu. A separator has no text and no command.</summary>
public sealed record TrayMenuItem(string Text, ICommand? Command, bool IsDefault = false, bool IsChecked = false)
{
    public static TrayMenuItem Separator { get; } = new(string.Empty, null);

    public bool IsSeparator => Command is null && Text.Length == 0;
}

/// <summary>
/// The tray icon's state and menu: Open, Pause/Resume, Start with Windows, Exit. The menu is
/// rebuilt each time it opens, so its labels always match the current state.
/// </summary>
public sealed class TrayMenuViewModel : IDisposable
{
    private readonly IShellCommands _shell;
    private readonly PauseSwitchViewModel _pause;
    private readonly StartWithWindowsViewModel _startWithWindows;

    public TrayMenuViewModel(IShellCommands shell, PauseSwitchViewModel pause, StartWithWindowsViewModel startWithWindows)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(startWithWindows);
        _shell = shell;
        _pause = pause;
        _startWithWindows = startWithWindows;

        OpenCommand = new RelayCommand(_shell.ShowMainWindow);
        ExitCommand = new RelayCommand(_shell.Exit);
        _pause.PropertyChanged += OnPausePropertyChanged;
    }

    /// <summary>Raised when <see cref="ToolTip"/> or <see cref="IsPaused"/> changed, so the icon must be redrawn.</summary>
    public event EventHandler? AppearanceChanged;

    /// <summary>The action of a left click on the icon.</summary>
    public ICommand OpenCommand { get; }

    public ICommand ExitCommand { get; }

    public bool IsPaused => _pause.IsPaused;

    public string ToolTip => $"local-mcp: {_pause.StatusText}";

    /// <summary>The menu as it should look right now.</summary>
    public IReadOnlyList<TrayMenuItem> BuildMenu()
    {
        _startWithWindows.Refresh();
        return
        [
            new TrayMenuItem("Open local-mcp", OpenCommand, IsDefault: true),
            TrayMenuItem.Separator,
            new TrayMenuItem(_pause.ToggleText, _pause.ToggleCommand),
            new TrayMenuItem("Start with Windows", _startWithWindows.ToggleCommand, IsChecked: _startWithWindows.IsEnabled),
            TrayMenuItem.Separator,
            new TrayMenuItem("Exit", ExitCommand),
        ];
    }

    public void Dispose() => _pause.PropertyChanged -= OnPausePropertyChanged;

    private void OnPausePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PauseSwitchViewModel.IsPaused))
        {
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
