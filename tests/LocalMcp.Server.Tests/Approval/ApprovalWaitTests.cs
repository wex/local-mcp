using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Tests.Policy;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Approval;

/// <summary>
/// PLAN 7i: a script host reports the time its calls spent waiting for the user's answer
/// (<see cref="IScriptHost.ApprovalWait"/>), a wait in progress included; nothing else counts.
/// On a fake clock.
/// </summary>
public sealed class ApprovalWaitTests
{
    private static readonly Guid Principal = Guid.Parse("7c7c7c7c-0000-4000-8000-000000000001");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeTimeProvider NewTime() => new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void The_clock_counts_open_waits_once_and_only_while_open()
    {
        var time = NewTime();
        var clock = new ApprovalClock(time);
        Assert.Equal(TimeSpan.Zero, clock.Total);

        time.Advance(TimeSpan.FromSeconds(10));
        var first = clock.Begin();
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.True(clock.IsWaiting);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Total);

        // An overlapping wait (a script calling from two threads) does not count twice.
        var second = clock.Begin();
        time.Advance(TimeSpan.FromSeconds(2));
        first.Dispose();
        first.Dispose();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(6), clock.Total);
        second.Dispose();

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(clock.IsWaiting);
        Assert.Equal(TimeSpan.FromSeconds(6), clock.Total);
    }

    [Fact]
    public async Task The_gate_measures_only_the_wait_for_the_answer()
    {
        var time = NewTime();
        var approvals = new ManualApprovalService();
        var profiles = new InMemoryProfileStore(TestProfiles.Sqlite("ask", writeMode: WriteMode.Ask), TestProfiles.Sqlite("allow", writeMode: WriteMode.Allow));
        var gate = new WriteGate(profiles, approvals, new LocalMcp.Core.Sql.SqlPreparer(), time);
        var clock = new ApprovalClock(time);

        // No prompt: no wait.
        await gate.AuthorizeAsync(Request("allow", ClientOrigin.Pipe), null, null, clock, Ct);
        Assert.Equal(TimeSpan.Zero, clock.Total);

        var call = gate.AuthorizeAsync(Request("ask", ClientOrigin.Pipe), null, null, clock, Ct);
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        time.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Total);
        approvals.Open[0].Allow();
        Assert.Equal(WriteAuthorization.Approved, await call);

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Total);
    }

    [Fact]
    public async Task A_remote_pending_wait_counts_and_a_retry_that_finds_the_answer_waits_for_nothing()
    {
        var time = NewTime();
        var approvals = new ManualApprovalService();
        var profiles = new InMemoryProfileStore(TestProfiles.Sqlite("db", writeMode: WriteMode.Ask));
        using var pending = new PendingWriteApprovals(approvals, time);
        var gate = new WriteGate(profiles, approvals, new LocalMcp.Core.Sql.SqlPreparer(), time, pending);
        var clock = new ApprovalClock(time);
        Task<WriteAuthorization> ExecAsync() =>
            gate.AuthorizeAsync(Request("db", ClientOrigin.Remote), null, RemoteWriteWait.ForRetry(Principal, time.GetUtcNow() + TimeSpan.FromSeconds(25)), clock, Ct);

        var first = ExecAsync();
        await WaitUntilAsync(() => pending.Waiting == 1, Ct);
        time.Advance(TimeSpan.FromSeconds(8));
        Assert.Equal(TimeSpan.FromSeconds(8), clock.Total);
        time.Advance(RemoteWriteWait.MaxWait - TimeSpan.FromSeconds(8));
        Assert.Equal(ErrorCode.ApprovalPending, (await Assert.ThrowsAsync<LocalMcpException>(() => first)).Code);
        Assert.Equal(RemoteWriteWait.MaxWait, clock.Total);

        approvals.Open[0].Allow();
        await WaitUntilAsync(() => pending.OpenPrompts == 0, Ct);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(WriteAuthorization.ApprovedOnRetry, await ExecAsync());
        Assert.Equal(RemoteWriteWait.MaxWait, clock.Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_script_hosts_approval_wait_covers_its_prompts_and_nothing_else(bool remote)
    {
        var approvals = new ManualApprovalService();
        await using var harness = await PolicyHarness.StartAsync(
            [TestProfiles.Sqlite("sales", writeMode: WriteMode.Ask)],
            services => services.AddSingleton<IApprovalService>(approvals));
        var server = harness.Server;
        await server.Apis.SaveAsync(new ApiSource { Name = "shop", Kind = ApiKind.Rest, BaseUrl = "https://shop.example.com/api", WriteMode = WriteMode.Ask }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowedApis = ["shop"], AllowWrites = true });

        // Running the statement takes two seconds; that is not an approval wait.
        server.Runner.OnExec = (_, _) =>
        {
            server.Time.Advance(TimeSpan.FromSeconds(2));
            return Task.FromResult(new ExecResult(1, 2000));
        };

        var seen = new List<TimeSpan>();
        server.Scripts.OnRun = async (_, host, ct) =>
        {
            seen.Add(host.ApprovalWait);

            var exec = host.ExecAsync("sales", "update t set a = 1", [], ct);
            await WaitUntilAsync(() => approvals.Open.Count == 1, ct);
            server.Time.Advance(TimeSpan.FromSeconds(3));
            seen.Add(host.ApprovalWait);
            approvals.Open[0].Allow();
            await exec;
            seen.Add(host.ApprovalWait);

            var request = host.ApiRequestAsync("shop", new ApiRequest("POST", "v1/orders"), ct);
            await WaitUntilAsync(() => approvals.Open.Count == 1, ct);
            server.Time.Advance(TimeSpan.FromSeconds(4));
            approvals.Open[0].Allow();
            await request;
            server.Time.Advance(TimeSpan.FromSeconds(1));
            seen.Add(host.ApprovalWait);
            return new ScriptResult(null, string.Empty, false, 1);
        };

        var client = remote ? (await harness.RemoteAsync(Ct)).Client : await harness.LocalAsync(Ct);
        Success(await client.CallToolAsync("run_js", Args(("script", "conn.exec(...)")), cancellationToken: Ct));

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7)], seen);
        Assert.Equal(2, approvals.Prompts.Count);
        Assert.All(approvals.Prompts, p => Assert.Equal(remote ? ClientOrigin.Remote : ClientOrigin.Pipe, p.Request.Origin));
    }

    private static ApprovalRequest Request(string profile, ClientOrigin origin) =>
        new("agent", "session-1", "run_js", profile, "update t set a = ?", "[1]", origin);
}
