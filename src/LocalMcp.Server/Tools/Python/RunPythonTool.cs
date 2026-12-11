using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Python;

/// <remarks>
/// Offered only to local sessions while Python is on and ready (<see cref="PythonToolVisibility"/>),
/// never to remote ones (no remote rule allows it), and checked again at every call.
/// </remarks>
[McpServerToolType]
internal static class RunPythonTool
{
    public const string Name = "run_python";

    // Not read-only, destructive and open-world: the script runs as the user, without a sandbox.
    [McpServerTool(Name = Name, Title = "Run a Python script on the user's computer", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("""
        Runs a Python script on the user's own computer, with the app-managed CPython, and returns the value it passes
        to localmcp.output(). There is no sandbox: the script runs as the user and can use their files, the network
        and devices (serial ports, USB, Bluetooth, Modbus, OPC UA, MQTT). So every new script is shown to the user,
        whole, with its packages and args, and runs only when they allow it; they may allow the same script (same
        source, packages and Python version) for the rest of this session. Use it for what SQL, the workspace and
        run_js cannot do, such as reading a device or a local tool's output. Do the heavy data work in SQL or the
        workspace, not in Python.
        Packages: declare PyPI packages in a PEP 723 block at the top, and nothing else in it:
          # /// script
          # dependencies = ["pyserial>=3.5"]
          # ///
        A malformed block, other keys or tables, URLs or paths as packages, or a package the user's allow-list does
        not have fail with USAGE before anything is asked. The first run of a new package set downloads it (that
        time counts); the result's packages_installed says so.
        The 'localmcp' module (import localmcp) is the way to the user's data, with the guardrails of the other tools:
        - localmcp.args: this call's 'args' list. localmcp.output(value): sets the result (JSON values; the last
          call wins; at most 32 KiB). print() output is the console.
        - localmcp.open(profile): a connection: .query(sql, params) returns a list of dicts with .columns and
          .truncated (capped like db_query); .exec(sql, params) writes, following the profile's write mode and
          approval like db_exec; .tables(), .describe(table).
        - localmcp.workspace.query(sql, params): SQL in this session's workspace.
          localmcp.workspace.import_file(table, name, replace=False): imports a CSV, Parquet, JSON, NDJSON or Excel
          file the script wrote in its working folder into a workspace table, so bulk data (device readings) goes
          to the workspace without passing through this conversation; then use workspace_query.
        - localmcp.api.get/request/graphql(...): the user's APIs from list_apis, as in run_js.
        A failed host call raises localmcp.HostError with .code (for example APPROVAL_DENIED).
        Write ? placeholders and pass values in params. Each run starts in a fresh, empty folder that is deleted
        afterwards; stdin is closed. Limits: a time limit (60 s by default, set by the user; waiting for the approval
        does not count) and a memory limit; console text is capped at 16 KiB.
        Returns output (null if output() was never called), console, console_truncated, elapsed_ms,
        packages_installed and python (the version), plus a 'warning' when a query result was truncated. Errors:
        USAGE (Python is off or not installed, a bad block), APPROVAL_DENIED, APPROVAL_TIMEOUT (no answer within two
        minutes), SCRIPT_ERROR (an uncaught exception or a non-zero exit; 'details' holds the console and
        exit_code), TIMEOUT and LIMIT_EXCEEDED. Saved Python scripts the user reviewed are in list_saved_scripts;
        prefer one that fits.
        """)]
    public static Task<CallToolResult> Run(
        ToolExecutor executor,
        ClientSession session,
        PythonRunService python,
        McpServer server,
        [Description("The Python source to run, with an optional PEP 723 block for packages.")] string source,
        [Description("Values the script reads as localmcp.args. Any JSON values.")] JsonElement[]? args = null,
        [Description("Time limit in seconds. Can only lower the user's setting (60 s by default).")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Statement = source,
            ParametersJson = ToolArguments.ParametersJson(args),
            ArgumentsJson = ToolArguments.ArgumentsJson(("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            ct => python.RunAsync(call, source, args, timeout_seconds, saved: null, [("timeout_seconds", timeout_seconds)], ct),
            cancellationToken);
    }
}
