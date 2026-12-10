using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Policy;
using LocalMcp.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Server.Tests.Approval;

/// <summary>
/// Wait, then retry, for a remote client's db_exec (PLAN 7e), through the write gate with a
/// fake clock: every path of <see cref="PendingWriteApprovals"/>.
/// </summary>
public sealed class PendingWriteApprovalsTests : IDisposable
{
    private static readonly Guid Principal = Guid.Parse("7a7a7a7a-0000-4000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("7a7a7a7a-0000-4000-8000-000000000002");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly ManualApprovalService _approvals = new();
    private readonly InMemoryProfileStore _profiles = new(TestProfiles.Sqlite("DB", writeMode: WriteMode.Ask));
    private readonly InMemoryClientPolicyStore _policies = new();
    private readonly InMemoryRemoteAccessSettings _remoteAccess = new();
    private readonly FakeRemoteTokens _tokens = new(Principal, Other);
    private readonly InMemoryOAuthClientStore _oauth = new();
    private readonly PendingWriteApprovals _pending;
    private readonly WriteGate _gate;

    public PendingWriteApprovalsTests()
    {
        _policies.SaveAsync(Principal, new ClientPolicy { AllowedProfiles = ["db"], AllowWrites = true }, Ct).GetAwaiter().GetResult();
        _policies.SaveAsync(Other, new ClientPolicy { AllowedProfiles = ["db"], AllowWrites = true }, Ct).GetAwaiter().GetResult();
        _remoteAccess.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = "https://tunnel.example.com" }, Ct).GetAwaiter().GetResult();
        _pending = new PendingWriteApprovals(
            _approvals,
            _time,
            new ClientPolicies([_policies], NullLogger<ClientPolicies>.Instance),
            [_policies],
            [_remoteAccess],
            [_tokens],
            [_oauth],
            NullLogger<PendingWriteApprovals>.Instance);
        _gate = new WriteGate(_profiles, _approvals, new LocalMcp.Core.Sql.SqlPreparer(), _time, _pending);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _pending.Dispose();

    /// <summary>A remote db_exec with a 25-second cap from now: it waits 20 s.</summary>
    private Task<WriteAuthorization> ExecAsync(string parametersJson = "[1]", Guid? principal = null, TimeSpan? cap = null, CancellationToken? ct = null) =>
        _gate.AuthorizeAsync(
            new ApprovalRequest("cloud-agent", "session-1", "db_exec", "db", "update t set a = ?", parametersJson, ClientOrigin.Remote),
            preApproval: null,
            RemoteWriteWait.ForRetry(principal ?? Principal, _time.GetUtcNow() + (cap ?? TimeSpan.FromSeconds(25))),
            ct ?? Ct);

    private async Task WaitingAsync(int calls = 1) => await ToolResultAssert.WaitUntilAsync(() => _pending.Waiting == calls, Ct);

    /// <summary>The registry has taken in every answer (prompts answer asynchronously).</summary>
    private async Task AnsweredAsync() => await ToolResultAssert.WaitUntilAsync(() => _pending.OpenPrompts == 0, Ct);

    /// <summary>Starts a call, lets its 20-second wait pass and returns the APPROVAL_PENDING message.</summary>
    private async Task<string> PendingAsync(string parametersJson = "[1]", Guid? principal = null)
    {
        var call = ExecAsync(parametersJson, principal);
        await WaitingAsync();
        _time.Advance(RemoteWriteWait.MaxWait);
        var error = await Assert.ThrowsAsync<LocalMcpException>(() => call);
        Assert.Equal(ErrorCode.ApprovalPending, error.Code);
        return error.Message;
    }

    private static async Task<LocalMcpException> FailsAsync(Task call, ErrorCode code)
    {
        var error = await Assert.ThrowsAsync<LocalMcpException>(() => call);
        Assert.Equal(code, error.Code);
        return error;
    }

    [Fact]
    public async Task An_answer_inside_the_wait_is_used_at_once()
    {
        var call = ExecAsync();
        await WaitingAsync();

        var prompt = Assert.Single(_approvals.Open);
        Assert.True(prompt.Request.RunsOnRetry);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromMinutes(10), prompt.Request.Deadline);
        Assert.Equal(ClientOrigin.Remote, prompt.Request.Origin);
        Assert.Equal("DB", prompt.Request.Profile);
        prompt.Allow();

