using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.App.Tests.Shell;

/// <summary>The shell and the tray in Finnish (PLAN 7d).</summary>
public sealed class FinnishShellTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Fact]
    public void The_tray_menu_and_tooltip_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var state = new PauseState();
        using var pause = new PauseSwitchViewModel(state);
        using var tray = new TrayMenuViewModel(new ShellController(ShellTestSupport.NewSettingsStore(_paths)), pause, ShellTestSupport.NewStartWithWindows(new FakeRunKey()));

        Assert.Equal(
            ["Avaa local-mcp", "Keskeytä", "Käynnistä Windowsin mukana", "Lopeta"],
            tray.BuildMenu().Where(i => !i.IsSeparator).Select(i => i.Text));
        Assert.Equal("local-mcp: Käynnissä", tray.ToolTip);

        state.Pause();

        Assert.Contains(tray.BuildMenu(), i => i.Text == "Jatka");
        Assert.Equal("local-mcp: Keskeytetty", tray.ToolTip);
        Assert.Equal("Etäyhteys päällä", TrayMenuViewModel.RemoteAccessText);
    }

    [Fact]
    public void The_other_session_message_is_in_the_ui_language()
    {
        Assert.StartsWith("local-mcp is already running in another Windows session", SingleInstance.OtherSessionMessage, StringComparison.Ordinal);

        using var _ = UiCulture.Use("fi-FI");
        Assert.StartsWith("local-mcp on jo käynnissä", SingleInstance.OtherSessionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void The_last_page_is_found_again_after_the_language_changed_its_title() => ShellTestSupport.RunOnSta(() =>
    {
        var settings = ShellTestSupport.NewSettingsStore(_paths);
        var first = NewViewModel(settings, new RenamedFeature("Start", 100), new OtherFeature("Activity"));
        first.SelectedFeature = first.Features[1];
        Assert.Equal(typeof(OtherFeature).FullName, settings.Load().LastPageType);

        // Next start in Finnish: the title is different, the type is the same.
        var restarted = NewViewModel(ShellTestSupport.NewSettingsStore(_paths), new RenamedFeature("Aloitus", 100), new OtherFeature("Toimintaloki"));

        Assert.IsType<OtherFeature>(restarted.SelectedFeature);
    });

    [Fact]
    public void A_page_that_fails_to_open_says_so_in_finnish() => ShellTestSupport.RunOnSta(() =>
    {
        using var _ = UiCulture.Use("fi-FI");
        var vm = NewViewModel(ShellTestSupport.NewSettingsStore(_paths), new RenamedFeature("Rikki", 100) { Fails = true });

        Assert.Equal("Sivua ”Rikki” ei voitu avata: no database", ((TextBlock)vm.CurrentView!).Text);
    });

    [Fact]
    public void Feature_titles_follow_the_ui_language()
    {
        var english = FeatureCatalog.Discover(typeof(AppComposition).Assembly).Select(f => f.Title).ToList();
        Assert.Contains("Activity", english);
        Assert.Contains("About", english);

        using var _ = UiCulture.Use("fi-FI");
        var finnish = FeatureCatalog.Discover(typeof(AppComposition).Assembly).Select(f => f.Title).ToList();
        Assert.Contains("Toimintaloki", finnish);
        Assert.Contains("Tietoja", finnish);
    }

    private static MainWindowViewModel NewViewModel(ShellSettingsStore settings, params IFeatureModule[] features) => new(
        features,
        new ServiceCollection().BuildServiceProvider(),
        new PauseSwitchViewModel(new PauseState()),
        ShellTestSupport.NewStartWithWindows(new FakeRunKey()),
        settings,
        NullLogger<MainWindowViewModel>.Instance);

    private sealed class RenamedFeature(string title, int order) : IFeatureModule
    {
        public string Title { get; } = title;

        public int Order { get; } = order;

        public bool Fails { get; init; }

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public FrameworkElement CreateView(IServiceProvider services) =>
            Fails ? throw new InvalidOperationException("no database") : new TextBlock { Text = Title };
    }

    private sealed class OtherFeature(string title) : IFeatureModule
    {
        public string Title { get; } = title;

        public int Order => 200;

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public FrameworkElement CreateView(IServiceProvider services) => new TextBlock { Text = Title };
    }
}
