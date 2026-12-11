using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Scripting;

/// <summary>
/// Runs a <c>run_js</c> or <c>run_saved_script</c> call: checks the arguments, applies
/// <see cref="ScriptLimits"/> (a call may only lower the timeout), and hands the script to
/// <see cref="IScriptRunner"/> with a <see cref="SessionScriptHost"/> bound to the calling session.
/// Python runs (PLAN 7h) get their host here too (<see cref="CreatePythonHost"/>).
/// </summary>
internal sealed class ScriptRunService
{
    private readonly IScriptRunner _runner;
    private readonly IQueryRunner _queries;
    private readonly WriteGate _gate;
    private readonly IActivityLog _activity;
    private readonly IPauseState _pause;
    private readonly TimeProvider _time;
    private readonly IServiceProvider _services;
    private readonly ScriptLimits _limits;
    private readonly ClientPolicies _policies;
    private readonly ILogger<SessionScriptHost> _hostLogger;

    public ScriptRunService(
        IScriptRunner runner,
        IQueryRunner queries,
        WriteGate gate,
        IActivityLog activity,
        IPauseState pause,
        TimeProvider time,
        IServiceProvider services,
        ScriptLimits limits,
        ClientPolicies policies,
        ILogger<SessionScriptHost> hostLogger)
    {
        _runner = runner;
        _queries = queries;
        _gate = gate;
        _activity = activity;
        _pause = pause;
        _time = time;
        _services = services;
        _limits = limits;
        _policies = policies;
        _hostLogger = hostLogger;
    }

    /// <summary>The host a <c>run_js</c> run for <paramref name="session"/> uses. It never carries a write pre-approval.</summary>
    public IScriptHost CreateHost(ClientSession session) => CreateHost(session, RunJsTool.Name, scriptName: null, preApproval: null);

    /// <summary>Runs a <c>run_js</c> script. Its writes always follow the profile's write mode, prompt included.</summary>
    public Task<RunJsOutput> RunAsync(ClientSession session, string? script, IReadOnlyList<JsonElement>? args, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var source = ToolArguments.Required(script, nameof(script));
        return RunCoreAsync(session, source, args, timeoutSeconds, CreateHost(session), cancellationToken);
    }

    /// <summary>
    /// Runs a saved script exactly like <c>run_js</c> (same runner, limits and host API), with
    /// host calls recorded as <c>run_saved_script/...</c>. When the user marked the script
    /// "allow writes without asking", its host carries the script's
    /// <see cref="WritePreApproval"/> (SPEC 9.5); this is the only place a host gets one.
    /// </summary>
    /// <param name="session">The calling session.</param>
    /// <param name="script">The script as the library returned it; never built from agent input.</param>
    /// <param name="args">The call's <c>args</c>.</param>
    /// <param name="timeoutSeconds">The call's <c>timeout_seconds</c>; can only lower the default.</param>
    /// <param name="cancellationToken">The call's token.</param>
    public Task<RunJsOutput> RunSavedAsync(ClientSession session, SavedScript script, IReadOnlyList<JsonElement>? args, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(script);
        // A remote session never gets a pre-approval (decision 0001, 4.6); the write gate
        // ignores one for remote requests too.
        var preApproval = session.Origin == ClientOrigin.Remote ? null : WritePreApproval.For(script);
        var host = CreateHost(session, Library.RunSavedScriptTool.Name, script.Name, preApproval);
        return RunCoreAsync(session, script.Source, args, timeoutSeconds, host, cancellationToken);
    }

    /// <summary>
    /// The host of a Python run (PLAN 7h): host calls recorded as <c>run_python/...</c>, or for a
    /// saved Python script as <c>run_saved_script/...</c> with the script's write pre-approval
    /// when the user marked it "allow writes without asking", exactly as for a saved JavaScript
    /// script. Python never runs for a remote session, which would get no pre-approval anyway.
    /// </summary>
    /// <param name="session">The calling session.</param>
    /// <param name="tool">The tool the host calls are recorded under.</param>
    /// <param name="script">The saved script as the library returned it, or null for agent code.</param>
    public SessionScriptHost CreatePythonHost(ClientSession session, string tool, SavedScript? script)
    {
        ArgumentNullException.ThrowIfNull(session);
        var preApproval = script is null || session.Origin == ClientOrigin.Remote ? null : WritePreApproval.For(script);
        return CreateHost(session, tool, script?.Name, preApproval);
    }

