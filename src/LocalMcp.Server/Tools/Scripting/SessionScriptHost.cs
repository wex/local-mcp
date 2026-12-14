using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Tools.Scripting;

/// <summary>
/// The app side of a script's host API (SPEC 9.1) for one <c>run_js</c> or
/// <c>run_saved_script</c> call, bound to the calling session. Every call gets the same
/// guardrails as the matching tool: queries and introspection through
/// <see cref="IQueryRunner"/> with the profile's limits, writes through the
/// <see cref="WriteGate"/> (the approval prompt names the tool and shows the statement) and
/// then <see cref="IQueryRunner.ExecAsync"/>, workspace queries in the session's own
/// workspace, API calls (PLAN 7g) through <see cref="ApiAccess"/> like the API tools, and for
/// Python runs (PLAN 7h) the import of a file from the run folder. Each call is also an activity
/// entry (<c>run_js/query</c>, <c>run_saved_script/exec</c>, <c>run_js/api_get</c>,
/// <c>run_python/import_file</c>, ...), so the user sees every statement and request a script made.
/// </summary>
/// <remarks>
/// A host created for a saved script the user marked "allow writes without asking" carries
/// its <see cref="WritePreApproval"/>: its writes on profiles in <see cref="WriteMode.Ask"/>
/// skip the prompt, and their activity entries say so in <see cref="ActivityEntry.Message"/>.
/// Only <see cref="ScriptRunService"/> creates hosts, and only its saved-script path passes a
/// pre-approval. A remote session's writes always ask, in the short window of
/// <see cref="RemoteWriteWait"/>, and an approved one's entry says the user approved it.
/// </remarks>
internal sealed partial class SessionScriptHost : IScriptHost
{
    // A host call's activity entry is "<tool>/<method>", e.g. run_js/query or run_saved_script/exec.
    public const string QueryMethod = "query";
    public const string ExecMethod = "exec";
    public const string TablesMethod = "tables";
    public const string DescribeMethod = "describe";
    public const string WorkspaceQueryMethod = "workspace_query";
    public const string ApiGetMethod = "api_get";
    public const string ApiRequestMethod = "api_request";
    public const string GraphQlMethod = "graphql";
    public const string ImportFileMethod = "import_file";

    /// <summary>The name a run folder's file is shown under in messages: <c>run/&lt;file name&gt;</c>.</summary>
    public const string RunFolderName = "run";

    private static readonly JsonSerializerOptions ParameterJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private int _truncatedResults;
    private int _truncatedResponses;

    private readonly ClientSession _session;
    private readonly string _tool;
    private readonly string? _scriptName;
    private readonly WritePreApproval? _preApproval;
    private readonly IQueryRunner _queries;
    private readonly WriteGate _gate;
    private readonly IActivityLog _activity;
    private readonly IPauseState _pause;
    private readonly TimeProvider _time;
    private readonly IServiceProvider _services;
    private readonly ClientPolicies _policies;
    private readonly ILogger _logger;
    private readonly ApprovalClock _approvalClock;

    /// <param name="queries">For a remote session, the policy's view of the query runner (<see cref="ClientPolicies.Queries"/>).</param>
    public SessionScriptHost(
        ClientSession session,
        string tool,
        string? scriptName,
        WritePreApproval? preApproval,
        IQueryRunner queries,
        WriteGate gate,
        IActivityLog activity,
        IPauseState pause,
        TimeProvider time,
        IServiceProvider services,
        ClientPolicies policies,
        ILogger logger)
    {
        _policies = policies;
        _session = session;
        _tool = tool;
        _scriptName = scriptName;
        _preApproval = preApproval;
        _queries = queries;
        _gate = gate;
        _activity = activity;
        _pause = pause;
        _time = time;
        _services = services;
        _logger = logger;
        _approvalClock = new ApprovalClock(time);
    }

