using System.Net.Http;
using LocalMcp.App.Features.About;

namespace LocalMcp.App.Tests.Features.About;

public sealed class AboutViewModelTests
{
    [Fact]
    public void A_development_build_shows_its_version_and_no_update_controls()
    {
        var client = new FakeUpdateClient { IsInstalled = false };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, new FakeShellCommands());

        Assert.StartsWith("Version ", vm.Version, StringComparison.Ordinal);
        Assert.EndsWith("(development build)", vm.Version, StringComparison.Ordinal);
        Assert.DoesNotContain("+", vm.Version, StringComparison.Ordinal);
        Assert.False(vm.UpdatesAvailable);
        Assert.Equal(AboutViewModel.NotInstalledText, vm.StatusText);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.RestartToUpdateCommand.CanExecute(null));
    }

    [Fact]
    public void An_installed_app_shows_the_installed_version()
    {
        var client = new FakeUpdateClient { InstalledVersion = "1.4.2" };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, new FakeShellCommands());

        Assert.Equal("Version 1.4.2", vm.Version);
        Assert.True(vm.UpdatesAvailable);
        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.IsUpdateReady);
    }

    [Fact]
    public async Task Check_for_updates_says_up_to_date()
    {
        var client = new FakeUpdateClient();
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, new FakeShellCommands());
        vm.Attach();

        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(1, client.Checks);
        Assert.Equal("local-mcp is up to date. Last checked " + UpdateTestSupport.Start.ToString("g", System.Globalization.CultureInfo.CurrentCulture) + ".", vm.StatusText);
        Assert.Null(vm.ErrorText);
        Assert.False(vm.IsUpdateReady);
    }

    [Fact]
    public async Task The_check_button_is_off_while_checking()
    {
        var client = new FakeUpdateClient { CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, new FakeShellCommands());
        vm.Attach();

        var check = vm.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.True(vm.IsBusy);
        Assert.Equal("Checking for updates...", vm.StatusText);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));

        client.CheckGate.SetResult();
        await check;

        Assert.False(vm.IsBusy);
        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_downloaded_update_offers_restart_which_starts_the_updater_and_exits()
    {
        var client = new FakeUpdateClient { FeedVersion = "1.1.0" };
        var shell = new FakeShellCommands();
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, shell);
        vm.Attach();

        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.True(vm.IsUpdateReady);
        Assert.Equal("Version 1.1.0 is ready. Restart local-mcp to install it.", vm.StatusText);
        Assert.Equal(0, client.Applies); // nothing is installed until the user asks
        Assert.Equal(0, shell.Exits);

        vm.RestartToUpdateCommand.Execute(null);

        Assert.Equal(1, client.Applies);
        Assert.Equal(1, shell.Exits);
    }

    [Fact]
    public async Task Errors_are_shown_and_the_app_keeps_running()
    {
        var client = new FakeUpdateClient { FeedVersion = "1.1.0", ApplyFailure = new InvalidOperationException("Update.exe not found.") };
        var shell = new FakeShellCommands();
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, shell);
        vm.Attach();
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        vm.RestartToUpdateCommand.Execute(null);

        Assert.Equal("The update could not be started: Update.exe not found.", vm.ErrorText);
        Assert.Equal(0, shell.Exits);
        Assert.False(vm.IsUpdateReady);

        client.CheckFailure = new HttpRequestException("offline");
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal("Could not check for updates: offline", vm.ErrorText);
    }

    [Fact]
    public async Task A_detached_page_no_longer_follows_the_updater()
    {
        var client = new FakeUpdateClient();
        using var service = UpdateTestSupport.NewService(client, UpdateTestSupport.NewTime());
        var vm = NewViewModel(service, new FakeShellCommands());
        vm.Attach();
        vm.Detach();
        var before = vm.StatusText;

        await service.CheckNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(before, vm.StatusText);

        vm.Attach(); // shown again: catches up
        Assert.StartsWith("local-mcp is up to date.", vm.StatusText, StringComparison.Ordinal);
    }

    private static AboutViewModel NewViewModel(UpdateService service, FakeShellCommands shell) =>
        new(service, shell, UpdateTestSupport.NewTime());
}
