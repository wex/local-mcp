using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tools.Library;

/// <summary>Which saved scripts agents may see and run at all, before any client policy applies.</summary>
internal static class SavedScriptAvailability
{
    /// <summary>
    /// True for a script the user enabled and that does not wait for review (PLAN 7e). A script
    /// that needs review stays hidden even when <see cref="SavedScript.EnabledForAgents"/> is
    /// set, for instance in a hand-edited file: the store refuses that combination, this does
    /// not rely on it.
    /// </summary>
    public static bool IsAvailableToAgents(SavedScript script) => script is { EnabledForAgents: true, NeedsReview: false };
}
