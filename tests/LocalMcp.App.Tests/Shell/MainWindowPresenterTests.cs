using System.Windows;
using System.Windows.Threading;
using LocalMcp.App.Composition;
using LocalMcp.App.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Shell;

/// <summary>The main window glue (SPEC 4.2): closing exits, minimizing hides to the tray, the tray brings it back.</summary>
public sealed class MainWindowPresenterTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Fact]
    public void The_window_is_created_on_the_first_show_only() => ShellTestSupport.RunOnSta(() =>
    {
        var created = 0;
        using var presenter = new MainWindowPresenter(() => { created++; return NewOffScreenWindow(); }, new ShellController());

        Assert.Null(presenter.Window);
        presenter.Show();
        presenter.Show();

        Assert.Equal(1, created);
        Assert.True(presenter.Window!.IsVisible);
        Assert.Equal(WindowState.Normal, presenter.Window.WindowState);
    });

    [Fact]
    public void Closing_the_window_raises_exit_once() => ShellTestSupport.RunOnSta(() =>
    {
        var controller = new ShellController();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;
        using var presenter = new MainWindowPresenter(NewOffScreenWindow, controller);
        presenter.Show();
        var window = presenter.Window!;

        window.Close();

        Assert.Equal(1, exits);
        Assert.True(controller.IsExiting);
        Assert.Null(presenter.Window);

        // The exit disposes the shell; that must neither close the window again nor exit twice.
        presenter.Dispose();
        Assert.Equal(1, exits);
    });

    [Fact]
    public void An_exit_from_the_tray_closes_the_window_without_a_second_exit() => ShellTestSupport.RunOnSta(() =>
    {
        var controller = new ShellController();
        var exits = 0;
        var presenter = new MainWindowPresenter(NewOffScreenWindow, controller);
        controller.ExitRequested += (_, _) =>
        {
            exits++;
            presenter.Dispose();
        };
        presenter.Show();
        var window = presenter.Window!;

        controller.Exit();

        Assert.Equal(1, exits);
        Assert.False(window.IsVisible);
        Assert.Null(presenter.Window);
    });

    [Fact]
    public void Session_end_closes_the_window_without_raising_exit() => ShellTestSupport.RunOnSta(() =>
    {
        var controller = new ShellController();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;
        using var presenter = new MainWindowPresenter(NewOffScreenWindow, controller);
        presenter.Show();

        controller.MarkExiting();
        presenter.Window!.Close();

        Assert.Equal(0, exits);
    });

    [Fact]
    public void Minimizing_hides_the_window_and_show_restores_it() => ShellTestSupport.RunOnSta(() =>
    {
        var controller = new ShellController();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;
        using var presenter = new MainWindowPresenter(NewOffScreenWindow, controller);
        presenter.Show();
        var window = presenter.Window!;

        window.WindowState = WindowState.Minimized;
        Pump();

        Assert.False(window.IsVisible);
        Assert.Equal(0, exits);

        // The tray's "Open" and the single-instance hand-off both come here.
        presenter.Show();
        Pump();

        Assert.Same(window, presenter.Window);
        Assert.True(window.IsVisible);
        Assert.Equal(WindowState.Normal, window.WindowState);
    });

    [Fact]
    public void A_maximized_window_comes_back_maximized() => ShellTestSupport.RunOnSta(() =>
    {
        using var presenter = new MainWindowPresenter(NewOffScreenWindow, new ShellController());
        presenter.Show();
        var window = presenter.Window!;
        window.WindowState = WindowState.Maximized;
        Pump();

        window.WindowState = WindowState.Minimized;
        Pump();
        Assert.False(window.IsVisible);

        presenter.Show();
        Pump();

        Assert.True(window.IsVisible);
        Assert.Equal(WindowState.Maximized, window.WindowState);
    });

    [Fact]
    public void Started_minimized_the_shell_shows_no_window_until_asked() => ShellTestSupport.RunOnSta(() =>
    {
        using var host = AppComposition.BuildHost([], s =>
        {
            s.AddSingleton(_paths);
            s.AddSingleton<IRunKey>(new FakeRunKey());
        });
        var services = host.Services;
        var controller = services.GetRequiredService<ShellController>();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;
        var window = services.GetRequiredService<MainWindow>();
        MoveOffScreen(window);

        var shell = services.GetRequiredService<ShellHost>();
        try
        {
            shell.Start(minimized: true);
            Pump();

            Assert.False(window.IsVisible);

            // "Open" in the tray, a feature or a second launch asks the controller.
            controller.ShowMainWindow();
            Pump();
            Assert.True(window.IsVisible);

            window.WindowState = WindowState.Minimized;
            Pump();
            Assert.False(window.IsVisible);

            controller.ShowMainWindow();
            Pump();
            Assert.True(window.IsVisible);
            Assert.Equal(WindowState.Normal, window.WindowState);

            window.Close();
            Assert.Equal(1, exits);

            // A show request queued before the exit must not bring a closed window back.
            shell.ShowMainWindow();
            Assert.False(window.IsVisible);
        }
        finally
        {
            shell.Dispose();
        }
    });

    private static Window NewOffScreenWindow()
    {
        var window = new Window { Width = 320, Height = 200 };
        MoveOffScreen(window);
        return window;
    }

    private static void MoveOffScreen(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowActivated = false;
    }

    /// <summary>Lets queued window messages and dispatcher work run.</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
