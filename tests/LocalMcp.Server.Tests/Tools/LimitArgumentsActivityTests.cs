using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools;

/// <summary>
/// WP 4F: the limit arguments a call asked for are recorded in the activity entry's
/// <c>ArgumentsJson</c>, whether the call succeeds or fails, and left out when not given.
/// </summary>
public sealed class LimitArgumentsActivityTests
{
    public static TheoryData<string, string, string> Calls => new()
    {
        { "db_query", """{"profile":"local","sql":"select 1","max_rows":10,"max_bytes":2000,"timeout_seconds":5}""", """{"max_rows":10,"max_bytes":2000,"timeout_seconds":5}""" },
        { "db_query", """{"profile":"local","sql":"select 1","max_rows":10}""", """{"max_rows":10}""" },
        { "db_exec", """{"profile":"local","sql":"delete from t","timeout_seconds":5}""", """{"timeout_seconds":5}""" },
        { "db_schema", """{"profile":"local","schema":"s","max_bytes":2000}""", """{"schema":"s","max_bytes":2000}""" },
        { "workspace_query", """{"sql":"select 1","max_rows":10,"max_bytes":2000,"timeout_seconds":5}""", """{"max_rows":10,"max_bytes":2000,"timeout_seconds":5}""" },
        { "workspace_load", """{"profile":"local","sql":"select 1","table":"t","max_rows":10,"max_bytes":2000,"timeout_seconds":5}""", """{"table":"t","max_rows":10,"max_bytes":2000,"timeout_seconds":5}""" },
        { "workspace_load", """{"profile":"local","sql":"select 1","table":"t","replace":true,"timeout_seconds":3600}""", """{"table":"t","replace":true,"timeout_seconds":3600}""" },
        { "run_js", """{"script":"output(1)","timeout_seconds":5}""", """{"timeout_seconds":5}""" },
        { "run_saved_script", """{"name":"monthly","timeout_seconds":5}""", """{"name":"monthly","timeout_seconds":5}""" },
    };

    public static TheoryData<string, string> CallsWithoutLimits => new()
    {
        { "db_query", """{"profile":"local","sql":"select 1"}""" },
        { "db_exec", """{"profile":"local","sql":"delete from t"}""" },
        { "workspace_query", """{"sql":"select 1"}""" },
        { "run_js", """{"script":"output(1)"}""" },
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Limit_arguments_are_recorded(string tool, string arguments, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        // The fakes are not set up, so most calls fail; the entry is written either way.
        await client.CallToolAsync(tool, Parse(arguments), cancellationToken: ct);

        await WaitUntilAsync(() => server.Activity.Entries.Count == 1, ct);
        var entry = server.Activity.Entries.Single();
        Assert.Equal(tool, entry.Tool);
        Assert.Equal(expected, entry.ArgumentsJson);
    }

    [Theory]
    [MemberData(nameof(CallsWithoutLimits))]
    public async Task Calls_without_limits_record_none(string tool, string arguments)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        await client.CallToolAsync(tool, Parse(arguments), cancellationToken: ct);

        await WaitUntilAsync(() => server.Activity.Entries.Count == 1, ct);
        Assert.Null(server.Activity.Entries.Single().ArgumentsJson);
    }

    [Fact]
    public async Task A_rejected_limit_is_still_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_load", Parse("""{"profile":"local","sql":"select 1","table":"t","max_rows":0}"""), cancellationToken: ct), "USAGE");

        Assert.Contains("max_rows", message, StringComparison.Ordinal);
        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("""{"table":"t","max_rows":0}""", entry.ArgumentsJson);
        Assert.Equal(ErrorCode.Usage, entry.Error);
    }

    private static Dictionary<string, object?> Parse(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(p => p.Key, p => (object?)p.Value);
}
