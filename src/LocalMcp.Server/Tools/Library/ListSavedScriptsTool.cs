using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Library;

[McpServerToolType]
internal static class ListSavedScriptsTool
{
    public const string Name = "list_saved_scripts";

    [McpServerTool(Name = Name, Title = "List saved scripts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the JavaScript scripts the user has reviewed and saved in the local-mcp app for recurring tasks. Run one
        with run_saved_script instead of writing a new run_js script when one fits. For each script you get its name
        (pass it to run_saved_script), the user's description of what it does and returns, its parameters in order
        (pass their values as the 'args' array: args[0] is the first parameter; required ones must be given), whether
        the user allowed its database writes to run without an approval prompt (allow_writes_without_asking), and its
        source, so you can see what it does and the shape of its output. You cannot create or change saved scripts;
        only the user can, in the app.
        """)]
    public static Task<CallToolResult> List(
        ToolExecutor executor,
        ClientSession session,
        IScriptLibrary library,
        IProfileStore profiles,
        ClientPolicies policies,
        McpServer server,
        CancellationToken cancellationToken) =>
        executor.RunAsync(
            new ToolCall(session, Name),
            server,
            async ct =>
            {
                // A remote session sees only scripts that name no profile hidden from it, and
                // never a pre-approval, which does not apply to it.
                var policy = policies.For(session);
                var filter = await SavedScriptFilter.ForAsync(policy, profiles, ct).ConfigureAwait(false);
                var all = await library.ListAsync(ct).ConfigureAwait(false);
                var visible = all
                    .Where(s => SavedScriptAvailability.IsAvailableToAgents(s) && filter.Allows(s))
                    .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(s => SavedScriptSummary.From(policy.IsRemote ? s with { AllowWritesWithoutAsking = false } : s))
                    .ToList();
                return new SavedScriptList(visible);
            },
            cancellationToken);

    internal sealed record SavedScriptList(IReadOnlyList<SavedScriptSummary> Scripts);

    /// <summary>
    /// What an agent sees of a saved script. Built field by field so a new
    /// <see cref="SavedScript"/> property never reaches agents by default.
    /// </summary>
    internal sealed record SavedScriptSummary(
        string Name,
        string Description,
        IReadOnlyList<ParameterSummary> Parameters,
        bool AllowWritesWithoutAsking,
        string Source)
    {
        public static SavedScriptSummary From(SavedScript script) => new(
            script.Name,
            script.Description ?? string.Empty,
            script.Parameters.Select(p => new ParameterSummary(p.Name, p.Description ?? string.Empty, p.Required)).ToList(),
            script.AllowWritesWithoutAsking,
            script.Source);
    }

    internal sealed record ParameterSummary(string Name, string Description, bool Required);
}
