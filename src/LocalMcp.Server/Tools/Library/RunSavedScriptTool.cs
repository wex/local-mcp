using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Scripting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Library;

[McpServerToolType]
internal static class RunSavedScriptTool
{
    public const string Name = "run_saved_script";

    /// <summary>First line of the activity entry's statement; the script's source follows it.</summary>
    internal const string StatementHeader = "// saved script: ";

    private const int MaxLoggedNameLength = 100;

    // Not read-only and destructive, like run_js: a saved script's conn.exec can change data.
    [McpServerTool(Name = Name, Title = "Run a saved script", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Runs a JavaScript script the user has reviewed and saved in the local-mcp app, by name, with your 'args'. Call
        list_saved_scripts first to see the scripts, what each does, its parameters and its source. Pass the
        parameter values in order as the 'args' array (args[0] is the first parameter); every required parameter
        must be given. The script runs exactly like run_js: same sandbox, host API, limits and result. Its database
        writes follow each profile's write mode ('never' refuses them; 'ask' shows each statement to the user for
        approval), except that a script the user marked allow_writes_without_asking writes on 'ask' profiles without
        a prompt. Returns output (the value the script passed to output(), null if none), console,
        console_truncated and elapsed_ms. An unknown name or missing required arguments fail with USAGE; script
        failures are SCRIPT_ERROR, TIMEOUT or LIMIT_EXCEEDED as for run_js.
        """)]
    public static async Task<CallToolResult> Run(
        ToolExecutor executor,
        ClientSession session,
        IScriptLibrary library,
        ScriptRunService scripts,
        McpServer server,
        [Description("Name of the saved script, as list_saved_scripts shows it.")] string name,
        [Description("The script's parameter values in order (args[0] is the first parameter). Any JSON values.")] JsonElement[]? args = null,
        [Description("Script timeout in seconds. Can only lower the default of 60.")] int? timeout_seconds = null,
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
            }
#pragma warning disable CA1031 // Rethrown unchanged inside the executor below.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                lookupFailure = ExceptionDispatchInfo.Capture(ex);
            }
        }

        var available = script is { EnabledForAgents: true } ? script : null;
        var call = new ToolCall(session, Name)
        {
            Statement = Statement(name, available),
            ParametersJson = ToolArguments.ParametersJson(args),
        };

        return await executor.RunAsync(
            call,
            server,
            ct =>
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
                return scripts.RunSavedAsync(session, available, args, timeout_seconds, ct);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The activity entry's statement: a comment line naming the script, then the source that
    /// runs, so the log shows exactly what ran. When the script is not available only the
    /// requested name is recorded, on one line.
    /// </summary>
    internal static string? Statement(string? requested, SavedScript? script)
    {
        if (script is not null)
        {
            return StatementHeader + script.Name + "\n" + script.Source;
        }

        if (string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        var oneLine = requested.ReplaceLineEndings(" ");
        return StatementHeader + (oneLine.Length > MaxLoggedNameLength ? oneLine[..MaxLoggedNameLength] + "..." : oneLine);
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
