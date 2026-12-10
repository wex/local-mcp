using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Approval;

/// <summary>
/// One pending approval (SPEC 7.2). The window binds to it; <see cref="Decision"/> completes
/// when the user answers. Closing the window without answering counts as Deny.
/// A remote client's prompt (PLAN 7e) has a <see cref="ApprovalRequest.Deadline"/>: the prompt
/// shows the time left, refreshed every second, and for a retry-style prompt
/// (<see cref="ApprovalRequest.RunsOnRetry"/>) that allowing lets the agent's next identical call run.
/// </summary>
internal sealed partial class ApprovalPromptViewModel : ObservableObject, IDisposable
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly TaskCompletionSource<ApprovalDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _time;
    private readonly Lock _timerGate = new();
    private ITimer? _timer;

    /// <param name="request">What the user is asked.</param>
    /// <param name="requestedAt">When the server asked.</param>
    /// <param name="time">The clock of the time left; the system clock when not given.</param>
    public ApprovalPromptViewModel(ApprovalRequest request, DateTimeOffset requestedAt, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        Request = request;
        _time = time ?? TimeProvider.System;
        RequestedAt = requestedAt.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
        Parameters = FormatParameters(request.ParametersJson);
        TimeLeft = FormatTimeLeft();
        if (HasDeadline)
        {
            _timer = _time.CreateTimer(_ => TimeLeft = FormatTimeLeft(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    public ApprovalRequest Request { get; }

    public string Client => Request.Client;

    public string SessionId => Request.SessionId;

    public string Tool => Request.Tool;

    public string Profile => Request.Profile;

    public string Statement => Request.Statement;

    public string Parameters { get; }

    public bool HasParameters => Parameters.Length > 0;

    public string RequestedAt { get; }

    /// <summary>The request comes from a cloud client through the tunnel (decision 0001, 4.6).</summary>
    public bool IsRemote => Request.Origin == ClientOrigin.Remote;

    /// <summary>How the client reached the app, for the details.</summary>
    public string OriginText => Request.Origin switch
    {
        ClientOrigin.Remote => T.Get("Approval.OriginRemote"),
        ClientOrigin.Http => T.Get("Approval.OriginHttp"),
        _ => T.Get("Approval.OriginBridge"),
    };

    public string Title => T.Format(IsRemote ? "Approval.TitleRemote" : "Approval.Title", Profile);

    public string WindowTitle => T.Get(IsRemote ? "Approval.WindowTitleRemote" : "Approval.WindowTitle");

    /// <summary>The warning shown above a remote client's request.</summary>
    public static string RemoteNotice => T.Get("Approval.RemoteNotice");

    /// <summary>Whether the prompt closes at a set time (remote clients), shown as <see cref="TimeLeft"/>.</summary>
    public bool HasDeadline => Request.Deadline is not null;

    /// <summary>"Time left: m:ss" until <see cref="ApprovalRequest.Deadline"/>; empty without one.</summary>
    [ObservableProperty]
    public partial string TimeLeft { get; private set; }

    /// <summary>The agent has been (or will be) told to repeat the call; allowing lets that identical call run.</summary>
    public bool RunsOnRetry => Request.RunsOnRetry;

    /// <summary>What allowing a retry-style prompt does.</summary>
    public static string RetryNote => T.Get("Approval.RunsOnRetryNote");

    /// <summary>What happens when the user does not answer.</summary>
    public string TimeoutNote => T.Get(Request switch
    {
        { Deadline: null } => "Approval.TimeoutNote",
        { RunsOnRetry: true } => "Approval.TimeoutNoteRetry",
        _ => "Approval.TimeoutNoteShort",
    });

    /// <summary>The Windows notification's title for a remote prompt.</summary>
    public static string NotificationTitle => T.Get("Approval.NotifyTitle");

    /// <summary>The Windows notification's text for a remote prompt.</summary>
    public string NotificationText => T.Format("Approval.NotifyText", Client, Profile);

    /// <summary>Completes with the user's answer. Never faults.</summary>
    public Task<ApprovalDecision> Decision => _decision.Task;

    /// <summary>True once answered or expired; the buttons are disabled then.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AllowCommand), nameof(DenyCommand))]
    public partial bool IsClosed { get; private set; }

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Allow() => Answer(ApprovalDecision.Allow);

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Deny() => Answer(ApprovalDecision.Deny);

    /// <summary>The server gave up waiting (timeout or cancellation). The decision task stays incomplete.</summary>
    public void Expire() => IsClosed = true;

    /// <summary>Recomputes <see cref="TimeLeft"/> now (the timer does it every second).</summary>
    public void RefreshTimeLeft() => TimeLeft = FormatTimeLeft();

    /// <summary>Stops the time-left timer. Closing the prompt does it too.</summary>
    public void Dispose()
    {
        ITimer? timer;
        lock (_timerGate)
        {
            (timer, _timer) = (_timer, null);
        }

        timer?.Dispose();
    }

    partial void OnIsClosedChanged(bool value)
    {
        if (value)
        {
            Dispose();
        }
    }

    private string FormatTimeLeft()
    {
        if (Request.Deadline is not { } deadline)
        {
            return string.Empty;
        }

        var left = deadline - _time.GetUtcNow();
        var seconds = left > TimeSpan.Zero ? (long)Math.Ceiling(left.TotalSeconds) : 0;
        return T.Format("Approval.TimeLeft", string.Create(CultureInfo.CurrentCulture, $"{seconds / 60}:{seconds % 60:00}"));
    }

    private bool CanAnswer() => !IsClosed;

    private void Answer(ApprovalDecision decision)
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _decision.TrySetResult(decision);
    }

    private static string FormatParameters(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            var node = JsonNode.Parse(json);
            return node is JsonArray { Count: 0 } ? string.Empty : node?.ToJsonString(Indented) ?? json;
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
