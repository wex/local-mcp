using LocalMcp.Scripting.Python;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>The time cap without approval waits (PLAN 7i), on its own and with fake time.</summary>
public sealed class RunTimeCapTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Only_time_outside_approval_waits_counts()
    {
        var waited = S(30);
        var cap = RunTimeCap.WithoutApprovalWaits(S(10), () => waited);

        var check = cap.Check(S(35));

        Assert.Equal(S(5), check.Counted);
        Assert.Equal(S(30), check.Uncounted);
        Assert.Equal(S(5), check.Remaining);
        Assert.False(check.Expired);
        Assert.Equal(S(10) + TimeSpan.FromMinutes(10), cap.Ceiling);

        waited = S(20);
        Assert.True(cap.Check(S(30)).Expired);
        Assert.False(cap.Check(S(30)).CeilingReached);
    }

    [Fact]
    public void Waits_are_never_more_than_the_time_that_passed_nor_less_than_none()
    {
        var waited = S(100);
        var cap = RunTimeCap.WithoutApprovalWaits(S(10), () => waited);

        Assert.Equal(TimeSpan.Zero, cap.Check(S(3)).Counted);
        Assert.Equal(S(3), cap.Check(S(3)).Uncounted);

        waited = S(-5);
        Assert.Equal(S(3), cap.Check(S(3)).Counted);
    }

    [Fact]
    public void The_ceiling_ends_a_run_that_keeps_waiting()
    {
        var cap = RunTimeCap.WithoutApprovalWaits(S(10), () => TimeSpan.MaxValue);

        Assert.Equal(S(10), cap.Check(cap.Ceiling - S(10)).Remaining);
        var check = cap.Check(cap.Ceiling);

        Assert.True(check.Expired);
        Assert.True(check.CeilingReached);
        Assert.Equal(cap.Ceiling, check.Elapsed);
    }

    [Fact]
    public void A_fixed_cap_counts_everything()
    {
        var cap = RunTimeCap.Fixed(S(15));

        Assert.Equal(S(15), cap.Ceiling);
        Assert.True(cap.Check(S(15)).Expired);
        Assert.False(cap.Check(S(15)).CeilingReached);
        Assert.Equal(S(1), cap.Check(S(14)).Remaining);
    }

    [Fact]
    public async Task Waiting_rechecks_and_lets_a_run_that_waited_for_approval_finish()
    {
        var time = new FakeTimeProvider();
        var waitStart = S(3);
        var waitEnd = S(93);
        var started = time.GetTimestamp();
        TimeSpan Waited()
        {
            var now = time.GetElapsedTime(started);
            return now < waitStart ? TimeSpan.Zero : (now < waitEnd ? now : waitEnd) - waitStart;
        }

        var cap = RunTimeCap.WithoutApprovalWaits(S(10), Waited);
        var exited = Task.Delay(S(98), time, TestContext.Current.CancellationToken);

        var waiting = cap.WaitAsync(exited, time, started, TestContext.Current.CancellationToken);
        await Drive(time, waiting, S(1));

        Assert.Null(await waiting);
        Assert.True(time.GetElapsedTime(started) >= S(98));
    }

    [Fact]
    public async Task Waiting_ends_when_the_counted_time_reaches_the_cap()
    {
        var time = new FakeTimeProvider();
        var started = time.GetTimestamp();
        TimeSpan Waited()
        {
            var now = time.GetElapsedTime(started);
            return now < S(2) ? TimeSpan.Zero : (now < S(22) ? now : S(22)) - S(2);
        }

        var cap = RunTimeCap.WithoutApprovalWaits(S(10), Waited);
        var never = new TaskCompletionSource().Task;

        var waiting = cap.WaitAsync(never, time, started, TestContext.Current.CancellationToken);
        await Drive(time, waiting, S(1));

        var check = Assert.NotNull(await waiting);
        Assert.Equal(S(10), check.Counted);
        Assert.Equal(S(20), check.Uncounted);
        Assert.Equal(S(30), check.Elapsed);
        Assert.False(check.CeilingReached);
    }

    [Fact]
    public async Task Waiting_ends_at_the_ceiling_however_long_the_waits()
    {
        var time = new FakeTimeProvider();
        var started = time.GetTimestamp();
        var cap = RunTimeCap.WithoutApprovalWaits(S(10), () => time.GetElapsedTime(started) - S(1));
        var never = new TaskCompletionSource().Task;

        var waiting = cap.WaitAsync(never, time, started, TestContext.Current.CancellationToken);
        await Drive(time, waiting, S(5));

        var check = Assert.NotNull(await waiting);
        Assert.True(check.CeilingReached);
        Assert.Equal(S(610), check.Elapsed);
        Assert.Equal(S(1), check.Counted);
    }

    [Fact]
    public async Task Cancelling_the_wait_throws()
    {
        var time = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        var waiting = RunTimeCap.Fixed(S(10)).WaitAsync(new TaskCompletionSource().Task, time, time.GetTimestamp(), cts.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    /// <summary>Advances <paramref name="time"/> by <paramref name="step"/> until <paramref name="task"/> ends (at most an hour of fake time).</summary>
    internal static async Task Drive(FakeTimeProvider time, Task task, TimeSpan step)
    {
        for (var passed = TimeSpan.Zero; !task.IsCompleted && passed < TimeSpan.FromHours(1); passed += step)
        {
            time.Advance(step);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.True(task.IsCompleted, "The wait did not end within an hour of fake time.");
    }
}
