using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Contracts;

public sealed class LimitsAndErrorsTests
{
    private static readonly QueryLimits Ceiling = new(500, 32 * 1024, TimeSpan.FromSeconds(30));

    [Fact]
    public void No_request_keeps_the_ceiling() => Assert.Equal(Ceiling, Ceiling.LowerTo(null));

    [Fact]
    public void Requests_can_lower_each_limit() =>
        Assert.Equal(
            new QueryLimits(10, 100, TimeSpan.FromSeconds(1)),
            Ceiling.LowerTo(new RequestedLimits(10, 100, TimeSpan.FromSeconds(1))));

    [Fact]
    public void Requests_cannot_raise_a_limit() =>
        Assert.Equal(Ceiling, Ceiling.LowerTo(new RequestedLimits(10_000, long.MaxValue, TimeSpan.FromHours(1))));

    [Fact]
    public void Non_positive_requests_are_ignored() =>
        Assert.Equal(Ceiling, Ceiling.LowerTo(new RequestedLimits(0, -1, TimeSpan.Zero)));

    [Fact]
    public void Defaults_match_the_spec()
    {
        Assert.Equal(new QueryLimits(500, 32 * 1024, TimeSpan.FromSeconds(30)), QueryLimits.Default);
        Assert.Equal(new LoadLimits(null, 10L << 30, TimeSpan.FromMinutes(60)), LoadLimits.Default);
    }

    [Fact]
    public void Every_error_code_has_a_unique_wire_name()
    {
        var names = Enum.GetValues<ErrorCode>().Select(c => c.ToWire()).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.All(names, n => Assert.Matches("^[A-Z_]+$", n));
    }

    [Fact]
    public void New_profiles_are_read_only_and_enabled()
    {
        var p = new Profile { Name = "x", Kind = DatabaseKind.Sqlite, ConnectionString = "Data Source=:memory:" };
        Assert.Equal(WriteMode.Never, p.WriteMode);
        Assert.True(p.EnabledForAgents);
        Assert.NotEqual(Guid.Empty, p.Id);
    }
}
