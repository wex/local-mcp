using System.IO;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.About;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Velopack;

namespace LocalMcp.App.Tests.Features.About;

/// <summary>
/// A portable copy never checks for updates and never downloads one (PLAN 7j). Velopack's
/// <c>Update.exe</c> is in a portable folder, so Velopack would call the copy installed: the
/// decision is the app's own, from <see cref="AppPaths.IsPortable"/>, and the updater is not even asked.
/// </summary>
public sealed class PortableCopyUpdateTests
{
    private static readonly AppPaths Portable = AppPaths.ForPortable(
        Path.Combine(Path.GetTempPath(), "local-mcp-tests", "portable-" + Guid.NewGuid().ToString("N")), "machine-a");

    [Fact]
    public async Task A_portable_copy_asks_nothing_of_the_updater_at_start_up_daily_or_on_request()
    {
        // Everything Velopack would say about a portable folder: installed, a newer version out, one downloaded.
        var client = new FakeUpdateClient { IsInstalled = true, InstalledVersion = "1.0.0", FeedVersion = "2.0.0", PendingVersion = "1.5.0" };
        var time = new TimerCountingTimeProvider();
        using var service = UpdateTestSupport.NewService(client, time, Portable);

        await service.StartAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(service.ExecuteTask);
        await service.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // the loop ended at once
        time.Advance(UpdateService.FirstCheckDelay);
        time.Advance(UpdateService.CheckInterval);
        time.Advance(UpdateService.CheckInterval);
        await service.CheckNowAsync(TestContext.Current.CancellationToken);
        var restart = service.PrepareRestart();
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(service.IsPortable);
        Assert.Equal(UpdateStatus.Portable, service.State.Status);
        Assert.Null(service.State.NewVersion);
        Assert.Null(service.InstalledVersion);
        Assert.Equal("No update is ready to install.", restart);
        Assert.Equal(0, time.Timers);
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, client.Checks);
        Assert.Empty(client.Downloads);
        Assert.Equal(0, client.Applies);
    }

    [Fact]
    public async Task The_same_updater_is_used_when_the_copy_is_installed()
    {
        // The control: only AppPaths differs from the test above.
        var client = new FakeUpdateClient { FeedVersion = "2.0.0" };
        var time = new TimerCountingTimeProvider();
        using var service = UpdateTestSupport.NewService(client, time, AppPaths.ForTemp());

        Assert.False(service.IsPortable);
        Assert.Equal(UpdateStatus.Idle, service.State.Status);
        Assert.Equal("1.0.0", service.InstalledVersion);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await UpdateTestSupport.WaitUntilAsync(() => time.Timers > 0, "the start-up timer is set");
        await service.CheckNowAsync(TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, client.Checks);
        Assert.Equal(["2.0.0"], client.Downloads);
        Assert.True(client.Calls > 0);
    }

    [Fact]
    public async Task The_about_page_of_a_portable_copy_has_no_update_controls_and_asks_nothing()
    {
        var client = new FakeUpdateClient { FeedVersion = "2.0.0", PendingVersion = "1.5.0" };
        var shell = new FakeShellCommands();
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime(), Portable);
        var vm = new AboutViewModel(service, shell, UpdateTestSupport.NewTime(), paths: Portable);
        vm.Attach();

        Assert.False(vm.UpdatesAvailable);
        Assert.False(vm.IsUpdateReady);
        Assert.False(vm.IsBusy);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.RestartToUpdateCommand.CanExecute(null));

        // Even when something runs the commands anyway.
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);
        vm.RestartToUpdateCommand.Execute(null);

        Assert.Equal(AboutViewModel.PortableText, vm.StatusText);
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, shell.Exits);
    }

    [Fact]
    public async Task The_velopack_client_of_a_portable_copy_never_creates_the_manager()
    {
        var created = 0;
        var client = new VelopackUpdateClient(NullLogger<VelopackUpdateClient>.Instance, Portable, () =>
        {
            created++;
            throw new InvalidOperationException("Velopack must not be asked in a portable copy.");
        });

        Assert.False(client.IsInstalled);
        Assert.Null(client.InstalledVersion);
        Assert.Null(client.PendingVersion);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(client.ApplyAfterExit);
        Assert.Equal(0, created);
    }

    [Fact]
    public void The_velopack_client_of_an_installed_copy_asks_velopack_once()
    {
        var created = 0;
        Func<UpdateManager> factory = () =>
        {
            created++;
            throw new InvalidOperationException("No installation in a test.");
        };

        var client = new VelopackUpdateClient(NullLogger<VelopackUpdateClient>.Instance, AppPaths.ForTemp(), factory);
        Assert.False(client.IsInstalled); // the locator failed: updates are off, the app runs on
        Assert.Null(client.PendingVersion);
        Assert.Equal(1, created);

        var withoutPaths = new VelopackUpdateClient(NullLogger<VelopackUpdateClient>.Instance, null, factory);
        Assert.False(withoutPaths.IsInstalled);
        Assert.Equal(2, created);
    }

    [Fact]
    public void The_composed_app_takes_portable_mode_from_its_paths() => ShellTestSupport.RunOnSta(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "portable-host-" + Guid.NewGuid().ToString("N"), "Sales demo");
        try
        {
            var paths = AppPaths.ForPortable(root, "machine-a");
            Directory.CreateDirectory(paths.ProjectDirectory!);
            File.WriteAllText(paths.ProjectFilePath!, string.Empty); // as in a freshly unpacked release zip
            using var portable = AppComposition.BuildHost([], s => s.AddSingleton(paths));
            var service = portable.Services.GetRequiredService<UpdateService>();

            Assert.True(service.IsPortable);
            Assert.Equal(UpdateStatus.Portable, service.State.Status);
            var client = Assert.IsType<VelopackUpdateClient>(portable.Services.GetRequiredService<IUpdateClient>());
            Assert.False(client.IsInstalled);

            // The page gets the paths and the project store from the container.
            var page = portable.Services.GetRequiredService<AboutViewModel>();
            Assert.True(page.IsPortable);
            Assert.Equal(paths.ProjectDirectory, page.ProjectFolder);
            Assert.Equal("Sales demo", page.ProjectName);
            Assert.Equal(AboutViewModel.PortableText, page.StatusText);

            using var installed = AppComposition.BuildHost([], s => s.AddSingleton(AppPaths.ForTemp()));
            Assert.False(installed.Services.GetRequiredService<UpdateService>().IsPortable);
            var installedPage = installed.Services.GetRequiredService<AboutViewModel>();
            Assert.False(installedPage.IsPortable);
            Assert.False(installedPage.HasProject);
            Assert.Null(installedPage.ProjectFolder);
        }
        finally
        {
            if (Path.GetDirectoryName(root) is { } parent && Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }
        }
    });

    /// <summary>Counts the timers made, which is how the update loop waits.</summary>
    private sealed class TimerCountingTimeProvider : FakeTimeProvider
    {
        private int _timers;

        public TimerCountingTimeProvider()
            : base(UpdateTestSupport.Start)
        {
        }

        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timers);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
