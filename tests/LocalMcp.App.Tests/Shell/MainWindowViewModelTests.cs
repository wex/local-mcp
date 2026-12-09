using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.App.Tests.Shell;

public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Fact]
    public void Shows_the_first_feature_on_first_start() => ShellTestSupport.RunOnSta(() =>
    {
        var first = new TestFeature("First", 100);
        var vm = NewViewModel([first, new TestFeature("Second", 200)]);

        Assert.Same(first, vm.SelectedFeature);
        Assert.Equal("First", ((TextBlock)vm.CurrentView!).Text);
    });

    [Fact]
    public void Navigating_creates_the_page_each_time_and_remembers_it() => ShellTestSupport.RunOnSta(() =>
    {
        var first = new TestFeature("First", 100);
        var second = new TestFeature("Second", 200);
        var vm = NewViewModel([first, second]);

        vm.SelectedFeature = second;
        vm.SelectedFeature = first;
        vm.SelectedFeature = second;

        Assert.Equal(2, second.Created);
        Assert.Equal("Second", ((TextBlock)vm.CurrentView!).Text);

        // The next start reopens the page shown last.
        var restarted = NewViewModel([new TestFeature("First", 100), new TestFeature("Second", 200)]);
        Assert.Equal("Second", restarted.SelectedFeature!.Title);
    });

    [Fact]
    public void A_page_that_fails_to_open_shows_an_error_instead_of_crashing() => ShellTestSupport.RunOnSta(() =>
    {
        var broken = new TestFeature("Broken", 100) { Failure = new InvalidOperationException("no database") };
        var vm = NewViewModel([broken]);

        var text = ((TextBlock)vm.CurrentView!).Text;
        Assert.Contains("Broken", text, StringComparison.Ordinal);
        Assert.Contains("no database", text, StringComparison.Ordinal);
    });

    [Fact]
    public void Navigate_to_selects_a_feature_by_type() => ShellTestSupport.RunOnSta(() =>
    {
        var vm = NewViewModel([new TestFeature("First", 100), new OtherFeature()]);

        Assert.True(vm.NavigateTo<OtherFeature>());
        Assert.IsType<OtherFeature>(vm.SelectedFeature);
    });

    [Fact]
    public void No_features_means_no_page() => ShellTestSupport.RunOnSta(() =>
    {
        var vm = NewViewModel([]);

        Assert.Null(vm.SelectedFeature);
        Assert.Null(vm.CurrentView);
        Assert.False(vm.NavigateTo<OtherFeature>());
    });

    [Fact]
    public void Pause_switch_in_the_window_drives_the_shared_state() => ShellTestSupport.RunOnSta(() =>
    {
        using var state = new PauseState();
        var vm = NewViewModel([], state);

        vm.Pause.ToggleCommand.Execute(null);

        Assert.True(state.IsPaused);
        Assert.Equal("Paused", vm.Pause.StatusText);
    });

    [Fact]
    public void Shell_services_resolve_from_the_app_host() => ShellTestSupport.RunOnSta(() =>
    {
        var runKey = new FakeRunKey();
        using var host = AppComposition.BuildHost([], s =>
        {
            s.AddSingleton(_paths);
            s.AddSingleton<IRunKey>(runKey);
        });

        var services = host.Services;
        Assert.Same(services.GetRequiredService<ShellController>(), services.GetRequiredService<IShellCommands>());
        Assert.NotEmpty(services.GetRequiredService<TrayMenuViewModel>().BuildMenu());
        var vm = services.GetRequiredService<MainWindowViewModel>();
        Assert.Contains(vm.Features, f => f.Title == "About");
        Assert.NotNull(vm.CurrentView);

        services.GetRequiredService<StartWithWindowsViewModel>().IsEnabled = true;
        Assert.True(runKey.Values.ContainsKey(StartupRegistration.ValueName));
    });

    private MainWindowViewModel NewViewModel(IReadOnlyList<IFeatureModule> features, IPauseState? pause = null) => new(
        features,
        new ServiceCollection().BuildServiceProvider(),
        new PauseSwitchViewModel(pause ?? new PauseState()),
        ShellTestSupport.NewStartWithWindows(new FakeRunKey()),
        ShellTestSupport.NewSettingsStore(_paths),
        NullLogger<MainWindowViewModel>.Instance);

    private sealed class TestFeature(string title, int order) : IFeatureModule
    {
        public string Title { get; } = title;

        public int Order { get; } = order;

        public int Created { get; private set; }

        public Exception? Failure { get; init; }

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public FrameworkElement CreateView(IServiceProvider services)
        {
            Created++;
            return Failure is null ? new TextBlock { Text = Title } : throw Failure;
        }
    }

    private sealed class OtherFeature : IFeatureModule
    {
        public string Title => "Other";

        public int Order => 300;

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public FrameworkElement CreateView(IServiceProvider services) => new TextBlock { Text = Title };
    }
}
