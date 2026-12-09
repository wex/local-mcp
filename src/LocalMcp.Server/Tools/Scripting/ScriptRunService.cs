using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Scripting;

/// <summary>
/// Runs a <c>run_js</c> call: checks the arguments, applies <see cref="ScriptLimits"/> (a
/// call may only lower the timeout), and hands the script to <see cref="IScriptRunner"/> with a
/// <see cref="SessionScriptHost"/> bound to the calling session.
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

    /// <summary>The host a script run for <paramref name="session"/> uses.</summary>
    public IScriptHost CreateHost(ClientSession session) =>
        new SessionScriptHost(session, _queries, _gate, _activity, _pause, _time, _services, _hostLogger);

    public async Task<RunJsOutput> RunAsync(ClientSession session, string? script, IReadOnlyList<JsonElement>? args, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var source = ToolArguments.Required(script, nameof(script));
        var limits = _limits;
        if (ToolArguments.Limits(timeoutSeconds: timeoutSeconds)?.Timeout is { } timeout && timeout < limits.Timeout)
        {
            limits = limits with { Timeout = timeout };
        }

        var request = new ScriptRequest(source, ConvertArgs(args), limits);
        var result = await _runner.RunAsync(request, CreateHost(session), cancellationToken).ConfigureAwait(false);
        return new RunJsOutput(result.Output, result.Console ?? string.Empty, result.ConsoleTruncated, result.ElapsedMs);
    }

    private static List<JsonNode?> ConvertArgs(IReadOnlyList<JsonElement>? args) =>
        args is null ? [] : args.Select(a => a.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : JsonNode.Parse(a.GetRawText())).ToList();
}

/// <summary>What <c>run_js</c> returns. <c>output</c> is always present, null when the script never called <c>output(...)</c>.</summary>
internal sealed record RunJsOutput(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonNode? Output,
    string Console,
    bool ConsoleTruncated,
    long ElapsedMs);
