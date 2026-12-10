using System.Collections.Concurrent;
using LocalMcp.App.Features.Approval;
using LocalMcp.App.Shell.Tray;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Approval;

/// <summary>A remote client's prompt (PLAN 7e): time left, the retry note, the Windows notification.</summary>
public sealed class ApprovalRemotePromptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ApprovalRequest Remote(TimeSpan? left, bool runsOnRetry) =>
        new("claude-ai", "s1", "db_exec", "shop", "DELETE FROM t WHERE id = ?", "[1]", ClientOrigin.Remote, left is { } l ? Now + l : null, runsOnRetry);

    [Fact]
    public void A_retry_prompt_counts_down_to_its_deadline_and_says_the_next_identical_call_runs()
    {
        var time = new FakeTimeProvider(Now);
        using var prompt = new ApprovalPromptViewModel(Remote(TimeSpan.FromMinutes(10), runsOnRetry: true), Now, time);

        Assert.True(prompt.HasDeadline);
        Assert.Equal("Time left: 10:00", prompt.TimeLeft);
        Assert.True(prompt.RunsOnRetry);
        Assert.Contains("next identical call run", ApprovalPromptViewModel.RetryNote, StringComparison.Ordinal);
        Assert.Contains("does not run it at once", ApprovalPromptViewModel.RetryNote, StringComparison.Ordinal);
        Assert.Contains("before the time runs out", prompt.TimeoutNote, StringComparison.Ordinal);

        time.Advance(TimeSpan.FromSeconds(75));
        Assert.Equal("Time left: 8:45", prompt.TimeLeft);

        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal("Time left: 0:00", prompt.TimeLeft);
    }

    [Fact]
    public void A_short_window_prompt_shows_seconds_and_says_the_script_waits_only_that_long()
    {
        var time = new FakeTimeProvider(Now);
        using var prompt = new ApprovalPromptViewModel(Remote(TimeSpan.FromSeconds(20), runsOnRetry: false), Now, time);

        Assert.Equal("Time left: 0:20", prompt.TimeLeft);
        Assert.False(prompt.RunsOnRetry);
        Assert.Contains("script waits only this long", prompt.TimeoutNote, StringComparison.Ordinal);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("Time left: 0:19", prompt.TimeLeft);
    }

    [Fact]
    public void A_local_prompt_has_no_deadline_and_keeps_the_two_minute_note()
    {
        var time = new FakeTimeProvider(Now);
        using var prompt = new ApprovalPromptViewModel(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "[]"), Now, time);

        Assert.False(prompt.HasDeadline);
        Assert.Equal(string.Empty, prompt.TimeLeft);
        Assert.False(prompt.RunsOnRetry);
        Assert.Equal("If you do not answer, the request is denied after 2 minutes. Closing this window denies it.", prompt.TimeoutNote);
    }

    [Fact]
    public void Closing_the_prompt_stops_the_countdown()
    {
        var time = new FakeTimeProvider(Now);
        var prompt = new ApprovalPromptViewModel(Remote(TimeSpan.FromMinutes(1), runsOnRetry: true), Now, time);

        prompt.Allow();
        time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal("Time left: 1:00", prompt.TimeLeft);
    }

    [Fact]
    public void The_remote_texts_are_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var time = new FakeTimeProvider(Now);
        using var prompt = new ApprovalPromptViewModel(Remote(TimeSpan.FromMinutes(2), runsOnRetry: true), Now, time);

        Assert.Equal("Aikaa jäljellä: 2:00", prompt.TimeLeft);
        Assert.StartsWith("Agentille kerrotaan", ApprovalPromptViewModel.RetryNote, StringComparison.Ordinal);
        Assert.StartsWith("Jos et vastaa ennen kuin aika loppuu", prompt.TimeoutNote, StringComparison.Ordinal);
        Assert.Equal("Etäasiakas haluaa kirjoittaa", ApprovalPromptViewModel.NotificationTitle);
        Assert.Contains("”shop”", prompt.NotificationText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remote_prompt_shows_a_notification_whose_click_brings_the_prompt_forward()
    {
        var presenter = new ApprovalServiceTests.FakePresenter();
        var notifications = new RecordingNotifications();
        var service = new ApprovalService(presenter, new FakeTimeProvider(Now), notifications);

        var task = service.RequestAsync(Remote(TimeSpan.FromMinutes(10), runsOnRetry: true), Ct);
        var prompt = await presenter.NextShownAsync();

        var shown = Assert.Single(notifications.Shown);
        Assert.Equal("A remote client wants to write", shown.Title);
        Assert.Equal("claude-ai wants to change data in 'shop'. Open the approval prompt to allow or deny it.", shown.Text);
        Assert.Empty(presenter.Activated);

        shown.OnClick!();
        Assert.Same(prompt, Assert.Single(presenter.Activated));

        prompt.Allow();
        Assert.Equal(ApprovalDecision.Allow, await task);
    }

    [Fact]
    public async Task A_local_prompt_shows_no_notification()
    {
        var presenter = new ApprovalServiceTests.FakePresenter();
        var notifications = new RecordingNotifications();
        var service = new ApprovalService(presenter, new FakeTimeProvider(Now), notifications);

        var task = service.RequestAsync(new ApprovalRequest("code", "s1", "db_exec", "shop", "DELETE FROM t", "[]", ClientOrigin.Http), Ct);
        var prompt = await presenter.NextShownAsync();
        prompt.Deny();

        Assert.Equal(ApprovalDecision.Deny, await task);
        Assert.Empty(notifications.Shown);
    }

    private sealed class RecordingNotifications : ITrayNotifications
    {
        private readonly ConcurrentQueue<(string Title, string Text, Action? OnClick)> _shown = new();

        public IReadOnlyList<(string Title, string Text, Action? OnClick)> Shown => _shown.ToArray();

        public void Show(string title, string text, Action? onClick) => _shown.Enqueue((title, text, onClick));
    }
}
