using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Server.Tools;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>A remote client's caps lower the limits of every query, load and script: the stricter value wins.</summary>
public sealed class RemoteCapsTests
{
    private static readonly ClientPolicy Capped = new()
    {
        AllowedProfiles = ["sales"],
        MaxRows = 100,
        MaxBytes = 4096,
        Timeout = TimeSpan.FromSeconds(20),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<PolicyHarness> StartAsync(ClientPolicy policy)
    {
        var harness = await PolicyHarness.StartAsync([LocalMcp.Testing.TestProfiles.Sqlite("sales")]);
        harness.Server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        harness.Server.Runner.OnSchema = (_, _, _, _) => Task.FromResult(new SchemaResult([], false, []));
        harness.Server.Loader.OnLoad = (_, request, _) => Task.FromResult(new LoadResult(Samples.Orders(2) with { Name = request.Table }, false, 1));
        await harness.SetPolicyAsync(policy);
        return harness;
    }

    [Fact]
    public async Task Db_query_gets_the_caps_when_the_call_asks_for_more_or_nothing()
    {
        await using var harness = await StartAsync(Capped);
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("db_query", Args(("profile", "sales"), ("sql", "select 1")), cancellationToken: Ct));
        Success(await remote.Client.CallToolAsync(
            "db_query",
            Args(("profile", "sales"), ("sql", "select 1"), ("max_rows", 500), ("max_bytes", 100_000), ("timeout_seconds", 60)),
            cancellationToken: Ct));

        Assert.All(harness.Server.Runner.Requests, r => Assert.Equal(new RequestedLimits(100, 4096, TimeSpan.FromSeconds(20)), r.Limits));
    }

    [Fact]
    public async Task Db_query_keeps_a_stricter_request()
    {
        await using var harness = await StartAsync(Capped);
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync(
            "db_query",
            Args(("profile", "sales"), ("sql", "select 1"), ("max_rows", 10), ("max_bytes", 50), ("timeout_seconds", 5)),
            cancellationToken: Ct));

