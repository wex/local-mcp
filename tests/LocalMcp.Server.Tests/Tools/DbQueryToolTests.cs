using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools;

public sealed class DbQueryToolTests
{
    private static QueryResult TwoRows(bool truncated = false) => new(
        [new ColumnInfo("id", "INT8"), new ColumnInfo("foo", "TEXT")],
        [new JsonObject { ["id"] = 1, ["foo"] = "bar" }, new JsonObject { ["id"] = 2, ["foo"] = null }],
        2,
        truncated,
        12);

    [Fact]
    public async Task Returns_the_SPEC_6_result_shape()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(TwoRows());
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select id, foo from t")), cancellationToken: ct));

        Assert.Equal(
            """{"columns":[{"name":"id","type":"INT8"},{"name":"foo","type":"TEXT"}],"rows":[{"id":1,"foo":"bar"},{"id":2,"foo":null}],"row_count":2,"truncated":false,"elapsed_ms":12}""",
            json.GetRawText());

        var request = Assert.Single(server.Runner.Requests);
        Assert.Equal("local", request.Profile);
        Assert.Equal("select id, foo from t", request.Sql);
        Assert.Empty(request.Parameters);
        Assert.Null(request.Limits);
    }

    [Fact]
    public async Task Truncated_result_says_so()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(TwoRows(truncated: true));
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1")), cancellationToken: ct));

        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Contains("LIMIT", json.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Params_are_converted_and_bound_in_order()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(TwoRows());
        var client = await server.ConnectAsync("x", ct);

        var @params = JsonDocument.Parse("""[null, "text", 42, -7, 9223372036854775808, 1.5, 1e300, true, false, 0.1]""").RootElement;
        Success(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select ?"), ("params", @params)), cancellationToken: ct));

        var values = Assert.Single(server.Runner.Requests).Parameters;
        Assert.Equal<object?>(
            [null, "text", 42L, -7L, 9223372036854775808m, 1.5m, 1e300, true, false, 0.1m],
            values);
        Assert.Equal(
            [null, typeof(string), typeof(long), typeof(long), typeof(decimal), typeof(decimal), typeof(double), typeof(bool), typeof(bool), typeof(decimal)],
            values.Select(v => v?.GetType()));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("""[null,"text",42,-7,9223372036854775808,1.5,1e300,true,false,0.1]""", entry.ParametersJson);
    }

    [Theory]
    [InlineData("""[[1, 2]]""", "params[0] is an array")]
    [InlineData("""[1, {"a": 1}]""", "params[1] is an object")]
    public async Task Array_or_object_parameter_is_USAGE(string @params, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var message = Error(
            await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select ?"), ("params", JsonDocument.Parse(@params).RootElement)), cancellationToken: ct),
            "USAGE");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Empty(server.Runner.Requests);
    }

    [Fact]
    public async Task Limit_arguments_map_to_RequestedLimits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => Task.FromResult(TwoRows());
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync(
            "db_query",
            Args(("profile", "local"), ("sql", "select 1"), ("max_rows", 10), ("max_bytes", 2048), ("timeout_seconds", 5)),
            cancellationToken: ct));
        Success(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1"), ("max_rows", 3)), cancellationToken: ct));

        var requests = server.Runner.Requests;
        Assert.Equal(new RequestedLimits(10, 2048, TimeSpan.FromSeconds(5)), requests[0].Limits);
        Assert.Equal(new RequestedLimits(MaxRows: 3), requests[1].Limits);
    }

    [Theory]
    [InlineData("max_rows", 0)]
    [InlineData("max_bytes", -1)]
    [InlineData("timeout_seconds", 0)]
    public async Task Non_positive_limit_is_USAGE(string name, int value)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1"), (name, value)), cancellationToken: ct), "USAGE");
        Assert.Contains(name, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_or_wrongly_typed_arguments_are_USAGE_and_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var missing = Error(await client.CallToolAsync("db_query", Args(("sql", "select 1")), cancellationToken: ct), "USAGE");
        Assert.Equal("The argument 'profile' is required.", missing);

        var blank = Error(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "  ")), cancellationToken: ct), "USAGE");
        Assert.Equal("The argument 'sql' is required.", blank);

        var notArray = Error(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select ?"), ("params", "[1]")), cancellationToken: ct), "USAGE");
        Assert.Equal("The argument 'params' must be an array, not a string.", notArray);

        var notInteger = Error(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1"), ("max_rows", "ten")), cancellationToken: ct), "USAGE");
        Assert.Equal("The argument 'max_rows' must be an integer, not a string.", notInteger);

        Assert.Empty(server.Runner.Requests);
        var entries = server.Activity.Entries;
        Assert.Equal(4, entries.Count);
        Assert.All(entries, e => Assert.Equal(ErrorCode.Usage, e.Error));
        Assert.All(entries, e => Assert.Equal("db_query", e.Tool));
        Assert.Equal("\"[1]\"", entries[2].ParametersJson);
    }

    /// <summary>Every code the query pipeline can throw reaches the agent unchanged, with its message.</summary>
    [Theory]
    [InlineData(ErrorCode.Usage, "USAGE")]
    [InlineData(ErrorCode.UnknownProfile, "UNKNOWN_PROFILE")]
    [InlineData(ErrorCode.QueryError, "QUERY_ERROR")]
    [InlineData(ErrorCode.ReadOnlyViolation, "READ_ONLY_VIOLATION")]
    [InlineData(ErrorCode.WriteNotAllowed, "WRITE_NOT_ALLOWED")]
    [InlineData(ErrorCode.LimitExceeded, "LIMIT_EXCEEDED")]
    [InlineData(ErrorCode.ConnectionFailed, "CONNECTION_FAILED")]
    [InlineData(ErrorCode.Timeout, "TIMEOUT")]
    [InlineData(ErrorCode.Cancelled, "CANCELLED")]
    [InlineData(ErrorCode.ScriptError, "SCRIPT_ERROR")]
    [InlineData(ErrorCode.Paused, "PAUSED")]
    [InlineData(ErrorCode.Internal, "INTERNAL")]
    public async Task LocalMcpException_maps_to_its_code(ErrorCode code, string wire)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => throw new LocalMcpException(code, $"message for {wire}");
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1")), cancellationToken: ct), wire);

        Assert.Equal($"message for {wire}", message);
        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal(code, entry.Error);
        Assert.Equal($"message for {wire}", entry.Message);
        Assert.Null(entry.RowCount);
    }

    [Fact]
    public async Task Unexpected_exception_is_INTERNAL_with_a_generic_message()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) => throw new InvalidOperationException("Password=hunter2 in a driver bug");
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1")), cancellationToken: ct);
        var message = Error(result, "INTERNAL");

        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", server.Activity.Entries.Single().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_cancellation_cancels_the_query_and_is_logged_as_CANCELLED()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var started = new TaskCompletionSource();
        var queryCancelled = new TaskCompletionSource();
        server.Runner.OnQuery = async (_, token) =>
        {
            using var registration = token.Register(() => queryCancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };
        var client = await server.ConnectAsync("x", ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var call = client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select pg_sleep(100)")), cancellationToken: cts.Token).AsTask();
        await started.Task.WaitAsync(ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await queryCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await WaitUntilAsync(() => server.Activity.Entries.Count == 1, ct);
        Assert.Equal(ErrorCode.Cancelled, server.Activity.Entries.Single().Error);
    }

    [Fact]
    public async Task Pausing_cancels_a_running_query_with_PAUSED()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var started = new TaskCompletionSource();
        server.Runner.OnQuery = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };
        var client = await server.ConnectAsync("x", ct);

        var call = client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1")), cancellationToken: ct).AsTask();
        await started.Task.WaitAsync(ct);
        server.Pause.Pause();

        Error(await call, "PAUSED");
        Assert.Equal(ErrorCode.Paused, server.Activity.Entries.Single().Error);
    }

    [Fact]
    public async Task Activity_entry_records_the_call()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Runner.OnQuery = (_, _) =>
        {
            server.Time.Advance(TimeSpan.FromMilliseconds(250));
            return Task.FromResult(TwoRows());
        };
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync(
            "db_query",
            Args(("profile", "local"), ("sql", "select * from t where a = ?"), ("params", JsonDocument.Parse("[\"x\"]").RootElement)),
            cancellationToken: ct));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal(server.Time.GetUtcNow() - TimeSpan.FromMilliseconds(250), entry.Timestamp);
        Assert.Equal("claude-code", entry.Client);
        Assert.Equal(32, entry.SessionId.Length);
        Assert.Equal("db_query", entry.Tool);
        Assert.Equal("local", entry.Profile);
        Assert.Equal("select * from t where a = ?", entry.Statement);
        Assert.Equal("[\"x\"]", entry.ParametersJson);
        Assert.Equal(2, entry.RowCount);
        Assert.Equal(250, entry.ElapsedMs);
        Assert.Null(entry.Error);
        Assert.Null(entry.Message);
    }

    [Fact]
    public async Task Activity_log_failure_does_not_fail_the_call()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(configure: s => s.AddSingleton<IActivityLog>(new ThrowingActivityLog()));
        server.Runner.OnQuery = (_, _) => Task.FromResult(TwoRows());
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("db_query", Args(("profile", "local"), ("sql", "select 1")), cancellationToken: ct));
        Error(await client.CallToolAsync("db_query", Args(("sql", "select 1")), cancellationToken: ct), "USAGE");
    }
}

internal sealed class ThrowingActivityLog : IActivityLog
{
    public event EventHandler<ActivityEntry>? Appended;

    public Task AppendAsync(ActivityEntry entry, CancellationToken cancellationToken = default)
    {
        Appended?.Invoke(this, entry);
        throw new IOException("disk full");
    }

    public Task<IReadOnlyList<ActivityEntry>> QueryAsync(ActivityFilter filter, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
