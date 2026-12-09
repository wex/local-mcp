using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Shell;

public sealed class SingleInstanceTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private static string UniqueName() => $"local-mcp-test.{Guid.NewGuid():N}";

    [Fact]
    public void First_instance_is_primary_and_second_is_not()
    {
        var name = UniqueName();
        using var first = new SingleInstance(name);
        using var second = new SingleInstance(name);

        Assert.True(first.IsPrimary);
        Assert.False(second.IsPrimary);
    }

    [Fact]
    public void Instances_with_different_names_are_independent()
    {
        using var a = new SingleInstance(UniqueName());
        using var b = new SingleInstance(UniqueName());

        Assert.True(a.IsPrimary);
        Assert.True(b.IsPrimary);
    }

    [Fact]
    public void After_the_primary_exits_the_next_launch_is_primary()
    {
        var name = UniqueName();
        var first = new SingleInstance(name);
        Assert.True(first.IsPrimary);
        first.Dispose();

        using var next = new SingleInstance(name);
        Assert.True(next.IsPrimary);
    }

    [Fact]
    public async Task Second_launch_signals_the_primary()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() => activated.TrySetResult());

        using (var second = new SingleInstance(name))
        {
            second.SignalPrimary();
        }

        await activated.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Each_later_launch_signals_again()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        var count = 0;
        var twice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                twice.TrySetResult();
            }
        });

        using (var second = new SingleInstance(name))
        {
            second.SignalPrimary();
        }

        // The event is auto-reset: wait until the first signal was consumed before sending the next.
        await WaitUntilAsync(() => Volatile.Read(ref count) == 1);
        using (var third = new SingleInstance(name))
        {
            third.SignalPrimary();
        }

        await twice.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_signal_sent_before_the_primary_listens_is_not_lost()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        using (var second = new SingleInstance(name))
        {
            second.SignalPrimary();
        }

        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() => activated.TrySetResult());

        await activated.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Roles_are_enforced()
    {
        var name = UniqueName();
        using var primary = new SingleInstance(name);
        using var second = new SingleInstance(name);

        Assert.Throws<InvalidOperationException>(primary.SignalPrimary);
        Assert.Throws<InvalidOperationException>(() => second.Listen(() => { }));
    }

    [Fact]
    public void Name_for_current_user_contains_the_user_sid()
    {
        var name = SingleInstance.NameForCurrentUser();
        Assert.StartsWith("local-mcp.S-1-", name, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + SignalTimeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
