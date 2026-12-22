using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Tunnel;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell.Tray;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Shell;

/// <summary>
/// One entry of the tray menu. A separator has no text and no command; a line with text and no
/// command is information only (shown greyed out).
/// </summary>
public sealed record TrayMenuItem(string Text, ICommand? Command, bool IsDefault = false, bool IsChecked = false)
{
    /// <summary>A line that only informs, such as the tunnel status.</summary>
    public bool IsInfo => Command is null && Text.Length > 0;

    public static TrayMenuItem Separator { get; } = new(string.Empty, null);

    public bool IsSeparator => Command is null && Text.Length == 0;
}

/// <summary>
/// The tray icon's state and menu: Open, Pause/Resume, Remote access with the tunnel's status
/// (decision 0002, 4), Start with Windows (not in a portable copy), Exit. The menu is rebuilt
/// each time it opens, so its labels always match the current state.
/// </summary>
public sealed class TrayMenuViewModel : IDisposable
{
    /// <summary>The checked item shown while remote access is on; choosing it turns remote access off.</summary>
    public static string RemoteAccessText => T.Get("Tray.RemoteAccess");

    /// <summary>The item shown while remote access is set up but off; it opens the Clients page.</summary>
    public static string TurnOnRemoteAccessText => T.Get("Tray.TurnOnRemoteAccess");

    private readonly IShellCommands _shell;
    private readonly PauseSwitchViewModel _pause;
    private readonly StartWithWindowsViewModel _startWithWindows;
    private readonly IRemoteAccessSettings? _remote;
    private readonly IRemoteAccessPage? _remotePage;
    private readonly IPairingWindow? _pairing;
    private readonly ITunnelService? _tunnel;
    private readonly ProjectCaption? _project;
    private readonly SynchronizationContext? _context;

    /// <param name="shell">Shows the main window and exits.</param>
    /// <param name="pause">The pause switch.</param>
    /// <param name="startWithWindows">The Run key switch.</param>
    /// <param name="remoteAccess">Remote access settings (WP 5A); without them the menu has no remote access item.</param>
    /// <param name="remotePage">Opens the page where remote access is turned on; without it the main window opens.</param>
    /// <param name="pairing">The OAuth pairing window, closed when remote access is turned off.</param>
    /// <param name="tunnel">The tunnel local-mcp runs (WP 6A); its status is a line of the menu while a provider is set.</param>
    /// <param name="project">Names a portable copy's project in the tooltip (PLAN 7j).</param>
    public TrayMenuViewModel(
        IShellCommands shell,
        PauseSwitchViewModel pause,
        StartWithWindowsViewModel startWithWindows,
        IRemoteAccessSettings? remoteAccess = null,
        IRemoteAccessPage? remotePage = null,
        IPairingWindow? pairing = null,
        ITunnelService? tunnel = null,
        ProjectCaption? project = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(startWithWindows);
        _shell = shell;
        _pause = pause;
        _startWithWindows = startWithWindows;
        _remote = remoteAccess;
        _remotePage = remotePage;
        _pairing = pairing;
        _tunnel = tunnel;
        _project = project;

        // Created on the UI thread in the app; settings changes from other threads are posted there.
        _context = SynchronizationContext.Current;

        OpenCommand = new RelayCommand(_shell.ShowMainWindow);
        ExitCommand = new RelayCommand(_shell.Exit);
        TurnOffRemoteAccessCommand = new AsyncRelayCommand(TurnOffRemoteAccessAsync);
        OpenRemoteAccessCommand = new RelayCommand(OpenRemoteAccess);
        _pause.PropertyChanged += OnPausePropertyChanged;
        if (_remote is not null)
        {
            _remote.Changed += OnRemoteChanged;
        }

        if (_tunnel is not null)
        {
            _tunnel.StatusChanged += OnRemoteChanged;
        }

        if (_project is not null)
        {
            _project.Changed += OnRemoteChanged;
        }
    }

    /// <summary>Raised when <see cref="ToolTip"/> or <see cref="IsPaused"/> changed, so the icon must be redrawn.</summary>
    public event EventHandler? AppearanceChanged;

    /// <summary>The action of a left click on the icon.</summary>
    public ICommand OpenCommand { get; }

    public ICommand ExitCommand { get; }