        Assert.Equal(WriteAuthorization.Approved, await call);
        Assert.Equal(0, _pending.Count);
    }

    [Fact]
    public async Task Unanswered_the_call_is_pending_and_the_prompt_stays_open()
    {
        var message = await PendingAsync();

        Assert.Contains("call db_exec again with exactly the same profile, sql and params within 10 minutes", message, StringComparison.Ordinal);
        Assert.Contains("approve it there", message, StringComparison.Ordinal);
        var prompt = Assert.Single(_approvals.Prompts);
        Assert.False(prompt.IsClosed);
        Assert.Equal(1, _pending.Count);
    }

    [Fact]
    public async Task Allowed_after_pending_the_retry_runs_once_and_the_next_identical_call_asks_again()
    {
        await PendingAsync();
        Assert.Single(_approvals.Prompts).Allow();
        await AnsweredAsync();

        // The answer is already there: no wait, no new prompt.
        Assert.Equal(WriteAuthorization.ApprovedOnRetry, await ExecAsync());
        Assert.Single(_approvals.Prompts);
        Assert.Equal(0, _pending.Count);

        // One run per approval.
        var again = ExecAsync();
        await WaitingAsync();
        Assert.Equal(2, _approvals.Prompts.Count);
        _time.Advance(RemoteWriteWait.MaxWait);
        await FailsAsync(again, ErrorCode.ApprovalPending);
    }

    [Fact]
    public async Task A_retry_joins_the_open_prompt_and_waits_for_the_answer()
    {
        _time.Advance(TimeSpan.FromMinutes(3));
        await PendingAsync();
        _time.Advance(TimeSpan.FromMinutes(4));

        var retry = ExecAsync();
        await WaitingAsync();
        Assert.Single(_approvals.Prompts);
        Assert.Single(_approvals.Prompts).Allow();

        Assert.Equal(WriteAuthorization.ApprovedOnRetry, await retry);
    }

    [Fact]
    public async Task An_unanswered_retry_is_pending_again_with_the_time_left()
    {
        await PendingAsync();
        _time.Advance(TimeSpan.FromMinutes(8));

        var retry = ExecAsync();
        await WaitingAsync();
        _time.Advance(RemoteWriteWait.MaxWait);
        var error = await FailsAsync(retry, ErrorCode.ApprovalPending);

        Assert.Contains("within 2 minutes", error.Message, StringComparison.Ordinal);
        Assert.Single(_approvals.Prompts);
    }

    [Fact]
    public async Task Denied_the_next_retry_fails_and_then_the_entry_is_gone()
    {
        await PendingAsync();
        Assert.Single(_approvals.Prompts).Deny();
        await AnsweredAsync();

        var denied = await FailsAsync(ExecAsync(), ErrorCode.ApprovalDenied);
        Assert.Contains("denied", denied.Message, StringComparison.Ordinal);
        Assert.Equal(0, _pending.Count);

        // A later identical call asks again.
        var again = ExecAsync();
        await WaitingAsync();
        Assert.Equal(2, _approvals.Prompts.Count);
        _approvals.Open.Single().Allow();
        Assert.Equal(WriteAuthorization.Approved, await again);
    }

    [Fact]
    public async Task A_denial_inside_the_wait_fails_at_once()
    {
        var call = ExecAsync();
        await WaitingAsync();
        Assert.Single(_approvals.Open).Deny();

        await FailsAsync(call, ErrorCode.ApprovalDenied);
        Assert.Equal(0, _pending.Count);
    }

    [Fact]
    public async Task Unanswered_for_ten_minutes_the_prompt_closes_and_the_retry_times_out()
    {
        await PendingAsync();
        _time.Advance(RemoteWriteWait.PendingLifetime);

        var prompt = Assert.Single(_approvals.Prompts);
        await AnsweredAsync();
        Assert.True(prompt.WasCancelled);

        var timeout = await FailsAsync(ExecAsync(), ErrorCode.ApprovalTimeout);
        Assert.Contains("10 minutes", timeout.Message, StringComparison.Ordinal);
        Assert.Equal(0, _pending.Count);
        Assert.Single(_approvals.Prompts);
    }

    [Fact]
    public async Task An_approval_not_used_before_the_deadline_lapses()
    {
        await PendingAsync();
        Assert.Single(_approvals.Prompts).Allow();
        await AnsweredAsync();
        _time.Advance(RemoteWriteWait.PendingLifetime);

        var again = ExecAsync();
        await WaitingAsync();
        Assert.Equal(2, _approvals.Prompts.Count);
        _time.Advance(RemoteWriteWait.MaxWait);
        await FailsAsync(again, ErrorCode.ApprovalPending);
    }

    [Fact]
    public async Task Different_parameters_or_a_different_client_get_their_own_prompt()
    {
        await PendingAsync("[1]");

        await PendingAsync("[2]");
        Assert.Equal(2, _approvals.Prompts.Count);

        await PendingAsync("[1]", principal: Other);
        Assert.Equal(3, _approvals.Prompts.Count);

        // Whitespace in the parameters does not make another statement.
        _approvals.Prompts[0].Allow();
        await ToolResultAssert.WaitUntilAsync(() => _pending.OpenPrompts == 2, Ct);
        Assert.Equal(WriteAuthorization.ApprovedOnRetry, await ExecAsync("[ 1 ]"));

        Assert.False(_approvals.Prompts[1].IsClosed);
        Assert.False(_approvals.Prompts[2].IsClosed);
    }

    [Fact]
    public async Task The_wait_ends_five_seconds_before_the_calls_cap()
    {
        var call = ExecAsync(cap: TimeSpan.FromSeconds(15));
        await WaitingAsync();

        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(call.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));

        await FailsAsync(call, ErrorCode.ApprovalPending);
    }

    [Fact]
    public async Task Without_time_left_in_the_call_the_prompt_opens_and_the_call_is_pending_at_once()
    {
        await FailsAsync(ExecAsync(cap: TimeSpan.FromSeconds(4)), ErrorCode.ApprovalPending);

        Assert.False(Assert.Single(_approvals.Prompts).IsClosed);
    }

    [Fact]
    public async Task Cancelling_the_call_leaves_the_prompt_open()
    {
        using var cts = new CancellationTokenSource();
        var call = ExecAsync(ct: cts.Token);
        await WaitingAsync();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.False(Assert.Single(_approvals.Prompts).IsClosed);
        Assert.Equal(0, _pending.Waiting);
    }

    [Fact]
    public async Task A_retry_goes_through_every_check_again()
    {
        await PendingAsync();
        Assert.Single(_approvals.Prompts).Allow();

        var profile = (await _profiles.FindAsync("DB", Ct))!;
        await _profiles.SaveAsync(profile with { WriteMode = WriteMode.Never }, Ct);
        await FailsAsync(ExecAsync(), ErrorCode.WriteNotAllowed);

        await _profiles.SaveAsync(profile with { EnabledForAgents = false }, Ct);
        await FailsAsync(ExecAsync(), ErrorCode.UnknownProfile);

        await _profiles.SaveAsync(profile, Ct);
        await FailsAsync(ExecAsync("[1, 2]"), ErrorCode.Usage);
        Assert.Single(_approvals.Prompts);
    }

    [Fact]
    public async Task Revoking_the_clients_token_closes_its_prompts_only()
    {
        await PendingAsync();
        await PendingAsync(principal: Other);
        var mine = _approvals.Prompts[0];
        var theirs = _approvals.Prompts[1];

        await _tokens.RevokeAsync(Principal, Ct);

        await ToolResultAssert.WaitUntilAsync(() => mine.IsClosed, Ct);
        Assert.True(mine.WasCancelled);
        Assert.False(theirs.IsClosed);
        Assert.Equal(1, _pending.Count);
    }

    [Fact]
    public async Task A_call_waiting_on_a_withdrawn_prompt_fails_as_not_allowed()
    {
        await PendingAsync();
        var retry = ExecAsync();
        await WaitingAsync();

        await _tokens.RevokeAsync(Principal, Ct);

        var error = await FailsAsync(retry, ErrorCode.NotAllowedForClient);
        Assert.Contains("withdrawn", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Revoking_an_oauth_grant_closes_its_prompts()
    {
        var client = Guid.Parse("7a7a7a7a-0000-4000-8000-000000000003");
        _oauth.Add(new OAuthClient(client, "chatgpt", "ChatGPT", "chatgpt.com", _time.GetUtcNow(), null));
        await _policies.SaveAsync(client, new ClientPolicy { AllowedProfiles = ["db"], AllowWrites = true }, Ct);
        await PendingAsync(principal: client);
        var prompt = Assert.Single(_approvals.Prompts);

        // Another store's change leaves it alone.
        await _tokens.RevokeAsync(Other, Ct);
        await Task.Delay(50, Ct);
        Assert.False(prompt.IsClosed);

        await _oauth.RevokeAsync(client, Ct);
        await ToolResultAssert.WaitUntilAsync(() => prompt.IsClosed, Ct);
    }

    [Fact]
    public async Task A_policy_that_loses_writes_closes_the_clients_prompts()
    {
        await PendingAsync();
        await PendingAsync(principal: Other);

        await _policies.SaveAsync(Principal, new ClientPolicy { AllowedProfiles = ["db"] }, Ct);

        await ToolResultAssert.WaitUntilAsync(() => _approvals.Prompts[0].IsClosed, Ct);
        Assert.False(_approvals.Prompts[1].IsClosed);
    }

    [Fact]
    public async Task Turning_remote_access_off_closes_every_prompt()
    {
        await PendingAsync();
        await PendingAsync(principal: Other);
        _approvals.Prompts[0].Allow();

        await _remoteAccess.SaveAsync(_remoteAccess.Current with { Enabled = false }, Ct);

        await ToolResultAssert.WaitUntilAsync(() => _approvals.Prompts.All(p => p.IsClosed) && _pending.Count == 0, Ct);
        Assert.True(_approvals.Prompts[1].WasCancelled);
    }

    [Fact]
    public async Task A_scripts_write_waits_in_the_short_window_and_unanswered_is_denied_and_closed()
    {
        var call = _gate.AuthorizeAsync(
            new ApprovalRequest("cloud-agent", "session-1", "run_js", "db", "update t set a = ?", "[1]", ClientOrigin.Remote),
            preApproval: null,
            RemoteWriteWait.ShortWindow(Principal, _time.GetUtcNow() + TimeSpan.FromSeconds(25)),
            Ct);
        var prompt = Assert.Single(_approvals.Open);
        Assert.False(prompt.Request.RunsOnRetry);
        Assert.Equal(_time.GetUtcNow() + RemoteWriteWait.MaxWait, prompt.Request.Deadline);

        _time.Advance(RemoteWriteWait.MaxWait);

        var error = await FailsAsync(call, ErrorCode.ApprovalTimeout);
        Assert.Contains("within 20 seconds", error.Message, StringComparison.Ordinal);
        Assert.Contains("cannot wait", error.Message, StringComparison.Ordinal);
        Assert.Contains("db_exec", error.Message, StringComparison.Ordinal);
        Assert.True(prompt.WasCancelled);
        Assert.Equal(0, _pending.Count);
    }

    [Fact]
    public async Task A_scripts_write_answered_in_the_window_runs()
    {
        var call = _gate.AuthorizeAsync(
            new ApprovalRequest("cloud-agent", "session-1", "run_js", "db", "update t set a = ?", "[1]", ClientOrigin.Remote),
            preApproval: null,
            RemoteWriteWait.ShortWindow(Principal, _time.GetUtcNow() + TimeSpan.FromSeconds(12)),
            Ct);
        var prompt = Assert.Single(_approvals.Open);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(7), prompt.Request.Deadline);
        prompt.Allow();

        Assert.Equal(WriteAuthorization.Approved, await call);
    }

    [Fact]
    public async Task A_scripts_write_without_time_left_is_denied_without_a_prompt()
    {
        var call = _gate.AuthorizeAsync(
            new ApprovalRequest("cloud-agent", "session-1", "run_js", "db", "update t set a = ?", "[1]", ClientOrigin.Remote),
            preApproval: null,
            RemoteWriteWait.ShortWindow(Principal, _time.GetUtcNow() + TimeSpan.FromSeconds(5)),
            Ct);

        var error = await FailsAsync(call, ErrorCode.ApprovalTimeout);
        Assert.Equal(WriteGate.NoTimeToAskMessage, error.Message);
        Assert.Empty(_approvals.Prompts);
    }

    [Fact]
    public async Task A_local_write_still_waits_two_minutes_without_a_deadline()
    {
        var call = _gate.AuthorizeAsync(new ApprovalRequest("code", "session-1", "db_exec", "db", "update t set a = ?", "[1]", ClientOrigin.Http), Ct);
        var prompt = Assert.Single(_approvals.Open);
        Assert.Null(prompt.Request.Deadline);
        Assert.False(prompt.Request.RunsOnRetry);

        _time.Advance(TimeSpan.FromSeconds(119));
        Assert.False(call.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));

        var error = await FailsAsync(call, ErrorCode.ApprovalTimeout);
        Assert.Contains("2 minutes", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, _pending.Count);
    }

    [Fact]
    public void The_wait_is_at_most_20_seconds_and_ends_5_seconds_before_the_cap()
    {
        var now = _time.GetUtcNow();
        Assert.Equal(TimeSpan.FromSeconds(20), RemoteWriteWait.ForRetry(Principal, null).WaitAt(now));
        Assert.Equal(TimeSpan.FromSeconds(20), RemoteWriteWait.ForRetry(Principal, now + TimeSpan.FromSeconds(60)).WaitAt(now));
        Assert.Equal(TimeSpan.FromSeconds(10), RemoteWriteWait.ForRetry(Principal, now + TimeSpan.FromSeconds(15)).WaitAt(now));
        Assert.Equal(TimeSpan.Zero, RemoteWriteWait.ForRetry(Principal, now + TimeSpan.FromSeconds(5)).WaitAt(now));
        Assert.Equal(TimeSpan.Zero, RemoteWriteWait.ShortWindow(Principal, now - TimeSpan.FromSeconds(1)).WaitAt(now));
        Assert.Null(RemoteWriteWait.EndOf(now, null));
        Assert.Equal(now + TimeSpan.FromSeconds(25), RemoteWriteWait.EndOf(now, TimeSpan.FromSeconds(25)));
    }

    [Theory]
    [InlineData("[1, \"a\", null, true]", "[1,\"a\",null,true]")]
    [InlineData(" [ \"\\u0041\" ] ", "[\"A\"]")]
    [InlineData("", "[]")]
    [InlineData("[{\"b\":1,\"a\":2}]", "[{\"a\":2,\"b\":1}]")]
    [InlineData("[1.0]", "[1.0]")]
    public void Parameters_compare_in_canonical_json(string json, string canonical) =>
        Assert.Equal(canonical, CanonicalJson.Of(json));

    /// <summary>Remote tokens; revoking one raises <see cref="Changed"/> like the real store.</summary>
    private sealed class FakeRemoteTokens(params Guid[] ids) : IClientTokenStore
    {
        private readonly List<ClientToken> _tokens = [.. ids.Select(id => new ClientToken(id, $"t{id:N}", DateTimeOffset.UnixEpoch, null, ClientTokenKind.Remote))];

        public event EventHandler? Changed;

        public Task<IReadOnlyList<ClientToken>> ListAsync(CancellationToken cancellationToken = default)
        {
            lock (_tokens)
            {
                return Task.FromResult<IReadOnlyList<ClientToken>>([.. _tokens]);
            }
        }

        public Task RevokeAsync(Guid id, CancellationToken cancellationToken = default)
        {
            lock (_tokens)
            {
                _tokens.RemoveAll(t => t.Id == id);
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<NewClientToken> CreateAsync(string label, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<NewClientToken> CreateAsync(string label, ClientTokenKind kind, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ClientToken?> VerifyAsync(string presented, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
