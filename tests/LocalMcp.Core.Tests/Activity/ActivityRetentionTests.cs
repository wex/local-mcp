using LocalMcp.Core.Activity;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Activity;

public sealed class ActivityRetentionTests : ActivityLogFixture
{
    [Fact]
    public void Default_period_is_30_days()
    {
        Assert.Equal(TimeSpan.FromDays(30), ActivityRetention.DefaultPeriod);
        Assert.Equal(TimeSpan.FromDays(1), ActivityRetention.RecommendedInterval);
    }

    [Fact]
    public async Task Run_deletes_entries_older_than_the_period_as_time_passes()
    {
        var time = new FakeTimeProvider(T0);
        var log = OpenLog(time);
        var retention = new ActivityRetention(log, time);
        await log.AppendAsync(Entry(T0.AddDays(-31), statement: "31"), Ct);
        await log.AppendAsync(Entry(T0.AddDays(-30), statement: "30"), Ct);
        await log.AppendAsync(Entry(T0.AddDays(-29), statement: "29"), Ct);
        await log.AppendAsync(Entry(T0, statement: "0"), Ct);

        Assert.Equal(1, await retention.RunAsync(Ct));
        Assert.Equal(["0", "29", "30"], (await log.QueryAsync(new(), Ct)).Select(e => e.Statement));

        time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(2, await retention.RunAsync(Ct));
        Assert.Equal(["0"], (await log.QueryAsync(new(), Ct)).Select(e => e.Statement));

        Assert.Equal(0, await retention.RunAsync(Ct));
    }

    [Fact]
    public async Task Period_can_be_changed_and_must_be_positive()
    {
        var time = new FakeTimeProvider(T0);
        var log = OpenLog(time);
        var retention = new ActivityRetention(log, time) { Period = TimeSpan.FromDays(7) };
        await log.AppendAsync(Entry(T0.AddDays(-8)), Ct);
        await log.AppendAsync(Entry(T0.AddDays(-6)), Ct);

        Assert.Equal(T0.AddDays(-7), retention.Cutoff);
        Assert.Equal(1, await retention.RunAsync(Ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => retention.Period = TimeSpan.Zero);
    }
}
