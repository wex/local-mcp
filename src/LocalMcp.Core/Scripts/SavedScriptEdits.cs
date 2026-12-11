using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;

namespace LocalMcp.Core.Scripts;

/// <summary>
/// What an edit does to a saved Python script's "run without asking" mark (PLAN 7h): the user
/// gave it for one source (packages included, since they are declared in the source's PEP 723
/// block) in one language, so an edit that changes either keeps the mark only when the user
/// confirms it again. This is the rule "allow writes without asking" follows in the editor.
/// </summary>
/// <remarks>
/// <see cref="IScriptLibrary.SaveAsync"/> takes a <see cref="SavedScript"/> only, so it cannot
/// tell a confirmed mark from one carried over by a copy (<c>stored with { Source = ... }</c>):
/// whoever saves an edit decides with <see cref="ApplyEdit"/> first.
/// </remarks>
public static class SavedScriptEdits
{
    /// <summary>
    /// True when <paramref name="edited"/> runs other code than <paramref name="stored"/>: another
    /// language, or another source (compared as the runtime writes it, so line ends and a
    /// byte-order mark alone are no change).
    /// </summary>
    public static bool ChangesCode(SavedScript stored, SavedScript edited)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(edited);
        return stored.Language != edited.Language
            || !string.Equals(Pep723.NormalizeSource(stored.Source ?? string.Empty), Pep723.NormalizeSource(edited.Source ?? string.Empty), StringComparison.Ordinal);
    }

    /// <summary>
    /// <paramref name="edited"/> as it may be saved: "run without asking" is cleared when the
    /// script is not Python, when it needs review, or when <paramref name="stored"/> (the saved
    /// version, null for a new script) had other code and the user did not confirm the mark again
    /// (<paramref name="confirmed"/>). A new script keeps the mark only when confirmed.
    /// </summary>
    public static SavedScript ApplyEdit(SavedScript? stored, SavedScript edited, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(edited);
        if (!edited.RunWithoutAsking)
        {
            return edited;
        }

        var keep = edited.Language == ScriptLanguage.Python
            && !edited.NeedsReview
            && (confirmed || (stored is { RunWithoutAsking: true } && !ChangesCode(stored, edited)));
        return keep ? edited : edited with { RunWithoutAsking = false };
    }
}
