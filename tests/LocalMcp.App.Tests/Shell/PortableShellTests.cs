using System.IO;
using System.Windows;
using LocalMcp.App.Composition;
using LocalMcp.App.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.App.Tests.Shell;

/// <summary>
/// The shell of a portable copy (PLAN 7j): the project's name in the title and the tray tooltip,
/// and no "Start with Windows".
/// </summary>
public sealed class PortableShellTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"), "Sales folder");
    private readonly AppPaths _portable;
    private readonly AppPaths _installed = AppPaths.ForTemp();
    private readonly PauseState _state = new();
    private readonly PauseSwitchViewModel _pause;

    public PortableShellTests()
    {
        _portable = AppPaths.ForPortable(_root, "0123456789abcdef");
        _pause = new PauseSwitchViewModel(_state);
    }

    public void Dispose()
    {
        _pause.Dispose();
        _state.Dispose();
        ShellTestSupport.DeleteQuietly(_installed);
        var parent = Path.GetDirectoryName(_root)!;
        if (Directory.Exists(parent))
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static StartWithWindowsViewModel NotOffered(FakeRunKey runKey) =>
        new(new StartupRegistration(runKey, ShellTestSupport.ExePath, _ => false) { IsOffered = false }, NullLogger<StartWithWindowsViewModel>.Instance);

    [Fact]
    public void An_installed_copy_is_called_local_mcp_as_always()
    {
        using var caption = new ProjectCaption(_installed, new FakeProjectStore());

        Assert.False(caption.IsPortable);
        Assert.Null(caption.ProjectName);
        Assert.Equal("local-mcp", caption.WindowTitle);
        Assert.Null(caption.HeaderLabel);
        Assert.Equal("local-mcp: Running", caption.ToolTip("local-mcp: Running"));
    }

    [Fact]
    public void A_portable_copy_shows_its_project_and_says_it_is_portable()
    {
        using var caption = new ProjectCaption(_portable, FakeProjectStore.Named("Sales 2026"));

        Assert.True(caption.IsPortable);
        Assert.Equal("Sales 2026", caption.ProjectName);
        Assert.Equal("Sales 2026 - local-mcp (portable)", caption.WindowTitle);
        Assert.Equal("Sales 2026 (portable)", caption.HeaderLabel);
        Assert.Equal("Sales 2026 (portable) - local-mcp: Running", caption.ToolTip("local-mcp: Running"));
    }

    [Fact]
    public void The_caption_follows_a_rename()
    {
        var store = FakeProjectStore.Named("Sales");
        using var caption = new ProjectCaption(_portable, store);
        var changes = 0;
        caption.Changed += (_, _) => changes++;

        store.Rename("Sales 2026");

        Assert.Equal(1, changes);
        Assert.Equal("Sales 2026 - local-mcp (portable)", caption.WindowTitle);
    }

    [Fact]
    public void A_long_project_name_is_cut_so_the_tooltip_keeps_its_status()
    {
        var name = new string('n', PortableLayout.MaxNameLength);
        using var caption = new ProjectCaption(_portable, FakeProjectStore.Named(name));
        const string Status = "local-mcp: Paused, remote access on";

        var tip = caption.ToolTip(Status);

        Assert.Equal(127, tip.Length);
        Assert.StartsWith("nnnn", tip, StringComparison.Ordinal);
        Assert.EndsWith("… (portable) - " + Status, tip, StringComparison.Ordinal);

        // The window title has room for all of it.
        Assert.Equal(name + " - local-mcp (portable)", caption.WindowTitle);
    }

    [Fact]
    public void A_cut_name_never_ends_in_half_a_character()
    {
        // Every character of the name is a surrogate pair.
        var name = string.Concat(Enumerable.Repeat("😀", 50));
        using var caption = new ProjectCaption(_portable, FakeProjectStore.Named(name));

        var tip = caption.ToolTip("local-mcp: Paused, remote access on");

        Assert.True(tip.Length <= 127);
        var cut = tip[..tip.IndexOf('…', StringComparison.Ordinal)];
        Assert.Equal(0, cut.Length % 2);
        Assert.False(char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public void A_project_file_that_cannot_be_read_gives_the_folders_name()
    {
        using var caption = new ProjectCaption(_portable, new BrokenStore());

        Assert.Equal("Sales folder", caption.ProjectName);
        Assert.Equal("Sales folder - local-mcp (portable)", caption.WindowTitle);
    }

    [Fact]
    public void The_caption_is_in_finnish_in_a_finnish_ui()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var caption = new ProjectCaption(_portable, FakeProjectStore.Named("Myynti"));

        Assert.Equal("Myynti - local-mcp (siirrettävä)", caption.WindowTitle);
        Assert.Equal("Myynti (siirrettävä)", caption.HeaderLabel);
        Assert.Equal("Myynti (siirrettävä) - local-mcp: Käynnissä", caption.ToolTip("local-mcp: Käynnissä"));
    }

    [Fact]
    public void The_tray_tooltip_names_the_project_and_follows_pause_and_rename()
    {
        var store = FakeProjectStore.Named("Sales");
        using var caption = new ProjectCaption(_portable, store);
        using var tray = new TrayMenuViewModel(new ShellController(), _pause, NotOffered(new FakeRunKey()), project: caption);
        var appearanceChanges = 0;
        tray.AppearanceChanged += (_, _) => appearanceChanges++;

        Assert.Equal("Sales (portable) - local-mcp: Running", tray.ToolTip);

        store.Rename("Sales 2026");

        Assert.Equal(1, appearanceChanges);
        Assert.Equal("Sales 2026 (portable) - local-mcp: Running", tray.ToolTip);

        _state.Pause();

        Assert.Equal(2, appearanceChanges);
        Assert.Equal("Sales 2026 (portable) - local-mcp: Paused", tray.ToolTip);
    }

    [Fact]
    public void A_disposed_tray_no_longer_follows_the_project()
    {
        var store = FakeProjectStore.Named("Sales");
        using var caption = new ProjectCaption(_portable, store);
        var tray = new TrayMenuViewModel(new ShellController(), _pause, NotOffered(new FakeRunKey()), project: caption);
        var appearanceChanges = 0;
        tray.AppearanceChanged += (_, _) => appearanceChanges++;

        tray.Dispose();
        store.Rename("Sales 2026");

        Assert.Equal(0, appearanceChanges);
    }

    [Fact]
    public void The_tray_of_an_installed_copy_is_unchanged_by_a_caption()
    {
        using var caption = new ProjectCaption(_installed, new FakeProjectStore());
        var runKey = new FakeRunKey();
        using var tray = new TrayMenuViewModel(new ShellController(), _pause, ShellTestSupport.NewStartWithWindows(runKey), project: caption);

        Assert.Equal("local-mcp: Running", tray.ToolTip);
        Assert.Equal(["Open local-mcp", "Pause", "Start with Windows", "Exit"], tray.BuildMenu().Where(i => !i.IsSeparator).Select(i => i.Text));
    }

    [Fact]
    public void The_tray_menu_of_a_portable_copy_has_no_start_with_windows()
    {
        // Any use of the Run key would throw: the portable copy does not even read it.
        var runKey = new FakeRunKey { Failure = new InvalidOperationException("The Run key was used.") };
        using var tray = new TrayMenuViewModel(new ShellController(), _pause, NotOffered(runKey));

        var menu = tray.BuildMenu();

        Assert.Equal(["Open local-mcp", "Pause", "Exit"], menu.Where(i => !i.IsSeparator).Select(i => i.Text));
        Assert.Equal(2, menu.Count(i => i.IsSeparator));
    }

    [Fact]
    public void Start_with_windows_that_is_not_offered_never_reads_or_writes_the_run_key()
    {
        // Another copy (an installed one, say) is registered; its executable is even gone.
        var runKey = new FakeRunKey();
        const string Other = "\"C:\\Gone\\LocalMcp.exe\" --minimized";
        runKey.Values[StartupRegistration.ValueName] = Other;
        var registration = new StartupRegistration(runKey, ShellTestSupport.ExePath, _ => false) { IsOffered = false };
        var vm = new StartWithWindowsViewModel(registration, NullLogger<StartWithWindowsViewModel>.Instance);

        Assert.False(vm.IsOffered);
        Assert.False(vm.IsEnabled);

        vm.IsEnabled = true;
        vm.ToggleCommand.Execute(null);
        vm.Refresh();

        Assert.False(vm.IsEnabled);
        Assert.Null(vm.Error);
        Assert.False(registration.RepairIfStale());
        Assert.Throws<InvalidOperationException>(registration.Enable);
        Assert.Equal(Other, runKey.Values[StartupRegistration.ValueName]);
    }

    [Fact]
    public void Start_with_windows_is_offered_unless_said_otherwise()
    {
        var registration = new StartupRegistration(new FakeRunKey(), ShellTestSupport.ExePath, _ => true);

        Assert.True(registration.IsOffered);
        Assert.True(ShellTestSupport.NewStartWithWindows(new FakeRunKey()).IsOffered);
    }

    [Fact]
    public void The_main_window_of_a_portable_copy_is_titled_with_the_project_and_follows_a_rename() => ShellTestSupport.RunOnSta(() =>
    {
        var store = FakeProjectStore.Named("Sales");
        using var caption = new ProjectCaption(_portable, store);
        var vm = NewViewModel(caption, NotOffered(new FakeRunKey()));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal("Sales - local-mcp (portable)", vm.Title);
        Assert.Equal("Sales (portable)", vm.ProjectLabel);
        Assert.False(vm.StartWithWindows.IsOffered);

        store.Rename("Sales 2026");

        Assert.Equal("Sales 2026 - local-mcp (portable)", vm.Title);
        Assert.Equal("Sales 2026 (portable)", vm.ProjectLabel);
        Assert.Contains(nameof(MainWindowViewModel.Title), changed);
        Assert.Contains(nameof(MainWindowViewModel.ProjectLabel), changed);
    });

    [Fact]
    public void The_main_window_of_an_installed_copy_is_titled_local_mcp() => ShellTestSupport.RunOnSta(() =>
    {
        using var caption = new ProjectCaption(_installed, new FakeProjectStore());

        foreach (var vm in new[] { NewViewModel(caption, ShellTestSupport.NewStartWithWindows(new FakeRunKey())), NewViewModel(null, ShellTestSupport.NewStartWithWindows(new FakeRunKey())) })
        {
            Assert.Equal("local-mcp", vm.Title);
            Assert.Null(vm.ProjectLabel);
            Assert.True(vm.StartWithWindows.IsOffered);
        }
    });

    [Fact]
    public void The_window_itself_shows_the_title_and_hides_the_switch_in_a_portable_copy() => ShellTestSupport.RunOnSta(() =>
    {
        var store = FakeProjectStore.Named("Sales");
        using var caption = new ProjectCaption(_portable, store);
        var window = new MainWindow(NewViewModel(caption, NotOffered(new FakeRunKey())));
        try
        {
            Assert.Equal("Sales - local-mcp (portable)", window.Title);
            Assert.DoesNotContain(Descendants<System.Windows.Controls.CheckBox>(window), IsShown);

            store.Rename("Sales 2026");

            Assert.Equal("Sales 2026 - local-mcp (portable)", window.Title);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void The_window_of_an_installed_copy_is_titled_local_mcp_and_offers_the_switch() => ShellTestSupport.RunOnSta(() =>
    {
        var window = new MainWindow(NewViewModel(null, ShellTestSupport.NewStartWithWindows(new FakeRunKey())));
        try
        {
            Assert.Equal("local-mcp", window.Title);
            Assert.Contains(Descendants<System.Windows.Controls.CheckBox>(window), IsShown);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void The_app_host_of_a_portable_copy_names_the_project_and_leaves_the_run_key_alone() => ShellTestSupport.RunOnSta(() =>
    {
        Directory.CreateDirectory(_portable.ProjectDirectory!);
        File.WriteAllText(_portable.ProjectFilePath!, string.Empty);
        var runKey = new FakeRunKey { Failure = new InvalidOperationException("The Run key was used.") };
        using var host = AppComposition.BuildHost([], s =>
        {
            s.AddSingleton(_portable);
            s.AddSingleton<IRunKey>(runKey);
        });
        var services = host.Services;

        Assert.False(services.GetRequiredService<StartupRegistration>().IsOffered);
        Assert.False(services.GetRequiredService<StartupRegistration>().RepairIfStale());
        var vm = services.GetRequiredService<MainWindowViewModel>();
        Assert.Equal("Sales folder - local-mcp (portable)", vm.Title);
        Assert.False(vm.StartWithWindows.IsOffered);
        var tray = services.GetRequiredService<TrayMenuViewModel>();
        Assert.StartsWith("Sales folder (portable) - local-mcp: ", tray.ToolTip, StringComparison.Ordinal);
        Assert.DoesNotContain(tray.BuildMenu(), i => i.Text == "Start with Windows");

        services.GetRequiredService<IProjectStore>().Rename("Sales 2026");

        Assert.Equal("Sales 2026 - local-mcp (portable)", vm.Title);
        Assert.StartsWith("Sales 2026 (portable) - local-mcp: ", tray.ToolTip, StringComparison.Ordinal);
    });

    [Fact]
    public void The_app_host_of_an_installed_copy_is_titled_local_mcp_and_offers_the_switch() => ShellTestSupport.RunOnSta(() =>
    {
        using var host = AppComposition.BuildHost([], s =>
        {
            s.AddSingleton(_installed);
            s.AddSingleton<IRunKey>(new FakeRunKey());
        });
        var services = host.Services;

        Assert.True(services.GetRequiredService<StartupRegistration>().IsOffered);
        Assert.Equal("local-mcp", services.GetRequiredService<MainWindowViewModel>().Title);
        var tray = services.GetRequiredService<TrayMenuViewModel>();
        Assert.StartsWith("local-mcp: ", tray.ToolTip, StringComparison.Ordinal);
        Assert.Contains(tray.BuildMenu(), i => i.Text == "Start with Windows");
    });

    private MainWindowViewModel NewViewModel(ProjectCaption? caption, StartWithWindowsViewModel startWithWindows) => new(
        [],
        new ServiceCollection().BuildServiceProvider(),
        _pause,
        startWithWindows,
        ShellTestSupport.NewSettingsStore(_installed),
        NullLogger<MainWindowViewModel>.Instance,
        caption);

    /// <summary>Whether the element and all its ancestors are set to be visible (the window itself is never shown in a test).</summary>
    private static bool IsShown(FrameworkElement element)
    {
        for (DependencyObject? current = element; current is not null and not Window; current = LogicalTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: not Visibility.Visible })
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match)
            {
                yield return match;
            }

            foreach (var deeper in Descendants<T>(child))
            {
                yield return deeper;
            }
        }
    }

    private sealed class BrokenStore : IProjectStore
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public ProjectInfo? Current => throw new LocalMcpException(ErrorCode.Usage, "The project file cannot be used.");

        public void Rename(string name) => throw new NotSupportedException();

        public void MarkOpened(string appVersion) => throw new NotSupportedException();
    }
}
