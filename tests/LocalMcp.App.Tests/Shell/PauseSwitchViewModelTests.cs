using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Tests.Shell;

public sealed class PauseSwitchViewModelTests
{
    [Fact]
    public void Starts_running()
    {
        using var state = new PauseState();
        using var vm = new PauseSwitchViewModel(state);

        Assert.False(vm.IsPaused);
        Assert.Equal("Running", vm.StatusText);
        Assert.Equal("Pause", vm.ToggleText);
    }

    [Fact]
    public void Toggle_pauses_and_resumes_the_shared_state()
    {
        using var state = new PauseState();
        using var vm = new PauseSwitchViewModel(state);

        vm.ToggleCommand.Execute(null);
        Assert.True(state.IsPaused);
        Assert.True(vm.IsPaused);
        Assert.Equal("Paused", vm.StatusText);
        Assert.Equal("Resume", vm.ToggleText);
        Assert.Contains("PAUSED", vm.StatusDetail, StringComparison.Ordinal);

        vm.ToggleCommand.Execute(null);
        Assert.False(state.IsPaused);
        Assert.Equal("Running", vm.StatusText);
        Assert.Equal("Pause", vm.ToggleText);
    }

    [Fact]
    public void Pausing_cancels_running_work()
    {
        using var state = new PauseState();
        using var vm = new PauseSwitchViewModel(state);
        var running = state.RunningToken;

        vm.ToggleCommand.Execute(null);

        Assert.True(running.IsCancellationRequested);
    }

    [Fact]
    public void A_change_made_elsewhere_is_announced()
    {
        using var state = new PauseState();
        using var vm = new PauseSwitchViewModel(state);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        state.Pause();

        Assert.Contains(nameof(PauseSwitchViewModel.IsPaused), changed);
        Assert.Contains(nameof(PauseSwitchViewModel.StatusText), changed);
        Assert.Contains(nameof(PauseSwitchViewModel.ToggleText), changed);
        Assert.Equal("Resume", vm.ToggleText);
    }

    [Fact]
    public void Dispose_stops_following_the_state()
    {
        using var state = new PauseState();
        var vm = new PauseSwitchViewModel(state);
        var raised = false;
        vm.PropertyChanged += (_, _) => raised = true;

        vm.Dispose();
        state.Pause();

        Assert.False(raised);
    }
}
