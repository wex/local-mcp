using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Server.Tests.Approval;

/// <summary>The write gate on its own, as Wave 2's run_js will use it.</summary>
public sealed class WriteGateTests
{
    private static ApprovalRequest Request(string profile = "db") => new("client", "session", "run_js", profile, "update t set a = ?", "[1]");

    private static (WriteGate Gate, ScriptedApprovalService Approvals, FakeTimeProvider Time) Create(WriteMode mode, bool enabled = true)
    {
        var approvals = new ScriptedApprovalService();
        var time = new FakeTimeProvider();
        var profiles = new InMemoryProfileStore(TestProfiles.Sqlite("DB", writeMode: mode) with { EnabledForAgents = enabled });
        return (new WriteGate(profiles, approvals, new LocalMcp.Core.Sql.SqlPreparer(), time), approvals, time);
    }

    [Fact]
    public async Task Allow_mode_passes_without_asking()
    {
        var (gate, approvals, _) = Create(WriteMode.Allow);
        await gate.AuthorizeAsync(Request(), TestContext.Current.CancellationToken);
        Assert.Empty(approvals.Requests);
    }

    [Theory]
    [InlineData("update t set a = 1; drop table t", "[]")]
    [InlineData("update t set a = ?", "[]")]
    [InlineData("update t set a = ?", "[1, 2]")]
    public async Task Invalid_statements_are_USAGE_before_any_prompt(string sql, string parametersJson)
    {
        var (gate, approvals, _) = Create(WriteMode.Ask);
        var request = Request() with { Statement = sql, ParametersJson = parametersJson };
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => gate.AuthorizeAsync(request, TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Empty(approvals.Requests);
    }

    [Fact]
    public async Task Never_mode_is_WRITE_NOT_ALLOWED()
    {
        var (gate, _, _) = Create(WriteMode.Never);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => gate.AuthorizeAsync(Request(), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.WriteNotAllowed, ex.Code);
    }

    [Fact]
    public async Task Disabled_profile_is_UNKNOWN_PROFILE()
    {
        var (gate, approvals, _) = Create(WriteMode.Ask, enabled: false);
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => gate.AuthorizeAsync(Request(), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.UnknownProfile, ex.Code);
        Assert.Empty(approvals.Requests);
    }

    [Fact]
    public async Task Ask_mode_passes_the_request_with_the_canonical_profile_name()
    {
        var (gate, approvals, _) = Create(WriteMode.Ask);
        await gate.AuthorizeAsync(Request("db"), TestContext.Current.CancellationToken);
        Assert.Equal(Request("DB"), Assert.Single(approvals.Requests));
    }

    [Fact]
    public async Task Ask_mode_times_out_after_two_minutes_of_fake_time()
    {
        var (gate, approvals, time) = Create(WriteMode.Ask);
        approvals.Hang = true;

        var task = gate.AuthorizeAsync(Request(), TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(2));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => task);
        Assert.Equal(ErrorCode.ApprovalTimeout, ex.Code);
        Assert.Equal(TimeSpan.FromMinutes(2), WriteGate.ApprovalTimeout);
    }

    [Fact]
    public async Task Caller_cancellation_while_asking_is_not_a_timeout()
    {
        var (gate, approvals, _) = Create(WriteMode.Ask);
        approvals.Hang = true;
        using var cts = new CancellationTokenSource();

        var task = gate.AuthorizeAsync(Request(), cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
