using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Library;
using LocalMcp.Server.Tools.Scripting;

namespace LocalMcp.Server.Tools.Python;

/// <summary>
/// Runs a <c>run_python</c> call, or a saved Python script for <c>run_saved_script</c> (PLAN 7h):
/// checks that Python may run for the session (<see cref="PythonAvailability"/>), reads the PEP
/// 723 block and the allow-list (<see cref="IPythonRuntime.Inspect"/>), gets the user's approval,
/// and hands the script to <see cref="IPythonRuntime.RunAsync"/> with a
/// <see cref="SessionScriptHost"/> of the session, so every host call keeps the guardrails of
/// <c>run_js</c>.
/// </summary>
/// <remarks>
/// <para><b>Approval.</b> Agent-written code always asks (<see cref="ApprovalKind.Python"/>, the
/// whole source, its packages, the Python version and the arguments, with "Allow for this
/// session" offered), waiting at most <see cref="WriteGate.ApprovalTimeout"/>; the wait does not
/// count towards the script's time limit. "Allow for this session" records the run's key in
/// <see cref="SessionApprovals"/>, after which the same source, packages and Python version run
/// without asking until the MCP session ends. A saved Python script the user marked "run without
/// asking" does not ask at all. Writes through <c>localmcp</c> follow write modes and their own
/// approval either way.</para>
/// <para><b>Activity.</b> The call's entry records the source (statement), the arguments
/// (parameters) and in its arguments the packages, the Python version, the exit code and how the
/// run was approved (<c>once</c>, <c>session</c>, <c>saved</c>); host calls get their own
/// entries, <c>run_python/query</c> and so on.</para>
/// </remarks>
internal sealed class PythonRunService
{
    public const string ApprovedOnce = "once";
    public const string ApprovedForSession = "session";
    public const string ApprovedSaved = "saved";

    /// <summary>What the user and the activity log read: package specifiers such as <c>pyserial&gt;=3.5</c> as written.</summary>
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly PythonAvailability _python;
    private readonly ScriptRunService _scripts;
    private readonly IApprovalService _approvals;
    private readonly SessionApprovals _sessionApprovals;
    private readonly TimeProvider _time;

    public PythonRunService(PythonAvailability python, ScriptRunService scripts, IApprovalService approvals, SessionApprovals sessionApprovals, TimeProvider time)
    {
        _python = python;
        _scripts = scripts;
        _approvals = approvals;
        _sessionApprovals = sessionApprovals;
        _time = time;
    }

    /// <summary>
    /// Runs <paramref name="source"/> for <paramref name="call"/>'s session and fills the call's
    /// activity arguments as it learns them.
    /// </summary>
    /// <param name="call">The tool call; its <see cref="ToolCall.ArgumentsJson"/> is replaced.</param>
    /// <param name="source">The script, with its optional PEP 723 block.</param>
    /// <param name="args">The call's <c>args</c>.</param>
    /// <param name="timeoutSeconds">The call's <c>timeout_seconds</c>; can only lower the settings' time limit.</param>
    /// <param name="saved">The saved script being run, or null for <c>run_python</c>.</param>
    /// <param name="logged">The call's own arguments for the activity entry (name, timeout_seconds).</param>
    /// <param name="cancellationToken">The call's token.</param>
    public async Task<RunPythonOutput> RunAsync(
        ToolCall call,
        string? source,
        IReadOnlyList<JsonElement>? args,
        int? timeoutSeconds,
        SavedScript? saved,
        IReadOnlyList<(string Name, object? Value)> logged,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(logged);
        var session = call.Session;

        // Checked at every call: the tool list was built when the session started.
        if (_python.Refusal(session.Origin) is { } refusal)
        {
            throw refusal;
        }

        var runtime = _python.Runtime!;
        var settings = _python.Settings!.Current;
        var script = ToolArguments.Required(source, "source");
        var timeout = settings.Timeout;
        if (ToolArguments.Limits(timeoutSeconds: timeoutSeconds)?.Timeout is { } lower && lower < timeout)
        {
            timeout = lower;
        }

        var info = runtime.Inspect(script);
        var python = runtime.Status.PythonVersion;
        var activity = new PythonActivity(logged, info.Packages, python);
        call.ArgumentsJson = activity.Json();

        var nodes = ConvertArgs(args);
        activity.Approval = await ApproveAsync(session, script, info, python, nodes, saved, cancellationToken).ConfigureAwait(false);
        call.ArgumentsJson = activity.Json();

        var host = _scripts.CreatePythonHost(session, saved is null ? RunPythonTool.Name : RunSavedScriptTool.Name, saved);
        PythonRunResult result;
        try
        {
            result = await runtime.RunAsync(new PythonRunRequest(script, nodes, timeout), host, cancellationToken).ConfigureAwait(false);
        }
        catch (LocalMcpException ex)
        {
            if (ex.Details?["exit_code"] is JsonValue code && code.TryGetValue<int>(out var exitCode))
            {
                activity.ExitCode = exitCode;
                call.ArgumentsJson = activity.Json();
            }

            throw;
        }

        activity.ExitCode = result.ExitCode;
        activity.Python = result.PythonVersion;
        call.ArgumentsJson = activity.Json();
        return new RunPythonOutput(
            result.Output,
            result.Console ?? string.Empty,
            result.ConsoleTruncated,
            result.ElapsedMs,
            result.PackagesInstalled,
            result.PythonVersion,
            Warning(ScriptRunService.TruncationWarning(host.TruncatedResults), ScriptRunService.ResponseWarning(host.TruncatedResponses)));
    }

