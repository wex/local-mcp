namespace LocalMcp.Server.Tools.Workspace;

/// <summary>How the workspace tools describe a call in the activity log.</summary>
internal static class WorkspaceActivity
{
    /// <summary>
    /// The SQL text followed by a comment line naming where the data goes, so the activity log
    /// shows it and its text search finds it: <c>-- &lt;prefix&gt; &lt;target&gt;</c>. The SQL alone
    /// when <paramref name="target"/> is blank; null when there is no SQL.
    /// </summary>
    public static string? WithTarget(string? sql, string prefix, string? target)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(target) ? sql : $"{sql}\n-- {prefix} {target}";
    }
}
