using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Scripting;

/// <summary>
/// Runs a <c>run_js</c> or <c>run_saved_script</c> call: checks the arguments, applies
/// <see cref="ScriptLimits"/> (a call may only lower the timeout), and hands the script to
/// <see cref="IScriptRunner"/> with a <see cref="SessionScriptHost"/> bound to the calling session.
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
        _hostLogger = hostLogger;
    }

    /// <summary>The host a <c>run_js</c> run for <paramref name="session"/> uses. It never carries a write pre-approval.</summary>
    public IScriptHost CreateHost(ClientSession session) => CreateHost(session, RunJsTool.Name, scriptName: null, preApproval: null);

    /// <summary>Runs a <c>run_js</c> script. Its writes always follow the profile's write mode, prompt included.</summary>
    public Task<RunJsOutput> RunAsync(ClientSession session, string? script, IReadOnlyList<JsonElement>? args, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var source = ToolArguments.Required(script, nameof(script));
        return RunCoreAsync(source, args, timeoutSeconds, CreateHost(session), cancellationToken);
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
        var host = CreateHost(session, Library.RunSavedScriptTool.Name, script.Name, WritePreApproval.For(script));
        return RunCoreAsync(script.Source, args, timeoutSeconds, host, cancellationToken);
    }

    private SessionScriptHost CreateHost(ClientSession session, string tool, string? scriptName, WritePreApproval? preApproval) =>
        new(session, tool, scriptName, preApproval, _queries, _gate, _activity, _pause, _time, _services, _hostLogger);

    private async Task<RunJsOutput> RunCoreAsync(string source, IReadOnlyList<JsonElement>? args, int? timeoutSeconds, IScriptHost host, CancellationToken cancellationToken)
    {
        var limits = _limits;
        if (ToolArguments.Limits(timeoutSeconds: timeoutSeconds)?.Timeout is { } timeout && timeout < limits.Timeout)
        {
            limits = limits with { Timeout = timeout };
        }

        var request = new ScriptRequest(source, ConvertArgs(args), limits);
        var result = await _runner.RunAsync(request, host, cancellationToken).ConfigureAwait(false);
        var truncated = (host as SessionScriptHost)?.TruncatedResults ?? 0;
        return new RunJsOutput(result.Output, result.Console ?? string.Empty, result.ConsoleTruncated, result.ElapsedMs, TruncationWarning(truncated));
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