    /// <summary>
    /// The time this host's calls have spent waiting for the user's answer to an approval prompt
    /// (PLAN 7i): a local prompt, a remote client's short window, or a remote pending wait, with
    /// a wait in progress included. The checks before a prompt and the query or request after it
    /// do not count. A Python run's time cap leaves this out.
    /// </summary>
    public TimeSpan ApprovalWait => _approvalClock.Total;

    public Task<string> OpenAsync(string profile, CancellationToken cancellationToken) =>
        HintApiAsync(
            profile,
            async () =>
            {
                // A profile outside a remote client's policy fails exactly as a missing one.
                var found = string.IsNullOrWhiteSpace(profile) || !_policies.For(_session).AllowsProfile(profile)
                    ? null
                    : await _services.GetRequiredService<IProfileStore>().FindAsync(profile, cancellationToken).ConfigureAwait(false);
                return found is { EnabledForAgents: true } ? found.Name : throw WriteGate.UnknownProfile(profile);
            },
            cancellationToken);

    /// <summary>
    /// A database call: when the profile is unknown but names an API the session may see, the
    /// <see cref="ErrorCode.UnknownProfile"/> message says so (<see cref="ApiAccess.HintApiAsync"/>).
    /// </summary>
    private Task<T> HintApiAsync<T>(string? profile, Func<Task<T>> body, CancellationToken cancellationToken) =>
        _services.GetService<ApiAccess>() is { } apis
            ? apis.HintApiAsync(_policies.For(_session), profile, body, cancellationToken)
            : body();

    /// <summary>
    /// When this run is stopped by its time limit (for a remote session, the client's cap is
    /// part of it), or null when not known. A remote client's write waits for the user only
    /// within it (PLAN 7e, the short window). Set by <see cref="ScriptRunService"/> before the run.
    /// </summary>
    public DateTimeOffset? RunEndsAt { get; set; }

    /// <summary>How many query results this run got cut at a row or byte limit (truncated: true).</summary>
    public int TruncatedResults => Volatile.Read(ref _truncatedResults);

    /// <summary>How many API responses this run got cut at their byte limit (truncated: true).</summary>
    public int TruncatedResponses => Volatile.Read(ref _truncatedResponses);

    public async Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        Count(await RecordAsync(
            QueryMethod,
            profile,
            sql,
            parameters,
            ct => HintApiAsync(profile, () => _queries.QueryAsync(new StatementRequest(Required(profile, "profile"), Required(sql, "sql"), parameters ?? []), ct), ct),
            r => r.RowCount,
            cancellationToken).ConfigureAwait(false));

    private QueryResult Count(QueryResult result)
    {
        if (result.Truncated)
        {
            Interlocked.Increment(ref _truncatedResults);
        }

        return result;
    }

    /// <summary>What the approval prompt shows as the tool: the saved script's name is part of it.</summary>
    private string PromptTool => _scriptName is null ? _tool : $"{_tool}: {_scriptName}";

