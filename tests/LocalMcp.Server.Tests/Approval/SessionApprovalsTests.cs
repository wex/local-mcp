using LocalMcp.Core.Contracts;
using LocalMcp.Core.Sql;
using LocalMcp.Server.Approval;
using LocalMcp.Testing;

namespace LocalMcp.Server.Tests.Approval;

public sealed class SessionApprovalsTests
{
    [Fact]
    public void The_key_covers_source_packages_and_Python_version()
    {
        var key = SessionApprovals.PythonKey("print(1)\n", ["six"], "3.14.0");

        Assert.Equal(64, key.Length);
        Assert.Equal(key, SessionApprovals.PythonKey("print(1)\n", ["six"], "3.14.0"));
        Assert.NotEqual(key, SessionApprovals.PythonKey("print(2)\n", ["six"], "3.14.0"));
        Assert.NotEqual(key, SessionApprovals.PythonKey("print(1)\n", ["six==1.17.0"], "3.14.0"));
        Assert.NotEqual(key, SessionApprovals.PythonKey("print(1)\n", [], "3.14.0"));
        Assert.NotEqual(key, SessionApprovals.PythonKey("print(1)\n", ["six"], "3.14.1"));

        // Length prefixes: moving text between the parts gives another key.
        Assert.NotEqual(SessionApprovals.PythonKey("a", ["bc"], "3"), SessionApprovals.PythonKey("ab", ["c"], "3"));
        Assert.NotEqual(SessionApprovals.PythonKey("a", ["b", "c"], "3"), SessionApprovals.PythonKey("a", ["b\n1:c"], "3"));
    }

    [Fact]
    public async Task Approvals_are_per_session_and_forgotten_when_it_ends()
    {
        var approvals = new SessionApprovals();
        approvals.Allow("s1", "k1");

        Assert.True(approvals.Covers("s1", "k1"));
        Assert.False(approvals.Covers("s1", "k2"));
        Assert.False(approvals.Covers("s2", "k1"));

        await approvals.SessionEndedAsync("s1");
        Assert.False(approvals.Covers("s1", "k1"));
        Assert.Equal(0, approvals.SessionCount);
    }

    [Fact]
    public void A_session_keeps_the_newest_keys_only()
    {
        var approvals = new SessionApprovals();
        for (var i = 0; i <= SessionApprovals.MaxKeysPerSession; i++)
        {
            approvals.Allow("s", $"k{i}");
        }

        Assert.False(approvals.Covers("s", "k0"));
        Assert.True(approvals.Covers("s", "k1"));
        Assert.True(approvals.Covers("s", $"k{SessionApprovals.MaxKeysPerSession}"));
    }

    [Fact]
    public async Task A_write_answered_with_allow_for_this_session_runs_once_like_allow()
    {
        var profiles = new InMemoryProfileStore([TestProfiles.Sqlite("main", writeMode: WriteMode.Ask)]);
        var approvals = new ScriptedApprovalService { Decision = ApprovalDecision.AllowForSession };
        var gate = new WriteGate(profiles, approvals, new SqlPreparer(), TimeProvider.System);
        var request = new ApprovalRequest("c", "s", "db_exec", "main", "DELETE FROM t", "[]");

        Assert.Equal(WriteAuthorization.Approved, await gate.AuthorizeAsync(request, null, TestContext.Current.CancellationToken));
        Assert.Equal(WriteAuthorization.Approved, await gate.AuthorizeAsync(request, null, TestContext.Current.CancellationToken));
        Assert.Equal(2, approvals.Requests.Count);
    }
}
