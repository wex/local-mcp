using System.IO;
using System.Windows;
using LocalMcp.App.Shell.Tray;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LocalMcp.App.Shell;

/// <summary>
/// Window glue of the shell: the tray icon and the main window (through
/// <see cref="MainWindowPresenter"/>: closing exits, minimizing hides to the tray). The decisions
/// live in <see cref="ShellController"/> and the view models; this class only connects them to
/// Win32 and WPF. Create, use and dispose it on the UI thread.
/// </summary>
internal sealed partial class ShellHost : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly ShellController _controller;
    private readonly TrayMenuViewModel _tray;
    private readonly StartupRegistration _startup;
    private readonly ILogger<ShellHost> _logger;

    private NotifyIcon? _notifyIcon;
    private IconHandle? _runningIcon;
    private IconHandle? _pausedIcon;
    private MainWindowPresenter? _window;

    public ShellHost(
        IServiceProvider services,
        ShellController controller,
        TrayMenuViewModel tray,
        StartupRegistration startup,
        ILogger<ShellHost> logger)
    {
        _services = services;
        _controller = controller;
        _tray = tray;
        _startup = startup;
        _logger = logger;
    }

    /// <summary>Shows the tray icon and, unless <paramref name="minimized"/>, the main window.</summary>
    public void Start(bool minimized)
    {
        RepairStartupRegistration();

        _runningIcon = AppIcon.CreateTrayIcon(paused: false);
        _pausedIcon = AppIcon.CreateTrayIcon(paused: true);
        _notifyIcon = new NotifyIcon { MenuProvider = _tray.BuildMenu };
        _notifyIcon.Click += OnTrayClick;
        _tray.AppearanceChanged += OnTrayAppearanceChanged;
        UpdateTrayIcon();

        _controller.ShowMainWindowRequested += OnShowMainWindowRequested;

        if (!minimized)
        {
            ShowMainWindow();
        }
    }

    /// <summary>Shows, restores and activates the main window, also from the tray (hidden and minimized).</summary>
    public void ShowMainWindow()
    {
        // A request queued from another thread may arrive after the exit closed the window.
        if (_controller.IsExiting)
        {
            return;
        }

        _window ??= new MainWindowPresenter(CreateWindow, _controller);
        _window.Show();
    }

    public void Dispose()
    {
        _controller.ShowMainWindowRequested -= OnShowMainWindowRequested;
        _tray.AppearanceChanged -= OnTrayAppearanceChanged;

        _window?.Dispose();
        _window = null;

        _notifyIcon?.Dispose();
        _notifyIcon = null;
        _runningIcon?.Dispose();
        _pausedIcon?.Dispose();
    }

    private MainWindow CreateWindow()
    {
        var window = _services.GetRequiredService<MainWindow>();
        window.Icon = AppIcon.Render(64, paused: false);
        return window;
    }

    private void OnTrayClick(object? sender, EventArgs e) => _tray.OpenCommand.Execute(null);

    private void OnShowMainWindowRequested(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ShowMainWindow();
        }
        else
        {
            dispatcher.BeginInvoke(ShowMainWindow);
        }
    }

    private void OnTrayAppearanceChanged(object? sender, EventArgs e) => UpdateTrayIcon();

    private void UpdateTrayIcon()
    {
        var icon = _tray.IsPaused ? _pausedIcon : _runningIcon;
        if (_notifyIcon is not null && icon is not null)
        {
            _notifyIcon.Update(icon.DangerousGetHandle(), _tray.ToolTip);
        }
    }

    /// <summary>Does nothing in a portable copy, where "Start with Windows" is not offered (PLAN 7j).</summary>
    private void RepairStartupRegistration()
    {
        try
        {
            if (_startup.RepairIfStale())
            {
                LogStartupRepaired(_startup.Command);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            LogStartupRepairFailed(ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Start with Windows pointed at a missing executable; now {Command}.")]
    private partial void LogStartupRepaired(string command);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check the Start with Windows registration.")]
    private partial void LogStartupRepairFailed(Exception exception);
}
