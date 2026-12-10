using System.Globalization;
using LocalMcp.App.Features.Activity;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Activity;

/// <summary>The Activity page in Finnish (PLAN 7d): labels translate, the log's data does not.</summary>
public sealed class ActivityFinnishTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static ActivityEntry Entry(ClientOrigin? origin, ErrorCode? error = null) => new()
    {
        Timestamp = Now,
        Client = "claude-code",
        SessionId = "s1",
        Origin = origin,
        Tool = "db_query",
        Profile = "shop",
        Statement = "SELECT 1",
        Error = error,
        ElapsedMs = 3,
    };

    [Fact]
    public void Origins_and_filters_are_in_finnish_and_the_logged_values_are_not()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var vm = new ActivityViewModel(new RecordingActivityLog(), new FakeTimeProvider(Now));

        Assert.Equal(["Kaikki", "Putki", "HTTP", "Etä"], vm.OriginOptions.Select(o => o.Label));
        Assert.Equal("Viimeiset 24 tuntia", vm.SelectedTimeRange.Label);

        var row = new ActivityRow(Entry(ClientOrigin.Remote));
        Assert.Equal("Etä", row.Origin);
        Assert.Equal("OK", row.Outcome);
        Assert.Equal("claude-code", row.Client);
        Assert.Equal("db_query", row.Tool);

        // Error codes are what agents see and stay as they are.
        Assert.Equal(ErrorCode.Paused.ToWire(), new ActivityRow(Entry(ClientOrigin.Pipe, ErrorCode.Paused)).Outcome);
    }

    [Fact]
    public async Task The_status_line_is_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var log = new RecordingActivityLog();
        await log.AppendAsync(Entry(ClientOrigin.Pipe), TestContext.Current.CancellationToken);
        await log.AppendAsync(Entry(ClientOrigin.Pipe, ErrorCode.Paused), TestContext.Current.CancellationToken);
        using var vm = new ActivityViewModel(log, new FakeTimeProvider(Now));

        await vm.LoadAsync();

        Assert.Equal("Merkintöjä 2, epäonnistuneita 1.", vm.StatusText);
    }

    [Theory]
    [InlineData("en-US", "M/d/yyyy h:mm:ss'.'fff tt")]
    [InlineData("fi-FI", "d.M.yyyy H.mm.ss','fff")]
    public void The_full_time_has_milliseconds_in_the_regional_format(string culture, string expected)
    {
        Assert.Equal(expected, ActivityRow.WithMilliseconds(CultureInfo.GetCultureInfo(culture)));
    }
}
