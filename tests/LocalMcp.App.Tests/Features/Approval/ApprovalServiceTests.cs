using System.Collections.Concurrent;
using System.Threading.Channels;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Approval;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Approval;

public sealed class ApprovalServiceTests
{
    private readonly FakePresenter _presenter = new();
    private readonly ApprovalService _service;

    public ApprovalServiceTests()
    {
        _service = new ApprovalService(_presenter, new FakeTimeProvider(DateTimeOffset.UnixEpoch));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ApprovalRequest Request(string statement = "DELETE FROM t WHERE id = ?") =>
        new("claude-code", "session-1", "db_exec", "shop", statement, "[42]");

    [Fact]
    public async Task Allow_returns_allow_and_closes_the_prompt()
    {
        var task = _service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        Assert.Equal("claude-code", prompt.Client);
        Assert.Equal("session-1", prompt.SessionId);
        Assert.Equal("db_exec", prompt.Tool);
        Assert.Equal("shop", prompt.Profile);
        Assert.Equal("DELETE FROM t WHERE id = ?", prompt.Statement);
        Assert.Contains("42", prompt.Parameters, StringComparison.Ordinal);
        Assert.Single(_service.Pending);

        prompt.AllowCommand.Execute(null);

        Assert.Equal(ApprovalDecision.Allow, await task);
        Assert.Contains(prompt, _presenter.Closed);
        Assert.True(prompt.IsClosed);
        Assert.False(prompt.AllowCommand.CanExecute(null));
        Assert.Empty(_service.Pending);
    }

    [Fact]
    public async Task Deny_returns_deny()
    {
        var task = _service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        prompt.DenyCommand.Execute(null);

        Assert.Equal(ApprovalDecision.Deny, await task);
        Assert.Contains(prompt, _presenter.Closed);
    }

    [Fact]
    public async Task Closing_the_window_after_answering_keeps_the_answer()
    {
        var task = _service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        prompt.Allow();
        prompt.Deny(); // what the window does when it closes

        Assert.Equal(ApprovalDecision.Allow, await task);
    }

    [Fact]
    public async Task Cancellation_closes_the_prompt_and_throws()
    {
        using var cts = new CancellationTokenSource();
        var task = _service.RequestAsync(Request(), cts.Token);
        var prompt = await _presenter.NextShownAsync();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Contains(prompt, _presenter.Closed);
        Assert.True(prompt.IsClosed);
        Assert.Empty(_service.Pending);

        // A late click does nothing.
        prompt.Allow();
        Assert.False(prompt.Decision.IsCompleted);
    }

    [Fact]
    public async Task Server_timeout_through_the_token_throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var task = _service.RequestAsync(Request(), cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Single(_presenter.Closed);
    }

    [Fact]
    public async Task Already_cancelled_token_throws_without_showing_anything()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.RequestAsync(Request(), cts.Token));
        Assert.Empty(_presenter.Shown);
    }

    [Fact]
    public async Task Concurrent_requests_are_answered_independently()
    {
        using var cts = new CancellationTokenSource();
        var first = _service.RequestAsync(Request("UPDATE a SET x = 1"), Ct);
        var second = _service.RequestAsync(Request("UPDATE b SET x = 2"), Ct);
        var third = _service.RequestAsync(Request("UPDATE c SET x = 3"), cts.Token);
        var shown = new[] { await _presenter.NextShownAsync(), await _presenter.NextShownAsync(), await _presenter.NextShownAsync() };
        var a = shown.Single(p => p.Statement.Contains("a SET", StringComparison.Ordinal));
        var b = shown.Single(p => p.Statement.Contains("b SET", StringComparison.Ordinal));
        var c = shown.Single(p => p.Statement.Contains("c SET", StringComparison.Ordinal));
        Assert.Equal(3, _service.Pending.Count);

        b.Deny();
        Assert.Equal(ApprovalDecision.Deny, await second);
        Assert.False(first.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        Assert.False(first.IsCompleted);

        a.Allow();
        Assert.Equal(ApprovalDecision.Allow, await first);
        Assert.Equal(3, _presenter.Closed.Length);
        Assert.Empty(_service.Pending);
    }

    [Fact]
    public async Task Many_parallel_requests_all_complete()
    {
        var tasks = Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => _service.RequestAsync(Request($"UPDATE t SET n = {i}"), Ct), Ct))
            .ToList();
        for (var i = 0; i < 20; i++)
        {
            var prompt = await _presenter.NextShownAsync();
            if (prompt.Statement.EndsWith('0') || prompt.Statement.EndsWith('2'))
            {
                prompt.Allow();
            }
            else
            {
                prompt.Deny();
            }
        }

        var results = await Task.WhenAll(tasks);
        Assert.Equal(4, results.Count(r => r == ApprovalDecision.Allow)); // 0, 2, 10, 12
        Assert.Equal(16, results.Count(r => r == ApprovalDecision.Deny));
    }

    [Fact]
    public void Host_registers_the_window_service_as_the_approval_service()
    {
        using var host = AppComposition.BuildHost([], s => s.AddSingleton(AppPaths.ForTemp()));
        var service = host.Services.GetRequiredService<IApprovalService>();
        Assert.IsType<ApprovalService>(service);
        Assert.Same(service, host.Services.GetRequiredService<ApprovalService>());
        Assert.IsType<WindowApprovalPresenter>(host.Services.GetRequiredService<IApprovalPresenter>());
    }

    /// <summary>Records shown prompts; the test answers through the prompt like the window would.</summary>
    internal sealed class FakePresenter : IApprovalPresenter
    {
        private readonly ConcurrentQueue<ApprovalPromptViewModel> _shown = new();
        private readonly ConcurrentQueue<ApprovalPromptViewModel> _closed = new();
        private readonly ConcurrentQueue<ApprovalPromptViewModel> _activated = new();
        private readonly Channel<ApprovalPromptViewModel> _unread = Channel.CreateUnbounded<ApprovalPromptViewModel>();

        public ApprovalPromptViewModel[] Shown => _shown.ToArray();

        public ApprovalPromptViewModel[] Closed => _closed.ToArray();

        public Task ShowAsync(ApprovalPromptViewModel prompt)
        {
            _shown.Enqueue(prompt);
            Assert.True(_unread.Writer.TryWrite(prompt));
            return Task.CompletedTask;
        }

        public Task CloseAsync(ApprovalPromptViewModel prompt)
        {
            prompt.Expire();
            _closed.Enqueue(prompt);
            return Task.CompletedTask;
        }

        public ApprovalPromptViewModel[] Activated => _activated.ToArray();

        public Task ActivateAsync(ApprovalPromptViewModel prompt)
        {
            _activated.Enqueue(prompt);
            return Task.CompletedTask;
        }

        public async Task<ApprovalPromptViewModel> NextShownAsync() =>
            await _unread.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
