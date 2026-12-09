using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Runtime;

public sealed class RuntimeTests
{
    [Fact]
    public void Pause_cancels_the_running_token_and_resume_issues_a_new_one()
    {
        using var state = new PauseState();
        var changes = 0;
        state.Changed += (_, _) => changes++;

        var before = state.RunningToken;
        state.Pause();
        Assert.True(state.IsPaused);
        Assert.True(before.IsCancellationRequested);

        state.Resume();
        Assert.False(state.IsPaused);
        Assert.False(state.RunningToken.IsCancellationRequested);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Pause_and_resume_are_idempotent()
    {
        using var state = new PauseState();
        var changes = 0;
        state.Changed += (_, _) => changes++;
        state.Resume();
        state.Pause();
        state.Pause();
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Service_modules_register_runtime_services()
    {
        var services = new ServiceCollection().AddServiceModules(typeof(ServiceModules).Assembly);
        using var provider = services.BuildServiceProvider();
        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        Assert.IsType<PauseState>(provider.GetRequiredService<IPauseState>());
        Assert.NotNull(provider.GetRequiredService<AppPaths>());
    }

    [Fact]
    public void Registrations_made_before_modules_win()
    {
        var paths = AppPaths.ForTemp();
        var services = new ServiceCollection().AddSingleton(paths).AddServiceModules(typeof(ServiceModules).Assembly);
        using var provider = services.BuildServiceProvider();
        Assert.Same(paths, provider.GetRequiredService<AppPaths>());
    }

    [Fact]
    public void Module_discovery_is_ordered_and_finds_internal_modules()
    {
        var types = ServiceModules.FindModuleTypes(typeof(ServiceModules).Assembly);
        Assert.Contains(types, t => t.Name == "RuntimeModule");
        Assert.Equal(types.OrderBy(t => t.FullName, StringComparer.Ordinal), types);
    }
}