    /// <summary>The kill switch: turns remote access off at once, with no question.</summary>
    public IAsyncRelayCommand TurnOffRemoteAccessCommand { get; }

    /// <summary>Opens the Clients page, where remote access is turned on.</summary>
    public ICommand OpenRemoteAccessCommand { get; }

    public bool IsPaused => _pause.IsPaused;

    /// <summary>Remote access is set up (a public URL is saved), so the tray offers its switch.</summary>
    public bool IsRemoteAccessConfigured => _remote?.Current.PublicBaseUrl is not null;

    public bool IsRemoteAccessOn => _remote?.Current.Enabled == true;

    /// <summary>"local-mcp: Running"; in a portable copy with the project's name in front, "Sales (portable) - local-mcp: Running".</summary>
    public string ToolTip
    {
        get
        {
            var status = T.Format(IsRemoteAccessOn ? "Tray.ToolTipRemoteOn" : "Tray.ToolTip", _pause.StatusText);
            return _project?.ToolTip(status) ?? status;
        }
    }

    /// <summary>"Tunnel: Online at ..." while local-mcp runs a tunnel (a provider other than manual), otherwise null.</summary>
    public string? TunnelText => _tunnel?.Status is { } status && status.Provider != TunnelProvider.Manual && status.State != TunnelState.Manual
        ? T.Format("Tray.TunnelLine", TunnelViewModel.Describe(status, IsRemoteAccessOn).Text)
        : null;

    /// <summary>The menu as it should look right now.</summary>
    public IReadOnlyList<TrayMenuItem> BuildMenu()
    {
        // Not offered in a portable copy (PLAN 7j): no item, and the Run key is not even read.
        var offersStartWithWindows = _startWithWindows.IsOffered;
        if (offersStartWithWindows)
        {
            _startWithWindows.Refresh();
        }

        var items = new List<TrayMenuItem>
        {
            new(T.Get("Tray.Open"), OpenCommand, IsDefault: true),
            TrayMenuItem.Separator,
            new(_pause.ToggleText, _pause.ToggleCommand),
        };

        if (IsRemoteAccessConfigured)
        {
            items.Add(IsRemoteAccessOn
                ? new TrayMenuItem(RemoteAccessText, TurnOffRemoteAccessCommand, IsChecked: true)
                : new TrayMenuItem(TurnOnRemoteAccessText, OpenRemoteAccessCommand));
        }

        if (TunnelText is { } tunnel)
        {
            items.Add(new TrayMenuItem(tunnel, null));
        }

        if (offersStartWithWindows)
        {
            items.Add(new(T.Get("Tray.StartWithWindows"), _startWithWindows.ToggleCommand, IsChecked: _startWithWindows.IsEnabled));
        }

        items.Add(TrayMenuItem.Separator);
        items.Add(new(T.Get("Tray.Exit"), ExitCommand));
        return items;
    }

    public void Dispose()
    {
        _pause.PropertyChanged -= OnPausePropertyChanged;
        if (_remote is not null)
        {
            _remote.Changed -= OnRemoteChanged;
        }

        if (_tunnel is not null)
        {
            _tunnel.StatusChanged -= OnRemoteChanged;
        }

        if (_project is not null)
        {
            _project.Changed -= OnRemoteChanged;
        }
    }

    private async Task TurnOffRemoteAccessAsync()
    {
        if (_remote is null || !_remote.Current.Enabled)
        {
            return;
        }

        _pairing?.Close();
        try
        {
            await _remote.SaveAsync(_remote.Current with { Enabled = false }).ConfigureAwait(true);
        }
        catch (LocalMcpException)
        {
            // The settings could not be saved: show the page, which reports the problem.
            OpenRemoteAccess();
        }
    }

    private void OpenRemoteAccess()
    {
        if (_remotePage is null)
        {
            _shell.ShowMainWindow();
        }
        else
        {
            _remotePage.Show();
        }
    }

    private void OnPausePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PauseSwitchViewModel.IsPaused))
        {
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnRemoteChanged(object? sender, EventArgs e)
    {
        if (_context is null || SynchronizationContext.Current == _context)
        {
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _context.Post(_ => AppearanceChanged?.Invoke(this, EventArgs.Empty), null);
        }
    }
}
