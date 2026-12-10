using System.Windows;
using LocalMcp.App.Composition;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;
using LocalMcp.App.Shell.Tray;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.App;

/// <summary>
/// Application entry (SPEC 4.2): single instance per user, then the host, the tray icon and
/// the main window. Minimizing the window hides it to the tray; closing it exits the app like
/// the tray's "Exit": the host stops, which ends every session.
/// </summary>
public partial class App : Application
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private SingleInstance? _instance;
    private IHost? _host;
    private ShellHost? _shell;
    private ShellController? _controller;
    private bool _hostStopped;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instance = SingleInstance.ForCurrentUser();
        if (!_instance.IsPrimary)
        {
            if (_instance.Role == InstanceRole.OtherSession)
            {
                // Its window lives in the other Windows session and cannot be shown here.
                MessageBox.Show(SingleInstance.OtherSessionMessage, MainWindowViewModel.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                // We are in the foreground (the user just started us): let the first instance take it.
                NativeMethods.AllowSetForegroundWindow(NativeMethods.AsfwAny);
                _instance.SignalPrimary();
            }

            Shutdown();
            return;
        }

        var options = ShellOptions.Parse(e.Args);
        try
        {
            _host = AppComposition.BuildHost([.. options.HostArguments]);
            await _host.StartAsync().ConfigureAwait(true);

            _controller = _host.Services.GetRequiredService<ShellController>();
            _controller.ExitRequested += OnExitRequested;

            _shell = _host.Services.GetRequiredService<ShellHost>();
            _shell.Start(options.StartMinimized);

            _instance.Listen(() => Dispatcher.BeginInvoke(() => _controller.ShowMainWindow()));
        }
#pragma warning disable CA1031 // Start-up failure of any kind: tell the user and end instead of crashing silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MessageBox.Show(T.Format("Shell.StartFailed", ex.Message), MainWindowViewModel.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows is signing out or shutting down: the main window closes without raising an
        // exit of its own; OnExit stops the host.
        _controller?.MarkExiting();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shell?.Dispose();
        _shell = null;

        if (_host is not null)
        {
            if (!_hostStopped)
            {
                _host.StopAsync(StopTimeout).GetAwaiter().GetResult();
            }

            _host.Dispose();
            _host = null;
        }

        _instance?.Dispose();
        _instance = null;
        base.OnExit(e);
    }

    private async void OnExitRequested(object? sender, EventArgs e)
    {
        // Runs on the UI thread: the tray's "Exit", closing the main window, or "Restart to
        // update". Remove the icon and window first so the app looks gone at once, then stop the
        // host without blocking the dispatcher, which hosted services (approval prompts closing
        // as Deny, for one) still need while they shut down.
        _shell?.Dispose();
        _shell = null;

        if (_host is not null)
        {
            using var timeout = new CancellationTokenSource(StopTimeout);
            try
            {
                await _host.StopAsync(timeout.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // Services that did not stop in time are abandoned; the process ends anyway.
            }

            _hostStopped = true;
        }

        Shutdown();
    }
}
