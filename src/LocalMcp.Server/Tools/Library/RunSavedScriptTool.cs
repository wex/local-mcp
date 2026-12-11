using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Python;
using LocalMcp.Server.Tools.Scripting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Library;

[McpServerToolType]
internal static class RunSavedScriptTool
{
    public const string Name = "run_saved_script";

    // Not read-only and destructive, like run_js: a saved script's conn.exec can change data.
    [McpServerTool(Name = Name, Title = "Run a saved script", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Runs a script the user has reviewed and saved in the local-mcp app, by name, with your 'args'. Call
        list_saved_scripts first to see the scripts, what each does, its language, its parameters and its source.
        Pass the parameter values in order as the 'args' array (args[0] is the first parameter); every required
        parameter must be given. A JavaScript script runs exactly like run_js: same sandbox, host API, limits and
        result. A Python script runs like run_python, on the user's computer without a sandbox: it asks the user
        first unless they marked it run_without_asking, and returns run_python's result. Database writes follow each
        profile's write mode ('never' refuses them; 'ask' shows each statement to the user for approval), except that
        a script the user marked allow_writes_without_asking writes on 'ask' profiles without a prompt. Returns
        output (the value the script passed to output(), null if none), console, console_truncated and elapsed_ms,
        plus a 'warning' when a query result inside the script was truncated at its row or size cap (the output may
        then rest on partial data). An unknown name or missing required arguments fail with USAGE; script failures
        are SCRIPT_ERROR, TIMEOUT or LIMIT_EXCEEDED as for run_js, and like run_js a failure still returns the
        console output logged before it, in the error's 'details' (console, console_truncated).
        """)]
    public static async Task<CallToolResult> Run(
        ToolExecutor executor,
        ClientSession session,
        IScriptLibrary library,
        ScriptRunService scripts,
        IProfileStore profiles,
        ClientPolicies policies,
        PythonRunService python,
        McpServer server,
        [Description("Name of the saved script, as list_saved_scripts shows it.")] string name,
        [Description("The script's parameter values in order (args[0] is the first parameter). Any JSON values.")] JsonElement[]? args = null,
        [Description("Script timeout in seconds. Can only lower the default (60 s for JavaScript; the user's setting for Python).")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        // The script is looked up before the call starts so its activity entry can record the
        // source that runs. A failed lookup is thrown again inside the executor, which maps and
        // logs it like any other failure.
        SavedScript? script = null;
        ExceptionDispatchInfo? lookupFailure = null;
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                script = await library.FindAsync(name, cancellationToken).ConfigureAwait(false);

                // A script hidden from a remote session's list is unknown to it, like a missing one;
                // so is every Python script (PLAN 7h), and a script in a language this app does not run.
                if (script is not null)
                {
                    var filter = await SavedScriptFilter.ForAsync(policies.For(session), profiles, cancellationToken).ConfigureAwait(false);
                    var runs = script.Language == ScriptLanguage.JavaScript
                        || (script.Language == ScriptLanguage.Python && session.Origin != ClientOrigin.Remote);
                    script = runs && filter.Allows(script) ? script : null;
                }
            }
#pragma warning disable CA1031 // Rethrown unchanged inside the executor below.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                lookupFailure = ExceptionDispatchInfo.Capture(ex);
            }
        }

        // Disabled and unreviewed scripts fail exactly like a missing one.
        var available = script is not null && SavedScriptAvailability.IsAvailableToAgents(script) ? script : null;
        // The entry names the script in its arguments and records the source that runs as its
        // statement; a script that is not available records only the requested name.
        (string Name, object? Value)[] logged = [("name", available?.Name ?? name), ("timeout_seconds", timeout_seconds)];
        var call = new ToolCall(session, Name)
        {
            Statement = available?.Source,
            ParametersJson = ToolArguments.ParametersJson(args),
            ArgumentsJson = ToolArguments.ArgumentsJson(logged),
        };

        return await executor.RunAsync<object>(
            call,
            server,
            async ct =>
            {
                ToolArguments.Required(name, nameof(name));
                lookupFailure?.Throw();
                if (available is null)
                {
                    throw new LocalMcpException(
                        ErrorCode.Usage,
                        $"There is no saved script named '{name}' available to agents. Call list_saved_scripts to see the saved scripts.");
                }

                CheckArguments(available, args?.Length ?? 0);

                // A Python script runs the way run_python does: the same checks (Python on and
                // ready, the PEP 723 block, the allow-list), the run prompt unless the user marked
                // it to run without asking, and the same result.
                return available.Language == ScriptLanguage.Python
                    ? await python.RunAsync(call, available.Source, args, timeout_seconds, available, logged, ct).ConfigureAwait(false)
                    : await scripts.RunSavedAsync(session, available, args, timeout_seconds, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fails with <see cref="ErrorCode.Usage"/> when a required parameter has no value in <c>args</c>.</summary>
    private static void CheckArguments(SavedScript script, int given)
    {
        var missing = script.Parameters
            .Select((p, i) => (Parameter: p, Index: i))
            .Where(p => p.Parameter.Required && p.Index >= given)
            .Select(p => p.Parameter.Name)
            .ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var expected = string.Join(", ", script.Parameters.Select(p => p.Required ? p.Name : p.Name + " (optional)"));
        throw new LocalMcpException(
            ErrorCode.Usage,
            $"Saved script '{script.Name}' is missing required argument{(missing.Count == 1 ? string.Empty : "s")} {string.Join(", ", missing)}. "
            + $"Pass 'args' in this order: [{expected}]. Call list_saved_scripts to see what each parameter means.");
    }
}