    /// <summary>How the run was approved, or the refusal: asks unless a saved script's mark or a session approval covers it.</summary>
    private async Task<string> ApproveAsync(
        ClientSession session,
        string source,
        PythonScriptInfo info,
        string python,
        IReadOnlyList<JsonNode?> args,
        SavedScript? saved,
        CancellationToken cancellationToken)
    {
        if (saved is { Language: ScriptLanguage.Python, RunWithoutAsking: true, NeedsReview: false })
        {
            return ApprovedSaved;
        }

        var key = SessionApprovals.PythonKey(Pep723.NormalizeSource(source), info.Packages, python);
        if (_sessionApprovals.Covers(session.SessionId, key))
        {
            return ApprovedForSession;
        }

        var parameters = new JsonObject
        {
            ["packages"] = new JsonArray([.. info.Packages.Select(p => (JsonNode?)JsonValue.Create(p))]),
            ["python"] = python,
            ["args"] = new JsonArray([.. args.Select(a => a?.DeepClone())]),
        };
        var request = new ApprovalRequest(
            session.DisplayName,
            session.SessionId,
            saved is null ? RunPythonTool.Name : $"{RunSavedScriptTool.Name}: {saved.Name}",
            string.Empty,
            source,
            parameters.ToJsonString(Readable),
            session.Origin,
            Kind: ApprovalKind.Python,
            OffersSessionApproval: true);

        using var timeout = new CancellationTokenSource(WriteGate.ApprovalTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        ApprovalDecision decision;
        try
        {
            decision = await _approvals.RequestAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.ApprovalTimeout, ApprovalTexts.LocalTimeout(ApprovalKind.Python, WriteGate.ApprovalTimeout));
        }

        switch (decision)
        {
            case ApprovalDecision.AllowForSession:
                _sessionApprovals.Allow(session.SessionId, key);
                return ApprovedForSession;
            case ApprovalDecision.Allow:
                return ApprovedOnce;
            default:
                throw new LocalMcpException(ErrorCode.ApprovalDenied, ApprovalTexts.Denied(ApprovalKind.Python));
        }
    }

    private static string? Warning(string? first, string? second) =>
        first is null ? second : second is null ? first : first + " " + second;

    private static List<JsonNode?> ConvertArgs(IReadOnlyList<JsonElement>? args) =>
        args is null ? [] : args.Select(a => a.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : JsonNode.Parse(a.GetRawText())).ToList();

    /// <summary>What the call's activity entry holds in its arguments, filled in as the run goes.</summary>
    private sealed class PythonActivity(IReadOnlyList<(string Name, object? Value)> logged, IReadOnlyList<string> packages, string python)
    {
        public string Python { get; set; } = python;

        public string? Approval { get; set; }

        public int? ExitCode { get; set; }

        public string Json()
        {
            var json = ToolArguments.ArgumentsJson([.. logged]) is { } own ? JsonNode.Parse(own)!.AsObject() : [];
            json["packages"] = new JsonArray([.. packages.Select(p => (JsonNode?)JsonValue.Create(Shorten(p)))]);
            json["python"] = Python;
            if (ExitCode is { } code)
            {
                json["exit_code"] = code;
            }

            if (Approval is { } approval)
            {
                json["approval"] = approval;
            }

            return json.ToJsonString(Readable);
        }

        private static string Shorten(string value) =>
            value.Length <= ToolArguments.MaxLoggedArgumentChars ? value : string.Concat(value.AsSpan(0, ToolArguments.MaxLoggedArgumentChars), "...");
    }
}

/// <summary>
/// What <c>run_python</c> (and <c>run_saved_script</c> for a Python script) returns. <c>output</c>
/// is always present, null when the script never called <c>localmcp.output</c>.
/// </summary>
internal sealed record RunPythonOutput(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonNode? Output,
    string Console,
    bool ConsoleTruncated,
    long ElapsedMs,
    bool PackagesInstalled,
    string Python,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Warning = null);