    /// <summary>
    /// A host for <paramref name="session"/>. For a remote session its database calls go through
    /// the policy's view of the query runner (profiles, caps, writes).
    /// </summary>
    private SessionScriptHost CreateHost(ClientSession session, string tool, string? scriptName, WritePreApproval? preApproval) =>
        new(session, tool, scriptName, preApproval, _policies.Queries(session, _queries), _gate, _activity, _pause, _time, _services, _policies, _hostLogger);

    private async Task<RunJsOutput> RunCoreAsync(ClientSession session, string source, IReadOnlyList<JsonElement>? args, int? timeoutSeconds, IScriptHost host, CancellationToken cancellationToken)
    {
        // A remote client's caps lower the timeout and the output size; the call may lower the timeout further.
        var limits = _policies.For(session).Cap(_limits);
        if (ToolArguments.Limits(timeoutSeconds: timeoutSeconds)?.Timeout is { } timeout && timeout < limits.Timeout)
        {
            limits = limits with { Timeout = timeout };
        }

        // A remote client's write waits for the user only while the run may still go on.
        if (host is SessionScriptHost sessionHost && session.Origin == ClientOrigin.Remote)
        {
            sessionHost.RunEndsAt = RemoteWriteWait.EndOf(_time.GetUtcNow(), limits.Timeout);
        }

        var request = new ScriptRequest(source, ConvertArgs(args), limits);
        var result = await _runner.RunAsync(request, host, cancellationToken).ConfigureAwait(false);
        var truncated = (host as SessionScriptHost)?.TruncatedResults ?? 0;
        var truncatedResponses = (host as SessionScriptHost)?.TruncatedResponses ?? 0;
        return new RunJsOutput(result.Output, result.Console ?? string.Empty, result.ConsoleTruncated, result.ElapsedMs, Warning(TruncationWarning(truncated), ResponseWarning(truncatedResponses)));
    }

    /// <summary>
    /// Said in the result, not only in the rows' <c>truncated</c> property, so a script that did
    /// not check it cannot quietly report a partial result as complete.
    /// </summary>
    internal static string? TruncationWarning(int truncated) => truncated switch
    {
        0 => null,
        1 => "1 query result in this script was cut at its row or size limit (its truncated property was true), so the output may be based on partial data. Aggregate in SQL, or load the data with workspace_load and use workspace.query.",
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{truncated} query results in this script were cut at their row or size limits (their truncated property was true), so the output may be based on partial data. Aggregate in SQL, or load the data with workspace_load and use workspace.query."),
    };

    /// <summary>The same for API responses (PLAN 7g): one cut at its byte limit has no json, only the start of its body as text.</summary>
    internal static string? ResponseWarning(int truncated) => truncated switch
    {
        0 => null,
        1 => "1 API response in this script was larger than its byte limit (its truncated property was true): it has no json, only the start of the body as text, so the output may be based on partial data. Ask the API for less, or load the records with workspace_load and use workspace.query.",
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{truncated} API responses in this script were larger than their byte limits (their truncated property was true): they have no json, only the start of the body as text, so the output may be based on partial data. Ask the API for less, or load the records with workspace_load and use workspace.query."),
    };

    private static string? Warning(string? first, string? second) =>
        first is null ? second : second is null ? first : first + " " + second;

    private static List<JsonNode?> ConvertArgs(IReadOnlyList<JsonElement>? args) =>
        args is null ? [] : args.Select(a => a.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : JsonNode.Parse(a.GetRawText())).ToList();
}

/// <summary>What <c>run_js</c> returns. <c>output</c> is always present, null when the script never called <c>output(...)</c>.</summary>
internal sealed record RunJsOutput(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonNode? Output,
    string Console,
    bool ConsoleTruncated,
    long ElapsedMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Warning = null);
