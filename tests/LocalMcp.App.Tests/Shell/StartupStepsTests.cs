using LocalMcp.App.Composition;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Shell;

/// <summary>Running the start-up steps before the host starts (PLAN 7j).</summary>
public sealed class StartupStepsTests
{
    [Fact]
    public async Task Steps_run_in_order_whatever_order_they_were_registered_in()
    {
        var ran = new List<string>();
        var steps = new[] { new Step("first-use", 200, ran), new Step("folder", 100, ran), new Step("last", 300, ran) };

        Assert.True(await StartupSteps.RunAsync(steps, TestContext.Current.CancellationToken));

        Assert.Equal(["folder", "first-use", "last"], ran);
    }

    [Fact]
    public async Task The_first_step_that_says_no_ends_the_start_and_later_steps_do_not_run()
    {
        var ran = new List<string>();
        var steps = new[] { new Step("first-use", 200, ran) { Answer = false }, new Step("last", 300, ran), new Step("folder", 100, ran) };

        Assert.False(await StartupSteps.RunAsync(steps, TestContext.Current.CancellationToken));

        Assert.Equal(["folder", "first-use"], ran);
    }

    [Fact]
    public async Task No_steps_means_the_app_starts()
    {
        Assert.True(await StartupSteps.RunAsync([], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_exception_from_a_step_reaches_the_caller_and_stops_the_rest()
    {
        var ran = new List<string>();
        var steps = new[] { new Step("broken", 100, ran) { Failure = new InvalidOperationException("no disk") }, new Step("later", 200, ran) };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartupSteps.RunAsync(steps, TestContext.Current.CancellationToken));

        Assert.Equal("no disk", ex.Message);
        Assert.Equal(["broken"], ran);
    }

    private sealed class Step(string name, int order, List<string> ran) : IStartupStep
    {
        public int Order { get; } = order;

        public bool Answer { get; init; } = true;

        public Exception? Failure { get; init; }

        public async Task<bool> RunAsync(CancellationToken cancellationToken)
        {
            ran.Add(name);
            await Task.Yield();
            return Failure is null ? Answer : throw Failure;
        }
    }
}
