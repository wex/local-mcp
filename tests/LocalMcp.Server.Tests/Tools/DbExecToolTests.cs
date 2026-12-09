using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools;

public sealed class DbExecToolTests
{
    private static Dictionary<string, object?> Insert(string profile) =>
        Args(("profile", profile), ("sql", "insert into t (a, b) values (?, ?)"), ("params", JsonDocument.Parse("""[1, "two"]""").RootElement));

    private static async Task<TestServer> StartAsync(WriteMode mode)
    {
        var server = await TestServer.StartAsync([TestProfiles.Sqlite("Main", writeMode: mode)]);
        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(3, 7));
        return server;
    }

    [Fact]
    public async Task Write_mode_never_is_WRITE_NOT_ALLOWED_without_asking()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Never);
        var client = await server.ConnectAsync("x", ct);

        Error(await client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct), "WRITE_NOT_ALLOWED");

        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
        Assert.Equal(ErrorCode.WriteNotAllowed, server.Activity.Entries.Single().Error);
    }

    [Fact]
    public async Task Write_mode_allow_runs_without_asking()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Allow);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct));

        Assert.Equal("""{"rows_affected":3,"elapsed_ms":7}""", json.GetRawText());
        Assert.Empty(server.Approvals.Requests);
        var request = Assert.Single(server.Runner.Requests);
        Assert.Equal<object?>([1L, "two"], request.Parameters);
        Assert.Equal(3, server.Activity.Entries.Single().RowCount);
    }

    [Fact]
    public async Task Write_mode_ask_runs_after_the_user_allows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask);
        server.Approvals.Decision = ApprovalDecision.Allow;
        var client = await server.ConnectAsync("claude-desktop", ct);

        Success(await client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct));

        var approval = Assert.Single(server.Approvals.Requests);
        Assert.Equal("claude-desktop", approval.Client);
        Assert.Equal(server.Activity.Entries.Single().SessionId, approval.SessionId);
        Assert.Equal("db_exec", approval.Tool);
        Assert.Equal("Main", approval.Profile); // canonical name
        Assert.Equal("insert into t (a, b) values (?, ?)", approval.Statement);
        Assert.Equal("""[1,"two"]""", approval.ParametersJson);
        Assert.Single(server.Runner.Requests);
    }

    [Fact]
    public async Task Write_mode_ask_denied_is_APPROVAL_DENIED()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask);
        server.Approvals.Decision = ApprovalDecision.Deny;
        var client = await server.ConnectAsync("x", ct);

        Error(await client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct), "APPROVAL_DENIED");

        Assert.Single(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
        Assert.Equal(ErrorCode.ApprovalDenied, server.Activity.Entries.Single().Error);
    }

    [Fact]
    public async Task Write_mode_ask_unanswered_for_two_minutes_is_APPROVAL_TIMEOUT()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask);
        server.Approvals.Hang = true;
        var client = await server.ConnectAsync("x", ct);

        var call = client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct).AsTask();
        await WaitUntilAsync(() => server.Approvals.Requests.Count == 1, ct);

        server.Time.Advance(WriteGate.ApprovalTimeout - TimeSpan.FromSeconds(1));
        await Task.Delay(50, ct);
        Assert.False(call.IsCompleted);

        server.Time.Advance(TimeSpan.FromSeconds(1));
        Error(await call, "APPROVAL_TIMEOUT");

        Assert.Empty(server.Runner.Requests);
        var entry = server.Activity.Entries.Single();
        Assert.Equal(ErrorCode.ApprovalTimeout, entry.Error);
        Assert.Equal(120_000, entry.ElapsedMs);
    }

    [Fact]
    public async Task Pause_while_waiting_for_approval_is_PAUSED()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask);
        server.Approvals.Hang = true;
        var client = await server.ConnectAsync("x", ct);

        var call = client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct).AsTask();
        await WaitUntilAsync(() => server.Approvals.Requests.Count == 1, ct);
        server.Pause.Pause();

        Error(await call, "PAUSED");
        Assert.Empty(server.Runner.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unknown_or_disabled_profile_is_UNKNOWN_PROFILE_without_asking(bool exists)
    {
        var ct = TestContext.Current.CancellationToken;
        var disabled = TestProfiles.Sqlite("off", writeMode: WriteMode.Ask) with { EnabledForAgents = false };
        await using var server = await TestServer.StartAsync([disabled]);
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("db_exec", Insert(exists ? "off" : "nope"), cancellationToken: ct), "UNKNOWN_PROFILE");

        Assert.Contains("list_profiles", message, StringComparison.Ordinal);
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
    }

    [Theory]
    [InlineData(ErrorCode.QueryError, "QUERY_ERROR")]
    [InlineData(ErrorCode.ConnectionFailed, "CONNECTION_FAILED")]
    [InlineData(ErrorCode.Timeout, "TIMEOUT")]
    [InlineData(ErrorCode.Usage, "USAGE")]
    public async Task Runner_failures_map_to_their_code(ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Allow);
        server.Runner.OnExec = (_, _) => throw new LocalMcpException(code, "boom");
        var client = await server.ConnectAsync("x", ct);

        Error(await client.CallToolAsync("db_exec", Insert("main"), cancellationToken: ct), wire);
    }

    [Fact]
    public async Task Timeout_argument_maps_to_RequestedLimits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Allow);
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("db_exec", Args(("profile", "main"), ("sql", "delete from t"), ("timeout_seconds", 3)), cancellationToken: ct));

        var request = Assert.Single(server.Runner.Requests);
        Assert.Equal(new RequestedLimits(Timeout: TimeSpan.FromSeconds(3)), request.Limits);
        Assert.Empty(request.Parameters);
    }

    [Fact]
    public async Task Approval_without_params_shows_an_empty_array()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask);
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("db_exec", Args(("profile", "main"), ("sql", "delete from t")), cancellationToken: ct));

        Assert.Equal("[]", server.Approvals.Requests.Single().ParametersJson);
        Assert.Null(server.Activity.Entries.Single().ParametersJson);
    }
}
