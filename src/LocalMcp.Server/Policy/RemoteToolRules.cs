using LocalMcp.Server.Tools;
using LocalMcp.Server.Tools.Library;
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

        // Saved workspaces are not offered to remote clients: a saved workspace does not record
        // which profiles its tables came from, so opening one a local agent saved could hand a
        // cloud client data from a profile outside its allowlist. Saving alone would be
        // useless without opening. (Integration 5; revisit when saved workspaces record their
        // source profiles.)
        [ListSavedWorkspacesTool.Name] = RemoteToolRule.Never,
        [WorkspaceSaveTool.Name] = RemoteToolRule.Never,
        [WorkspaceOpenTool.Name] = RemoteToolRule.Never,

        // A file sent to a cloud agent leaves the machine: reading is a per-client opt-in.
        [ListSharedFoldersTool.Name] = RemoteToolRule.ReadSharedFolders,
        [ListSharedFilesTool.Name] = RemoteToolRule.ReadSharedFolders,
        [WorkspaceImportTool.Name] = RemoteToolRule.ReadSharedFolders,

        // Remote clients never write to the user's folders.
        [WorkspaceExportTool.Name] = RemoteToolRule.Never,
    };

    /// <summary>The tools that have a rule.</summary>
    public static IReadOnlyCollection<string> KnownTools => Rules.Keys;

    public static RemoteToolRule For(string tool) =>
        Rules.TryGetValue(tool, out var rule) ? rule : RemoteToolRule.Never;
}
