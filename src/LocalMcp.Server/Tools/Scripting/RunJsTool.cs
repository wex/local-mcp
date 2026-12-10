using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Scripting;

[McpServerToolType]
internal static class RunJsTool
{
    public const string Name = "run_js";

    // Not read-only and destructive: conn.exec can change data (subject to the profile's write mode).
    [McpServerTool(Name = Name, Title = "Run a JavaScript script", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Runs a short JavaScript script (plain ECMAScript: no Node APIs, npm packages, TypeScript or modules) in a
        sandbox and returns the value it passes to output(). Use it when a small result needs reshaping or combining
        in ways SQL makes awkward, for example merging rows from two profiles or computing derived values. Do the
        heavy work in SQL first (db_query), and use the workspace tools for large data, statistics or files; a
        script is not a way around the result caps. The host API is all a script can reach (no files, processes or
        environment, and no network beyond the user's APIs):
        - open(profile): a connection to a profile from list_profiles.
        - conn.query(sql, params): array of row objects; read-only and capped like db_query (rows, bytes, time).
          The array also has two properties that JSON.stringify and for...of skip: 'columns' ([{name, type}]) and
          'truncated'. When truncated is true the rows stop at the cap (500 rows or 32 KiB by default) and are not
          the whole result: check it, aggregate in SQL instead, or load the data with workspace_load and use
          workspace.query.
        - conn.exec(sql, params): a writing statement; follows the profile's write mode like db_exec: 'never' throws
          WRITE_NOT_ALLOWED, 'ask' shows the statement to the user and waits up to two minutes for approval,
          'allow' runs it.
        - conn.tables(), conn.describe(table): introspection like db_tables and db_describe.
        - workspace.query(sql, params): SQL against this session's workspace; same row shape, columns and truncated.
        - api.get(api, path, {query, headers, method, body}), api.request(api, method, path, {query, headers, body,
          form}), api.graphql(api, query, variables, operationName): the APIs from list_apis, with the checks of
          api_get, api_request and graphql; api.request and GraphQL mutations follow the API's write mode like
          conn.exec. Each returns {status, headers, content_type, json, text, truncated}; a non-2xx status is
          returned, not thrown. A response with truncated true has no json, only the start of the body as text.
        - args: the 'args' array of this call. output(value): sets the result. console.log(...): captured.
        Write ? placeholders and pass values in params; never paste values into the SQL. A failed host call throws
        an Error whose 'code' property is the error code (e.g. QUERY_ERROR), which the script may catch. Limits:
        a timeout (60 s by default; time spent waiting for database calls and approval prompts does not count),
        memory, call depth and statement count. The output value is capped at 32 KiB and console text at 16 KiB.
        Returns output (null if output() was never called), console, console_truncated and elapsed_ms, plus a
        'warning' when any query result in the run was truncated, so a partial result is never silent. An uncaught
        exception or syntax error fails with SCRIPT_ERROR (an uncaught host error keeps its code in the message);
        limits fail with TIMEOUT or LIMIT_EXCEEDED. Console output is returned on failure too: the error's
        'details' holds console and console_truncated with what the script logged before it failed (absent when
        nothing was logged, or when the script had to be killed for its time or memory).
        The user may also have saved reviewed scripts for recurring tasks: list_saved_scripts shows them, and
        run_saved_script runs one by name with args. Prefer a saved script that fits over writing a new one.
        """)]
    public static Task<CallToolResult> Run(
        ToolExecutor executor,
        ClientSession session,
        ScriptRunService scripts,
        McpServer server,
        [Description("The JavaScript source to run.")] string script,
        [Description("Values the script reads as the global 'args' array. Any JSON values.")] JsonElement[]? args = null,
        [Description("Script timeout in seconds. Can only lower the default of 60.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Statement = script,
            ParametersJson = ToolArguments.ParametersJson(args),
            ArgumentsJson = ToolArguments.ArgumentsJson(("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            ct => scripts.RunAsync(session, script, args, timeout_seconds, ct),
            cancellationToken);
    }
}
