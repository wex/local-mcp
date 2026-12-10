using LocalMcp.App.Features.Activity;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Activity;

/// <summary>The origin column and filter (decision 0001, 4.6).</summary>
public sealed class ActivityOriginTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly OriginFilteringLog _log = new();
    private readonly FakeTimeProvider _time = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ActivityEntry Entry(ClientOrigin? origin, string client, int minutesAgo = 1) => new()
    {
        Timestamp = Now - TimeSpan.FromMinutes(minutesAgo),
        Client = client,
        SessionId = "s-" + client,
        Origin = origin,
        Tool = "db_query",
        Profile = "shop",
        Statement = "SELECT 1",
        ElapsedMs = 3,
    };

    [Fact]
    public void The_origin_column_shows_pipe_http_remote_and_nothing_for_old_entries()
    {
        Assert.Equal("Pipe", new ActivityRow(Entry(ClientOrigin.Pipe, "a")).Origin);
        Assert.Equal("HTTP", new ActivityRow(Entry(ClientOrigin.Http, "a")).Origin);
        var remote = new ActivityRow(Entry(ClientOrigin.Remote, "a"));
        Assert.Equal("Remote", remote.Origin);
        Assert.True(remote.IsRemote);
        var old = new ActivityRow(Entry(null, "a"));
        Assert.Equal(string.Empty, old.Origin);
        Assert.False(old.IsRemote);
    }

    [Fact]
    public async Task The_origin_filter_goes_into_the_query_and_any_shows_old_entries_too()
    {
        await _log.AppendAsync(Entry(ClientOrigin.Pipe, "claude-code", 5), Ct);
        await _log.AppendAsync(Entry(ClientOrigin.Remote, "chatgpt", 4), Ct);
        await _log.AppendAsync(Entry(null, "old-client", 3), Ct);
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();

        Assert.Equal(["Any", "Pipe", "HTTP", "Remote"], vm.OriginOptions.Select(o => o.Label));
        Assert.Equal("Any", vm.SelectedOrigin.Label);
        Assert.Null(vm.CurrentFilter.Origin);
        Assert.Equal(3, vm.Entries.Count);

        vm.SelectedOrigin = vm.OriginOptions.Single(o => o.Origin == ClientOrigin.Remote);
        await vm.RefreshAsync();

        Assert.Equal(ClientOrigin.Remote, vm.CurrentFilter.Origin);
        Assert.Equal(ClientOrigin.Remote, _log.LastFilter!.Origin);
        Assert.Equal("chatgpt", Assert.Single(vm.Entries).Client);

        vm.ClearFiltersCommand.Execute(null);
        await vm.RefreshAsync();
        Assert.Equal("Any", vm.SelectedOrigin.Label);
        Assert.Equal(3, vm.Entries.Count);
    }

    [Fact]
    public async Task A_live_entry_shows_only_if_its_origin_passes_the_filter()
    {
        using var vm = new ActivityViewModel(_log, _time);
        await vm.LoadAsync();
        vm.SelectedOrigin = vm.OriginOptions.Single(o => o.Origin == ClientOrigin.Remote);
        await vm.RefreshAsync();

        await _log.AppendAsync(Entry(ClientOrigin.Http, "agent"), Ct);
        await _log.AppendAsync(Entry(null, "old"), Ct);
        await _log.AppendAsync(Entry(ClientOrigin.Remote, "claude-ai"), Ct);

        Assert.Equal("claude-ai", Assert.Single(vm.Entries).Client);
    }

    [Fact]
    public void Matching_by_origin_never_matches_entries_without_one()
    {
        var filter = new ActivityFilter { Origin = ClientOrigin.Pipe };

        Assert.True(ActivityViewModel.Matches(filter, Entry(ClientOrigin.Pipe, "a")));
        Assert.False(ActivityViewModel.Matches(filter, Entry(ClientOrigin.Remote, "a")));
        Assert.False(ActivityViewModel.Matches(filter, Entry(null, "a")));
        Assert.True(ActivityViewModel.Matches(new ActivityFilter(), Entry(null, "a")));
    }

    /// <summary>
    /// <see cref="RecordingActivityLog"/> with the origin filter of the real log, which the
    /// shared fake does not apply.
    /// </summary>
    private sealed class OriginFilteringLog : IActivityLog
    {
        private readonly RecordingActivityLog _inner = new();

        public event EventHandler<ActivityEntry>? Appended
        {
            add => _inner.Appended += value;
            remove => _inner.Appended -= value;
        }

        public ActivityFilter? LastFilter { get; private set; }

        public Task AppendAsync(ActivityEntry entry, CancellationToken cancellationToken = default) => _inner.AppendAsync(entry, cancellationToken);

        public async Task<IReadOnlyList<ActivityEntry>> QueryAsync(ActivityFilter filter, CancellationToken cancellationToken = default)
        {
            LastFilter = filter;
            var entries = await _inner.QueryAsync(filter with { Limit = int.MaxValue }, cancellationToken);
            return [.. entries.Where(e => filter.Origin is null || e.Origin == filter.Origin).Take(filter.Limit)];
        }

        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) =>
            _inner.PruneAsync(olderThan, cancellationToken);
    }
}
