using LocalMcp.Server.Tools;
using LocalMcp.Server.Tools.Apis;
using LocalMcp.Server.Tools.Library;
using LocalMcp.Server.Tools.Python;
using LocalMcp.Server.Tools.Scripting;
using LocalMcp.Server.Tools.Workspace;

namespace LocalMcp.Server.Policy;

/// <summary>When a remote session may see and call a tool (decision 0001, 4.6).</summary>
internal enum RemoteToolRule
{
    /// <summary>Always; the tool's own arguments may still be refused (a profile, a path).</summary>
    Always,

    /// <summary>Only when the client's policy allows writes.</summary>
    Writes,

    /// <summary>Only when the client's policy allows reading shared folders.</summary>
    ReadSharedFolders,

    /// <summary>
    /// Only when the client's policy allows at least one API source (PLAN 7g). The tool list
    /// also needs one of them to exist and be enabled for agents (<see cref="ClientPolicyToolVisibility"/>).
    /// </summary>
    Apis,

    /// <summary>Only when the client's policy allows at least one API source and writes; listed as <see cref="Apis"/> is.</summary>
    ApiWrites,

    /// <summary>Never.</summary>
    Never,
}

/// <summary>
/// The tool list of remote sessions, in one table: <see cref="ClientPolicyToolVisibility"/>
/// hides by it and <see cref="ToolExecutor"/> refuses calls by it. A tool that is not in the
/// table is <see cref="RemoteToolRule.Never"/>, so a new tool reaches cloud clients only after
/// someone decides that it may.
/// </summary>
internal static class RemoteToolRules
{
    private static readonly Dictionary<string, RemoteToolRule> Rules = new(StringComparer.Ordinal)
    {
        // Profiles outside the allowlist are refused as unknown inside each tool.
        [ListProfilesTool.Name] = RemoteToolRule.Always,
        [DbQueryTool.Name] = RemoteToolRule.Always,
        [DbTablesTool.Name] = RemoteToolRule.Always,
        [DbDescribeTool.Name] = RemoteToolRule.Always,
        [DbSchemaTool.Name] = RemoteToolRule.Always,
        [DbExecTool.Name] = RemoteToolRule.Writes,

        // Scripts stay: their host calls follow the policy (profiles, caps, no writes), and
        // saved scripts that name a profile the client may not see are left out.
        [RunJsTool.Name] = RemoteToolRule.Always,
        [ListSavedScriptsTool.Name] = RemoteToolRule.Always,
        [RunSavedScriptTool.Name] = RemoteToolRule.Always,

        // The session's own workspace stays on the machine.
        [WorkspaceLoadTool.Name] = RemoteToolRule.Always,
        [WorkspaceQueryTool.Name] = RemoteToolRule.Always,
        [WorkspaceTablesTool.Name] = RemoteToolRule.Always,

        // Saved workspaces record the profiles their tables came from (WP 6B). A remote client
        // lists, opens and replaces only those whose sources are all on its allowlist and that
        // hold no rows of unknown origin (SavedWorkspaceAccess); others are unknown to it, as a
        // hidden profile is. The path forms keep the shared-folder rules: saving to a folder is
        // refused, opening a file from one needs the read opt-in.
        [ListSavedWorkspacesTool.Name] = RemoteToolRule.Always,
        [WorkspaceSaveTool.Name] = RemoteToolRule.Always,
        [WorkspaceOpenTool.Name] = RemoteToolRule.Always,

        // A file sent to a cloud agent leaves the machine: reading is a per-client opt-in.
        [ListSharedFoldersTool.Name] = RemoteToolRule.ReadSharedFolders,
        [ListSharedFilesTool.Name] = RemoteToolRule.ReadSharedFolders,
        [WorkspaceImportTool.Name] = RemoteToolRule.ReadSharedFolders,

        // API sources (PLAN 7g): offered only once the policy allows an API; APIs outside it are
        // refused as unknown inside each tool. api_request always writes; a GraphQL mutation is
        // refused inside the tool without writes.
        [ListApisTool.Name] = RemoteToolRule.Apis,
        [ApiDescribeTool.Name] = RemoteToolRule.Apis,
        [ApiGetTool.Name] = RemoteToolRule.Apis,
        [GraphQlTool.Name] = RemoteToolRule.Apis,
        [ApiRequestTool.Name] = RemoteToolRule.ApiWrites,

        // Remote clients never write to the user's folders.
        [WorkspaceExportTool.Name] = RemoteToolRule.Never,

        // Python runs on the user's machine without a sandbox (PLAN 7h): local clients only,
        // whatever a remote client's policy says. Its saved Python scripts are hidden too
        // (list_saved_scripts, run_saved_script). Do not give this tool any other rule.
        [RunPythonTool.Name] = RemoteToolRule.Never,
    };

    /// <summary>The tools that have a rule.</summary>
    public static IReadOnlyCollection<string> KnownTools => Rules.Keys;

    /// <summary>
    /// Tools no remote client ever gets, whatever the table above says: <see cref="For"/>
    /// answers <see cref="RemoteToolRule.Never"/> for them before it looks at the table.
    /// </summary>
    public static IReadOnlySet<string> LocalOnlyTools { get; } = new HashSet<string>(StringComparer.Ordinal) { RunPythonTool.Name };

    public static RemoteToolRule For(string tool) =>
        !LocalOnlyTools.Contains(tool) && Rules.TryGetValue(tool, out var rule) ? rule : RemoteToolRule.Never;
}