        Assert.Equal(new RequestedLimits(10, 50, TimeSpan.FromSeconds(5)), Assert.Single(harness.Server.Runner.Requests).Limits);
    }

    [Fact]
    public async Task Without_caps_in_the_policy_the_request_passes_unchanged_and_local_sessions_are_never_capped()
    {
        await using var harness = await StartAsync(new ClientPolicy { AllowedProfiles = ["sales"], Timeout = null });
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        Success(await remote.Client.CallToolAsync("db_query", Args(("profile", "sales"), ("sql", "select 1"), ("max_rows", 7)), cancellationToken: Ct));
        await harness.SetPolicyAsync(Capped);
        Success(await local.CallToolAsync("db_query", Args(("profile", "sales"), ("sql", "select 1")), cancellationToken: Ct));

        Assert.Equal([new RequestedLimits(7), null], harness.Server.Runner.Requests.Select(r => r.Limits));
    }

    [Fact]
    public async Task Db_schema_and_the_workspace_query_get_the_caps()
    {
        await using var harness = await StartAsync(Capped);
        RequestedLimits? workspaceLimits = null;
        harness.Server.Workspaces.Configure = w => w.OnQuery = (_, _, limits, _) =>
        {
            workspaceLimits = limits;
            return Task.FromResult(Samples.QueryResult());
        };
        RequestedLimits? schemaLimits = null;
        harness.Server.Runner.OnSchema = (_, _, limits, _) =>
        {
            schemaLimits = limits;
            return Task.FromResult(new SchemaResult([], false, []));
        };
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("db_schema", Args(("profile", "sales"), ("max_bytes", 1000)), cancellationToken: Ct));
        Success(await remote.Client.CallToolAsync("workspace_query", Args(("sql", "select 1"), ("max_rows", 1000)), cancellationToken: Ct));

        Assert.Equal(new RequestedLimits(100, 1000, TimeSpan.FromSeconds(20)), schemaLimits);
        Assert.Equal(new RequestedLimits(100, 4096, TimeSpan.FromSeconds(20)), workspaceLimits);
    }

    [Fact]
    public async Task Workspace_load_gets_the_caps_and_keeps_a_stricter_request()
    {
        await using var harness = await StartAsync(Capped);
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("workspace_load", Args(("profile", "sales"), ("sql", "select 1"), ("table", "a")), cancellationToken: Ct));
        Success(await remote.Client.CallToolAsync(
            "workspace_load",
            Args(("profile", "sales"), ("sql", "select 1"), ("table", "b"), ("max_rows", 10), ("max_bytes", 50_000), ("timeout_seconds", 5)),
            cancellationToken: Ct));

        Assert.Equal(
            [new RequestedLoadLimits(100, 4096, TimeSpan.FromSeconds(20)), new RequestedLoadLimits(10, 4096, TimeSpan.FromSeconds(5))],
            harness.Server.Loader.Requests.Select(r => r.Limits));
    }

    [Fact]
    public async Task Scripts_get_the_time_and_size_caps_and_their_queries_the_result_caps()
    {
        await using var harness = await StartAsync(Capped);
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            await host.QueryAsync("sales", "select 1", [], ct);
            await host.WorkspaceQueryAsync("select 1", [], ct);
            return new ScriptResult(null, string.Empty, false, 1);
        };
        RequestedLimits? workspaceLimits = null;
        harness.Server.Workspaces.Configure = w => w.OnQuery = (_, _, limits, _) =>
        {
            workspaceLimits = limits;
            return Task.FromResult(Samples.QueryResult());
        };
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        Success(await remote.Client.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct));
        Assert.Equal(new RequestedLimits(100, 4096, TimeSpan.FromSeconds(20)), workspaceLimits);
        Success(await remote.Client.CallToolAsync("run_js", Args(("script", "x"), ("timeout_seconds", 3)), cancellationToken: Ct));
        Success(await local.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct));

        var limits = harness.Server.Scripts.Requests.Select(r => r.Limits).ToList();
        Assert.Equal(TimeSpan.FromSeconds(20), limits[0].Timeout);
        Assert.Equal(4096, limits[0].MaxOutputBytes);
        Assert.Equal(4096, limits[0].MaxConsoleBytes);
        Assert.Equal(TimeSpan.FromSeconds(3), limits[1].Timeout);
        Assert.Equal(ScriptLimits.Default, limits[2]);

        var queries = harness.Server.Runner.Requests.Select(r => r.Limits).ToList();
        Assert.Equal([new RequestedLimits(100, 4096, TimeSpan.FromSeconds(20)), new RequestedLimits(100, 4096, TimeSpan.FromSeconds(20)), null], queries);
    }

    [Fact]
    public async Task A_remote_call_that_outlasts_the_time_cap_fails_with_TIMEOUT()
    {
        await using var harness = await StartAsync(Capped with { Timeout = TimeSpan.FromSeconds(5) });
        var started = 0;
        harness.Server.Runner.OnQuery = async (_, ct) =>
        {
            Interlocked.Increment(ref started);
            await Task.Delay(Timeout.Infinite, ct);
            return Samples.QueryResult();
        };
        harness.Server.Runner.OnListTables = async (_, _, ct) =>
        {
            Interlocked.Increment(ref started);
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        };
        var remote = await harness.RemoteAsync(Ct);

        // db_tables has no limits of its own to lower: only the per-call cap stops it.
        var calls = new[]
        {
            ("db_query", Args(("profile", "sales"), ("sql", "select 1"))),
            ("db_tables", Args(("profile", "sales"))),
        };
        for (var i = 0; i < calls.Length; i++)
        {
            var (tool, args) = calls[i];
            var call = remote.Client.CallToolAsync(tool, args, cancellationToken: Ct).AsTask();
            var expected = i + 1;
            await WaitUntilAsync(() => Volatile.Read(ref started) == expected, Ct);
            harness.Server.Time.Advance(TimeSpan.FromSeconds(4));
            Assert.False(call.IsCompleted);
            harness.Server.Time.Advance(TimeSpan.FromSeconds(2));

            var message = Error(await call, "TIMEOUT");
            Assert.Equal(ToolExecutor.CallTimeoutMessage(TimeSpan.FromSeconds(5)), message);
        }

        Assert.Equal(2, harness.Server.Activity.Entries.Count);
        Assert.All(harness.Server.Activity.Entries, e => Assert.Equal((ErrorCode?)ErrorCode.Timeout, e.Error));
    }
}
