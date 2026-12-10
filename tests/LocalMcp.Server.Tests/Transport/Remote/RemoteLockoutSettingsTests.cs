using System.Net;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Remote;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Transport.Remote;

/// <summary>
/// The failed-authentication lockout as settings (PLAN 7e): the remote listener applies new
/// values at once, without a restart and without ending sessions.
/// </summary>
public sealed class RemoteLockoutSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Query() => Args(("profile", "main"), ("sql", "select 1"));

    private static async Task<RemoteTestServer> StartWithProfileAsync()
    {
        var remote = await RemoteTestServer.StartAsync(profiles: [TestProfiles.Sqlite("main")]);
        remote.Server.Runner.OnQuery = (_, _) => Task.FromResult(new QueryResult([new ColumnInfo("id", "INT8")], [new JsonObject { ["id"] = 1 }], 1, false, 3));
        return remote;
    }

    [Fact]
    public void The_lockout_defaults_are_the_settings_defaults()
    {
        var defaults = new RemoteAccessOptions();
        var lockout = new FailedAuthLockout(new FakeTimeProvider());
        Assert.Equal(defaults.MaxFailedAuth, lockout.MaxFailures);
        Assert.Equal(defaults.FailedAuthWindow, lockout.Window);
        Assert.Equal(defaults.LockDuration, lockout.LockDuration);
    }

    [Fact]
    public void New_thresholds_apply_to_the_next_failure_and_a_running_lock_keeps_its_end()
    {
        var time = new FakeTimeProvider();
        var lockout = new FailedAuthLockout(time);
        Assert.False(lockout.RecordFailure());
        Assert.False(lockout.RecordFailure());

        // Lowered to 3: the two failures already counted still count.
        lockout.Configure(3, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
        Assert.Equal(3, lockout.MaxFailures);
        Assert.Equal(TimeSpan.FromSeconds(30), lockout.Window);
        Assert.Equal(TimeSpan.FromMinutes(2), lockout.LockDuration);
        Assert.True(lockout.RecordFailure());
        Assert.True(lockout.IsLocked(out var retryAfter));
        Assert.Equal(TimeSpan.FromMinutes(2), retryAfter);

        // A longer lock set during a lock does not stretch it.
        lockout.Configure(3, TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(lockout.IsLocked(out _));

        // The new, shorter window: failures 31 s apart never add up.
        for (var i = 0; i < 5; i++)
        {
            Assert.False(lockout.RecordFailure());
            time.Advance(TimeSpan.FromSeconds(31));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => lockout.Configure(0, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => lockout.Configure(3, TimeSpan.Zero, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Changed_lockout_values_apply_live_without_restarting_the_listener_or_ending_sessions()
    {
        await using var remote = await StartWithProfileAsync();
        var token = await remote.CreateTokenAsync("agent");
        var client = await remote.ConnectAsync(token.Value, Ct);
        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        var sessions = remote.Host.Sessions;
        var sessionId = Assert.Single(remote.RemoteSessions).SessionId;
        Assert.NotNull(sessions);
        Assert.Equal(FailedAuthLockout.DefaultMaxFailures, remote.Host.Lockout.MaxFailures);

        await remote.Settings.SaveAsync(remote.Settings.Current with
        {
            MaxFailedAuth = 3,
            FailedAuthWindow = TimeSpan.FromSeconds(30),
            LockDuration = TimeSpan.FromMinutes(2),
            ExtraRedirectHosts = ["teams.microsoft.com"],
        }, Ct);
        await WaitUntilAsync(() => remote.Host.Lockout.MaxFailures == 3, Ct);

        Assert.Equal(TimeSpan.FromSeconds(30), remote.Host.Lockout.Window);
        Assert.Equal(TimeSpan.FromMinutes(2), remote.Host.Lockout.LockDuration);
        Assert.Same(sessions, remote.Host.Sessions); // the same listener
        Assert.Equal(RemoteAccessState.Listening, remote.Status.State);
        Assert.Empty(remote.Observer.Ended);
        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Assert.Equal(sessionId, Assert.Single(remote.RemoteSessions).SessionId);

        // Three wrong credentials now lock it, for two minutes.
        using var raw = RemoteTestServer.RawClient();
        for (var i = 0; i < 3; i++)
        {
            using var wrong = await raw.SendAsync(remote.InitializeRequest($"lmcp_guess_{i}"), Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using (var locked = await raw.SendAsync(remote.InitializeRequest(token.Value), Ct))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        }

        remote.Server.Time.Advance(TimeSpan.FromMinutes(2));
        using var again = await raw.SendAsync(remote.InitializeRequest(token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task A_change_the_listener_is_built_from_still_restarts_it()
    {
        await using var remote = await StartWithProfileAsync();
        var sessions = remote.Host.Sessions;

        await remote.Settings.SaveAsync(remote.Settings.Current with { IdleTimeout = TimeSpan.FromMinutes(10), MaxFailedAuth = 4 }, Ct);
        await WaitUntilAsync(() => !ReferenceEquals(sessions, remote.Host.Sessions) && remote.Host.Sessions is not null, Ct);

        Assert.Equal(4, remote.Host.Lockout.MaxFailures);
    }
}
