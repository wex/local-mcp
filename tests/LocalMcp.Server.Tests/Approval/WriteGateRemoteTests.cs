using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Server.Tests.Approval;

/// <summary>The write gate for requests from remote sessions (decision 0001, 4.6).</summary>
public sealed class WriteGateRemoteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ApprovalRequest Request(ClientOrigin origin) => new("cloud", "session", "run_saved_script: s", "db", "update t set a = ?", "[1]", origin);

    private static (WriteGate Gate, ScriptedApprovalService Approvals) Create(WriteMode mode)
    {
        var approvals = new ScriptedApprovalService();
        var profiles = new InMemoryProfileStore(TestProfiles.Sqlite("DB", writeMode: mode));
        return (new WriteGate(profiles, approvals, new LocalMcp.Core.Sql.SqlPreparer(), new FakeTimeProvider()), approvals);
    }

    private static WritePreApproval PreApproval() =>
        WritePreApproval.For(new SavedScript { Name = "s", Source = "x", AllowWritesWithoutAsking = true })!;

    [Fact]
    public async Task Allow_asks_for_a_remote_request_and_the_prompt_carries_the_origin()
    {
        var (gate, approvals) = Create(WriteMode.Allow);

        var result = await gate.AuthorizeAsync(Request(ClientOrigin.Remote), preApproval: null, Ct);

        Assert.Equal(WriteAuthorization.Approved, result);
        var asked = Assert.Single(approvals.Requests);
        Assert.Equal(ClientOrigin.Remote, asked.Origin);
        Assert.Equal("DB", asked.Profile);
    }

    [Theory]
    [InlineData(ClientOrigin.Pipe)]
    [InlineData(ClientOrigin.Http)]
    public async Task Allow_still_passes_without_asking_for_local_requests(ClientOrigin origin)
    {
        var (gate, approvals) = Create(WriteMode.Allow);

        Assert.Equal(WriteAuthorization.Allowed, await gate.AuthorizeAsync(Request(origin), preApproval: null, Ct));
        Assert.Empty(approvals.Requests);
    }

    [Fact]
    public async Task A_pre_approval_never_skips_the_prompt_for_a_remote_request()
    {
        var (gate, approvals) = Create(WriteMode.Ask);

        Assert.Equal(WriteAuthorization.PreApproved, await gate.AuthorizeAsync(Request(ClientOrigin.Pipe), PreApproval(), Ct));
        Assert.Empty(approvals.Requests);

        Assert.Equal(WriteAuthorization.Approved, await gate.AuthorizeAsync(Request(ClientOrigin.Remote), PreApproval(), Ct));
        Assert.Equal(ClientOrigin.Remote, Assert.Single(approvals.Requests).Origin);
    }

    [Fact]
    public async Task A_remote_denial_and_never_mode_refuse_as_for_any_client()
    {
        var (gate, approvals) = Create(WriteMode.Allow);
        approvals.Decision = ApprovalDecision.Deny;
        var denied = await Assert.ThrowsAsync<LocalMcpException>(() => gate.AuthorizeAsync(Request(ClientOrigin.Remote), preApproval: null, Ct));
        Assert.Equal(ErrorCode.ApprovalDenied, denied.Code);

        var (never, _) = Create(WriteMode.Never);
        var refused = await Assert.ThrowsAsync<LocalMcpException>(() => never.AuthorizeAsync(Request(ClientOrigin.Remote), PreApproval(), Ct));
        Assert.Equal(ErrorCode.WriteNotAllowed, refused.Code);
    }
}
