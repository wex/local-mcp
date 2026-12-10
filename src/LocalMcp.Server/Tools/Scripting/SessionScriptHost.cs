using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Scripting;

/// <summary>
/// The app side of a script's host API (SPEC 9.1) for one <c>run_js</c> call, bound to the
/// calling session. Every call gets the same guardrails as the matching tool: queries and
/// introspection through <see cref="IQueryRunner"/> with the profile's limits, writes through
/// the <see cref="WriteGate"/> (the approval prompt names <c>run_js</c> and shows the
/// statement) and then <see cref="IQueryRunner.ExecAsync"/>, workspace queries in the session's
/// own workspace. Each call is also an activity entry (<c>run_js/query</c>, ...), so the user
/// sees every statement a script ran.
/// </summary>
internal sealed partial class SessionScriptHost : IScriptHost
{
    public const string QueryTool = RunJsTool.Name + "/query";
    public const string ExecTool = RunJsTool.Name + "/exec";
    public const string TablesTool = RunJsTool.Name + "/tables";
    public const string DescribeTool = RunJsTool.Name + "/describe";
    public const string WorkspaceQueryTool = RunJsTool.Name + "/workspace_query";

    private static readonly JsonSerializerOptions ParameterJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly ClientSession _session;
    private readonly IQueryRunner _queries;
    private readonly WriteGate _gate;
    private readonly IActivityLog _activity;
    private readonly IPauseState _pause;
    private readonly TimeProvider _time;
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;

    public SessionScriptHost(
        ClientSession session,
        IQueryRunner queries,
        WriteGate gate,
        IActivityLog activity,
        IPauseState pause,
        TimeProvider time,
        IServiceProvider services,
        ILogger logger)
    {
        _session = session;
        _queries = queries;
        _gate = gate;
        _activity = activity;
        _pause = pause;
        _time = time;
        _services = services;
        _logger = logger;
    }

    public async Task<string> OpenAsync(string profile, CancellationToken cancellationToken)
    {
        var found = string.IsNullOrWhiteSpace(profile)
            ? null
            : await _services.GetRequiredService<IProfileStore>().FindAsync(profile, cancellationToken).ConfigureAwait(false);
        return found is { EnabledForAgents: true } ? found.Name : throw WriteGate.UnknownProfile(profile);
    }

    public Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        RecordAsync(
            QueryTool,
            profile,
            sql,
            parameters,
            ct => _queries.QueryAsync(new StatementRequest(Required(profile, "profile"), Required(sql, "sql"), parameters ?? []), ct),
            r => r.RowCount,
            cancellationToken);

    public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        RecordAsync(
            ExecTool,
            profile,
            sql,
            parameters,
            async ct =>
            {
                var request = new StatementRequest(Required(profile, "profile"), Required(sql, "sql"), parameters ?? []);
                await _gate.AuthorizeAsync(
                    new ApprovalRequest(_session.DisplayName, _session.SessionId, RunJsTool.Name, request.Profile, request.Sql, ParametersJson(parameters) ?? "[]"),
                    ct).ConfigureAwait(false);
                return await _queries.ExecAsync(request, ct).ConfigureAwait(false);
            },
            r => r.RowsAffected,
            cancellationToken);

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken) =>
        RecordAsync(
            TablesTool,
            profile,
            schema,
            null,
            ct => _queries.ListTablesAsync(Required(profile, "profile"), string.IsNullOrWhiteSpace(schema) ? null : schema, ct),
            r => r.Count,
            cancellationToken);

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) =>
        RecordAsync(
            DescribeTool,
            profile,
            table,
            null,
            ct => _queries.DescribeAsync(Required(profile, "profile"), Required(table, "table"), ct),
            _ => null,
            cancellationToken);

    public Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        RecordAsync(
            WorkspaceQueryTool,
            null,
            sql,
            parameters,
            async ct =>
            {
                Required(sql, "sql");

                // Resolved per call: the workspace is a Wave 2 service the app may not have yet.
                var manager = _services.GetService<IWorkspaceManager>()
                    ?? throw new LocalMcpException(ErrorCode.Internal, "The workspace is not available in this version of local-mcp.");
                var workspace = await manager.GetAsync(_session.SessionId, ct).ConfigureAwait(false);
                return await workspace.QueryAsync(sql, parameters ?? [], limits: null, ct).ConfigureAwait(false);
            },
            r => r.RowCount,
            cancellationToken);

    /// <summary>Runs one host call with the pause rule and records it in the activity log, whatever the outcome.</summary>
    private async Task<T> RecordAsync<T>(
        string tool,
        string? profile,
        string? statement,
        IReadOnlyList<object?>? parameters,
        Func<CancellationToken, Task<T>> body,
        Func<T, long?> rowCount,
        CancellationToken cancellationToken)
    {
        var startedAt = _time.GetUtcNow();
        var started = _time.GetTimestamp();
        ErrorCode? error = null;
        string? message = null;
        long? rows = null;
        try
        {
            if (_pause.IsPaused)
            {
                throw new LocalMcpException(ErrorCode.Paused, ToolExecutor.PausedMessage);
            }

            var result = await body(cancellationToken).ConfigureAwait(false);
            rows = rowCount(result);
            return result;
        }
        catch (LocalMcpException ex)
        {
            (error, message) = (ex.Code, ex.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            (error, message) = _pause.IsPaused
                ? (ErrorCode.Paused, ToolExecutor.PausedMessage)
                : (ErrorCode.Cancelled, "The script was stopped while this call ran.");
            throw;
        }
        catch (Exception ex)
        {
            LogHostCallFailed(_logger, ex, tool, _session.SessionId);
            (error, message) = (ErrorCode.Internal, ToolExecutor.InternalMessage);
            throw new LocalMcpException(ErrorCode.Internal, ToolExecutor.InternalMessage, ex);
        }
        finally
        {
            await AppendAsync(tool, profile, statement, parameters, rows, startedAt, _time.GetElapsedTime(started), error, message).ConfigureAwait(false);
        }
    }

    private async Task AppendAsync(
        string tool,
        string? profile,
        string? statement,
        IReadOnlyList<object?>? parameters,
        long? rows,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        ErrorCode? error,
        string? message)
    {
        var entry = new ActivityEntry
        {
            Timestamp = startedAt,
            Client = _session.DisplayName,
            SessionId = _session.SessionId,
            Tool = tool,
            Profile = profile,
            Statement = statement,
            ParametersJson = ParametersJson(parameters),
            RowCount = error is null ? rows : null,
            ElapsedMs = (long)elapsed.TotalMilliseconds,
            Error = error,
            Message = message,
        };

        try
        {
            await _activity.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The activity log must never turn a host call into a failure.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogActivityFailed(_logger, ex, tool, _session.SessionId);
        }
    }

    /// <summary>The parameters as a compact JSON array; null when there are none.</summary>
    private static string? ParametersJson(IReadOnlyList<object?>? parameters) =>
        parameters is null || parameters.Count == 0 ? null : JsonSerializer.Serialize(parameters, ParameterJson);

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new LocalMcpException(ErrorCode.Usage, $"The {name} is required.") : value;

    [LoggerMessage(Level = LogLevel.Error, Message = "Script host call {Tool} failed with an unexpected exception (session {SessionId}).")]
    private static partial void LogHostCallFailed(ILogger logger, Exception exception, string tool, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not append the activity entry for {Tool} (session {SessionId}).")]
    private static partial void LogActivityFailed(ILogger logger, Exception exception, string tool, string sessionId);
}