    public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        string? note = null;
        return RecordAsync(
            ExecMethod,
            profile,
            sql,
            parameters,
            ct => HintApiAsync(profile, async () =>
            {
                var request = new StatementRequest(Required(profile, "profile"), Required(sql, "sql"), parameters ?? []);

                // Before the gate, so a remote client's write never reaches a prompt: refused
                // without writes in its policy, and a profile outside it fails as a missing one.
                var policy = _policies.For(_session);
                policy.CheckWrites();
                policy.CheckProfileAsGate(request.Profile);

                // A remote client's write gets the short window only: a script cannot be
                // resumed, so an unanswered prompt closes and the write fails (PLAN 7e).
                var remoteWait = policy.IsRemote ? RemoteWriteWait.ShortWindow(_session.PrincipalId ?? Guid.Empty, RunEndsAt) : null;
                var authorization = await _gate.AuthorizeAsync(
                    new ApprovalRequest(_session.DisplayName, _session.SessionId, PromptTool, request.Profile, request.Sql, ParametersJson(parameters) ?? "[]", _session.Origin),
                    _preApproval,
                    remoteWait,
                    _approvalClock,
                    ct).ConfigureAwait(false);
                if (authorization == WriteAuthorization.PreApproved)
                {
                    note = _preApproval!.ActivityNote;
                }
                else if (policy.IsRemote)
                {
                    note = RemoteApprovalNotes.For(authorization);
                }

                return await _queries.ExecAsync(request, ct).ConfigureAwait(false);
            }, ct),
            r => r.RowsAffected,
            cancellationToken,
            () => note);
    }

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken) =>
        RecordAsync(
            TablesMethod,
            profile,
            null,
            null,
            ct => HintApiAsync(profile, () => _queries.ListTablesAsync(Required(profile, "profile"), string.IsNullOrWhiteSpace(schema) ? null : schema, ct), ct),
            r => r.Count,
            cancellationToken,
            argumentsJson: ToolArguments.ArgumentsJson(("schema", schema)));

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) =>
        RecordAsync(
            DescribeMethod,
            profile,
            null,
            null,
            ct => HintApiAsync(profile, () => _queries.DescribeAsync(Required(profile, "profile"), Required(table, "table"), ct), ct),
            _ => null,
            cancellationToken,
            argumentsJson: ToolArguments.ArgumentsJson(("table", table)));

    public async Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) =>
        Count(await RecordAsync(
            WorkspaceQueryMethod,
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
                return await workspace.QueryAsync(sql, parameters ?? [], _policies.For(_session).Cap((RequestedLimits?)null), ct).ConfigureAwait(false);
            },
            r => r.RowCount,
            cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// <c>localmcp.workspace.import_file</c> (PLAN 7h): imports a file a Python script wrote in
    /// its run folder into the session's workspace exactly as <c>workspace_import</c> imports a
    /// shared file (same formats, options and limits; the table is of unknown origin). The bridge
    /// has already checked that <paramref name="fullPath"/> is a plain file inside the run folder;
    /// the workspace gets it as a <see cref="ResolvedPath"/> in a read-only folder made for the
    /// call, so its messages name the file as <c>run/&lt;file name&gt;</c>. Recorded as
    /// <c>&lt;tool&gt;/import_file</c> with the table, file name, format and row count.
    /// </summary>
    public Task<WorkspaceTableInfo> ImportRunFileAsync(string table, string fullPath, FileFormat format, bool replace, ImportOptions options, CancellationToken cancellationToken) =>
        RecordAsync(
            ImportFileMethod,
            null,
            null,
            null,
            async ct =>
            {
                ArgumentNullException.ThrowIfNull(options);
                Required(table, "table");
                Required(fullPath, "file");

                // Python never runs for a remote client; a host of one never imports a file.
                var policy = _policies.For(_session);
                if (policy.IsRemote)
                {
                    throw new LocalMcpException(ErrorCode.NotAllowedForClient, SessionPolicy.ToolRefused);
                }

                var manager = _services.GetService<IWorkspaceManager>()
                    ?? throw new LocalMcpException(ErrorCode.Internal, "The workspace is not available in this version of local-mcp.");
                var full = Path.GetFullPath(fullPath);
                var folder = new SharedFolder
                {
                    Id = Guid.Empty,
                    Name = RunFolderName,
                    Path = Path.GetDirectoryName(full) ?? full,
                    Access = FolderAccess.ReadOnly,
                };
                var workspace = await manager.GetAsync(_session.SessionId, ct).ConfigureAwait(false);
                return await workspace.ImportAsync(table, new ResolvedPath(full, folder), format, replace, options, ct).ConfigureAwait(false);
            },
            r => r.RowCount,
            cancellationToken,
            argumentsJson: ToolArguments.ArgumentsJson(
                ("table", table),
                ("file", fullPath is null ? null : Path.GetFileName(fullPath)),
                ("format", format.ToString().ToLowerInvariant()),
                ("sheet", options?.Sheet),
                ("replace", replace)));

    public Task<ApiResponse> ApiGetAsync(string api, ApiRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var entry = new ApiEntry(api, $"{request.Method} {request.Path}", ApiArguments.LogBody(request.Body), QueryArguments(request));
        return RecordApiAsync(
            ApiGetMethod,
            entry,
            async (apis, policy, ct) =>
            {
                var source = await apis.ResolveAsync(policy, api, ct).ConfigureAwait(false);
                entry.Profile = source.Name;
                if (source.Kind == ApiKind.Rest)
                {
                    entry.Statement = $"{request.Method.Trim().ToUpperInvariant()} {apis.Client.DisplayUrl(source, request)}";
                }

                return await apis.ReadAsync(policy, source, request, null, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<ApiResponse> ApiRequestAsync(string api, ApiRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var entry = new ApiEntry(api, $"{request.Method} {request.Path}", ApiArguments.LogBody(request.Body), QueryArguments(request));
        return RecordApiAsync(
            ApiRequestMethod,
            entry,
            async (apis, policy, ct) =>
            {
                // Before the gate, so a remote client's write never reaches a prompt: refused
                // without writes in its policy, and an API outside it fails as a missing one.
                policy.CheckApiWrites();
                var source = await apis.ResolveAsync(policy, api, ct).ConfigureAwait(false);
                entry.Profile = source.Name;
                var verb = request.Method.Trim().ToUpperInvariant();
                if (source.Kind == ApiKind.Rest && verb is "POST" or "PUT" or "PATCH" or "DELETE")
                {
                    entry.Statement = $"{verb} {apis.Client.DisplayUrl(source, request with { Method = verb })}";
                }

                // A remote client's write gets the short window only (PLAN 7e).
                var remoteWait = policy.IsRemote ? RemoteWriteWait.ShortWindow(_session.PrincipalId ?? Guid.Empty, RunEndsAt) : null;
                var (response, authorization) = await apis.WriteAsync(
                    new ApiWrite(_session, policy, source, request, PromptTool, null, _preApproval, remoteWait, _approvalClock),
                    ct).ConfigureAwait(false);
                entry.Note = Note(authorization, policy);
                return response;
            },
            cancellationToken);
    }

    public Task<ApiResponse> ApiGraphQlAsync(string api, GraphQlRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var entry = new ApiEntry(api, request.Query, request.Variables?.ToJsonString(), ToolArguments.ArgumentsJson(("operation_name", request.OperationName)));
        return RecordApiAsync(
            GraphQlMethod,
            entry,
            async (apis, policy, ct) =>
            {
                var source = await apis.ResolveAsync(policy, api, ct).ConfigureAwait(false);
                entry.Profile = source.Name;
                var remoteWait = policy.IsRemote ? RemoteWriteWait.ShortWindow(_session.PrincipalId ?? Guid.Empty, RunEndsAt) : null;
                var (response, authorization) = await apis.GraphQlAsync(
                    new ApiGraphQl(_session, policy, source, request, PromptTool, null, _preApproval, remoteWait, _approvalClock),
                    ct).ConfigureAwait(false);
                entry.Note = authorization is { } given ? Note(given, policy) : null;
                return response;
            },
            cancellationToken);
    }

    /// <summary>What a write's activity entry adds: a saved script's pre-approval, or a remote client's approval.</summary>
    private string? Note(WriteAuthorization authorization, SessionPolicy policy) =>
        authorization == WriteAuthorization.PreApproved ? _preApproval?.ActivityNote
        : policy.IsRemote ? RemoteApprovalNotes.For(authorization)
        : null;

    private static string? QueryArguments(ApiRequest request) =>
        request.Query.Count == 0
            ? null
            : ToolArguments.ArgumentsJson(("query", string.Join('&', request.Query.Select(p => $"{p.Key}={p.Value}"))));

    /// <summary>
    /// Runs one API host call (PLAN 7g) with the pause rule and records it as
    /// <c>&lt;tool&gt;/&lt;method&gt;</c>: the API, the method and checked URL (or the GraphQL
    /// document), the body or variables, and the status; never the response body.
    /// </summary>
    private async Task<ApiResponse> RecordApiAsync(
        string method,
        ApiEntry entry,
        Func<ApiAccess, SessionPolicy, CancellationToken, Task<ApiResponse>> body,
        CancellationToken cancellationToken)
    {
        var tool = _tool + "/" + method;
        var startedAt = _time.GetUtcNow();
        var started = _time.GetTimestamp();
        ErrorCode? error = null;
        string? message = null;
        int? status = null;
        try
        {
            if (_pause.IsPaused)
            {
                throw new LocalMcpException(ErrorCode.Paused, ToolExecutor.PausedMessage);
            }

            var apis = _services.GetService<ApiAccess>()
                ?? throw new LocalMcpException(ErrorCode.Internal, ApiAccess.UnavailableMessage);
            var response = await body(apis, _policies.For(_session), cancellationToken).ConfigureAwait(false);
            status = response.Status;
            if (response.Truncated)
            {
                Interlocked.Increment(ref _truncatedResponses);
            }

            return response;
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
            if (error is null && entry.Note is { } extra)
            {
                message = extra;
            }

            await AppendAsync(tool, entry.Profile, entry.Statement, null, entry.ArgumentsJson, null, startedAt, _time.GetElapsedTime(started), error, message, entry.ParametersJson, status).ConfigureAwait(false);
        }
    }

    /// <summary>What an API host call's activity entry says; the call fills in what it learns.</summary>
    private sealed class ApiEntry(string? profile, string? statement, string? parametersJson, string? argumentsJson)
    {
        public string? Profile { get; set; } = profile;

        public string? Statement { get; set; } = statement;

        public string? ParametersJson { get; } = parametersJson;

        public string? ArgumentsJson { get; } = argumentsJson;

        public string? Note { get; set; }
    }

    /// <summary>
    /// Runs one host call with the pause rule and records it in the activity log as
    /// <c>&lt;tool&gt;/&lt;method&gt;</c>, whatever the outcome. <paramref name="note"/> is read
    /// after the call and added to the entry's message (e.g. that a write was pre-approved).
    /// <paramref name="statement"/> is SQL only; other arguments (a table or schema name) go in
    /// <paramref name="argumentsJson"/>.
    /// </summary>
    private async Task<T> RecordAsync<T>(
        string method,
        string? profile,
        string? statement,
        IReadOnlyList<object?>? parameters,
        Func<CancellationToken, Task<T>> body,
        Func<T, long?> rowCount,
        CancellationToken cancellationToken,
        Func<string?>? note = null,
        string? argumentsJson = null)
    {
        var tool = _tool + "/" + method;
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
            if (note?.Invoke() is { } extra)
            {
                message = message is null ? extra : $"{message} ({extra})";
            }

            await AppendAsync(tool, profile, statement, parameters, argumentsJson, rows, startedAt, _time.GetElapsedTime(started), error, message).ConfigureAwait(false);
        }
    }

    private async Task AppendAsync(
        string tool,
        string? profile,
        string? statement,
        IReadOnlyList<object?>? parameters,
        string? argumentsJson,
        long? rows,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        ErrorCode? error,
        string? message,
        string? parametersJson = null,
        int? httpStatus = null)
    {
        var entry = new ActivityEntry
        {
            Timestamp = startedAt,
            Client = _session.DisplayName,
            SessionId = _session.SessionId,
            Origin = _session.Origin,
            Tool = tool,
            Profile = profile,
            Statement = statement,
            ParametersJson = parametersJson ?? ParametersJson(parameters),
            ArgumentsJson = argumentsJson,
            RowCount = error is null ? rows : null,
            HttpStatus = httpStatus,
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
