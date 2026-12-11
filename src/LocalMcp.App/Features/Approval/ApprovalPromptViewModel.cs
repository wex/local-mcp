using System.Globalization;
using System.Text.Encodings.Web;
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
/// Besides SQL statements, it asks about writes to API sources (PLAN 7g): an HTTP request
/// (method and full URL, the body as indented JSON) or a GraphQL mutation (the document and its
/// variables). A Python run (PLAN 7h) shows the whole source with line numbers, the packages,
/// the Python version and the arguments under a warning that the code runs without a sandbox;
/// when the server offers it (<see cref="ApprovalRequest.OffersSessionApproval"/>) the user can
/// also allow the same code for the rest of the MCP session.
/// </summary>
internal sealed partial class ApprovalPromptViewModel : ObservableObject, IDisposable
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // An API body is shown as text, never embedded in HTML: non-ASCII letters and quotes stay readable.
    private static readonly JsonSerializerOptions IndentedReadable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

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
        if (request.Kind == ApprovalKind.Python)
        {
            (Packages, PythonVersion, Parameters) = ReadPythonRun(request.ParametersJson);
            Source = request.Statement.ReplaceLineEndings();
            LineNumbers = string.Join(Environment.NewLine, Enumerable.Range(1, Source.Split(Environment.NewLine).Length).Select(i => i.ToString(CultureInfo.CurrentCulture)));
            HasHiddenCharacters = request.Statement.Any(IsHidden);
        }
        else
        {
            Packages = [];
            Parameters = FormatParameters(request.ParametersJson, request.Kind);
            Source = request.Statement;
            LineNumbers = string.Empty;
        }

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

    /// <summary>The profile, or for an API request the API source.</summary>
    public string Profile => Request.Profile;

    /// <summary>The SQL statement, the method and full URL of an HTTP request, or a GraphQL document.</summary>
    public string Statement => Request.Statement;

    /// <summary>The parameters, the request body or the GraphQL variables as indented JSON; empty when there are none.</summary>
    public string Parameters { get; }

    public bool HasParameters => Parameters.Length > 0;

    public ApprovalKind Kind => Request.Kind;

    /// <summary>A write to an API source (HTTP or GraphQL) rather than a SQL statement.</summary>
    public bool IsApi => Kind is ApprovalKind.Http or ApprovalKind.GraphQl;

    /// <summary>A Python run (PLAN 7h): no profile, the source with line numbers, packages and arguments.</summary>
    public bool IsPython => Kind == ApprovalKind.Python;

    /// <summary>A profile or API row in the details; a Python run has neither.</summary>
    public bool HasProfile => !IsPython;

    /// <summary>A heading above the statement: an API request's, or a Python run's source.</summary>
    public bool HasStatementLabel => IsApi || IsPython;

    /// <summary>"Profile", or "API" for a request to an API source.</summary>
    public string ProfileLabel => IsApi ? T.Get("Approval.Api") : T.Get("Approval.Profile");

    /// <summary>What the agent wants, in a sentence above the details.</summary>
    public string Intro => Kind switch
    {
        ApprovalKind.Http => T.Get("Approval.IntroHttp"),
        ApprovalKind.GraphQl => T.Get("Approval.IntroGraphQl"),
        ApprovalKind.Python => T.Get("Approval.IntroPython"),
        _ => T.Get("Approval.Intro"),
    };

    /// <summary>The heading above <see cref="Statement"/> for an API request or a Python run (empty for SQL, which has none).</summary>
    public string StatementLabel => Kind switch
    {
        ApprovalKind.Http => T.Get("Approval.Request"),
        ApprovalKind.GraphQl => T.Get("Approval.Mutation"),
        ApprovalKind.Python => T.Get("Approval.Source"),
        _ => string.Empty,
    };

    /// <summary>The heading above <see cref="Parameters"/>: parameters, body, variables or a Python run's arguments.</summary>
    public string ParametersLabel => Kind switch
    {
        ApprovalKind.Http => T.Get("Approval.Body"),
        ApprovalKind.GraphQl => T.Get("Approval.Variables"),
        ApprovalKind.Python => T.Get("Approval.Args"),
        _ => T.Get("Approval.Parameters"),
    };

    /// <summary>Shown instead of <see cref="Parameters"/> when there are none.</summary>
    public string NoParametersText => Kind switch
    {
        ApprovalKind.Http => T.Get("Approval.NoBody"),
        ApprovalKind.GraphQl => T.Get("Approval.NoVariables"),
        ApprovalKind.Python => T.Get("Approval.NoArgs"),
        _ => T.Get("Approval.NoParameters"),
    };

    /// <summary>A Python run's source as shown, line by line next to <see cref="LineNumbers"/>; otherwise the statement.</summary>
    public string Source { get; }

    /// <summary>"1", "2", ... one per line of <see cref="Source"/> (Python only).</summary>
    public string LineNumbers { get; }

    /// <summary>The packages a Python run declares (PEP 508 requirements), as the server parsed them.</summary>
    public IReadOnlyList<string> Packages { get; }

    /// <summary>"pyserial, requests>=2", or a sentence saying the script uses only the standard library.</summary>
    public string PackagesText => Packages.Count > 0 ? string.Join(", ", Packages) : T.Get("Approval.NoPackages");

    /// <summary>The Python version the run uses, or null when the request does not say.</summary>
    public string? PythonVersion { get; }

    public bool HasPythonVersion => PythonVersion is not null;

    /// <summary>
    /// The source holds characters that change how it looks without showing themselves: text
    /// direction controls (as in "Trojan Source") or zero-width characters. What the prompt shows
    /// may then not be what runs, so it says so.
    /// </summary>
    public bool HasHiddenCharacters { get; }

    /// <summary>The warning above a Python run: no sandbox, runs as the user.</summary>
    public static string PythonWarning => T.Get("Approval.PythonWarning");

    /// <summary>The server lets the user allow this request for the rest of the MCP session (PLAN 7h).</summary>
    public bool OffersSessionApproval => Request.OffersSessionApproval;

    /// <summary>"Allow", or "Allow once" next to "Allow for this session".</summary>
    public string AllowLabel => T.Get(OffersSessionApproval ? "Approval.AllowOnce" : "Approval.Allow");

    /// <summary>What "Allow for this session" covers.</summary>
    public string SessionApprovalNote => T.Get(IsPython ? "Approval.SessionNotePython" : "Approval.SessionNote");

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

    public string Title => (Kind, IsRemote) switch
    {
        (ApprovalKind.Python, _) => T.Get("Approval.TitlePython"),
        (ApprovalKind.Http, false) => T.Format("Approval.TitleHttp", Profile),
        (ApprovalKind.Http, true) => T.Format("Approval.TitleHttpRemote", Profile),
        (ApprovalKind.GraphQl, false) => T.Format("Approval.TitleGraphQl", Profile),
        (ApprovalKind.GraphQl, true) => T.Format("Approval.TitleGraphQlRemote", Profile),
        (_, false) => T.Format("Approval.Title", Profile),
        (_, true) => T.Format("Approval.TitleRemote", Profile),
    };

    public string WindowTitle => T.Get(IsPython ? "Approval.WindowTitlePython" : IsRemote ? "Approval.WindowTitleRemote" : "Approval.WindowTitle");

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

    /// <summary>What allowing this retry-style prompt does: <see cref="RetryNote"/>, or its API request form.</summary>
    public string RetryText => IsApi ? T.Get("Approval.RunsOnRetryNoteApi") : RetryNote;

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
    public string NotificationText => Kind switch
    {
        ApprovalKind.Http or ApprovalKind.GraphQl => T.Format("Approval.NotifyTextApi", Client, Profile),
        ApprovalKind.Python => T.Format("Approval.NotifyTextPython", Client),
        _ => T.Format("Approval.NotifyText", Client, Profile),
    };

    /// <summary>Completes with the user's answer. Never faults.</summary>
    public Task<ApprovalDecision> Decision => _decision.Task;

    /// <summary>True once answered or expired; the buttons are disabled then.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AllowCommand), nameof(DenyCommand), nameof(AllowForSessionCommand))]
    public partial bool IsClosed { get; private set; }

    /// <summary>Allow, once ("Allow once" when the session is also offered).</summary>
    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Allow() => Answer(ApprovalDecision.Allow);

    /// <summary>Allow, and the same request again without asking until the MCP session ends. Only when offered.</summary>
    [RelayCommand(CanExecute = nameof(CanAllowForSession))]
    public void AllowForSession()
    {
        if (OffersSessionApproval)
        {
            Answer(ApprovalDecision.AllowForSession);
        }
    }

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

    private bool CanAllowForSession() => !IsClosed && OffersSessionApproval;

    private void Answer(ApprovalDecision decision)
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _decision.TrySetResult(decision);
    }

    /// <summary>
    /// A Python run's <c>{"packages": [...], "python": "3.14", "args": [...]}</c>: the packages,
    /// the version and the arguments as indented JSON (empty without any). Missing or malformed
    /// parts are left out; text that is not JSON at all is shown as the arguments.
    /// </summary>
    private static (IReadOnlyList<string> Packages, string? Python, string Args) ReadPythonRun(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ([], null, string.Empty);
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject run)
            {
                return ([], null, json);
            }

            var packages = run["packages"] is JsonArray list
                ? list.Select(p => p is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : p?.ToJsonString() ?? "null").ToList()
                : [];
            var python = run["python"] is JsonValue version
                ? (version.GetValueKind() == JsonValueKind.String ? version.GetValue<string>() : version.ToJsonString())
                : null;
            var args = run["args"] switch
            {
                null => string.Empty,
                JsonArray { Count: 0 } => string.Empty,
                var node => node.ToJsonString(IndentedReadable),
            };
            return (packages, python, args);
        }
        catch (JsonException)
        {
            return ([], null, json);
        }
    }

    /// <summary>Bidirectional controls and zero-width characters (Python only).</summary>
    private static bool IsHidden(char c) => c is
        '\u061C' or '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF'
        or (>= '\u202A' and <= '\u202E')
        or (>= '\u2066' and <= '\u2069');

    // SQL: the parameters array. HTTP: the body (JSON null: no body). GraphQL: the variables
    // (JSON null or an empty object: none).
    private static string FormatParameters(string json, ApprovalKind kind)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (kind == ApprovalKind.Sql)
            {
                return node is JsonArray { Count: 0 } ? string.Empty : node?.ToJsonString(Indented) ?? json;
            }

            return node is null || (kind == ApprovalKind.GraphQl && node is JsonObject { Count: 0 })
                ? string.Empty
                : node.ToJsonString(IndentedReadable);
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
